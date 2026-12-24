// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using BenchmarkDotNet.Exporters;
using BenchmarkDotNet.Loggers;
using BenchmarkDotNet.Reports;

namespace Microsoft.Identity.Test.Performance
{
    public sealed class TokenCacheStrategyExporter : IExporter
    {
        public string Name => nameof(TokenCacheStrategyExporter);

        public void ExportToLog(Summary summary, ILogger logger)
        {
            if (ContainsStrategyBenchmarks(summary))
            {
                logger.WriteLine(LogKind.Default, CreateReport(summary));
            }
        }

        public IEnumerable<string> ExportToFiles(Summary summary, ILogger consoleLogger)
        {
            if (!ContainsStrategyBenchmarks(summary))
            {
                yield break;
            }
            string path = Path.Combine(summary.ResultsDirectoryPath, "token-cache-strategies.md");
            File.WriteAllText(path, CreateReport(summary));
            yield return path;
        }

        private static bool ContainsStrategyBenchmarks(Summary summary)
        {
            return summary.BenchmarksCases.Any(benchmark => benchmark.Descriptor.Type == typeof(TokenCacheStrategyBenchmarks));
        }

        private static string CreateReport(Summary summary)
        {
            var reports = summary.Reports
                .Where(report => report.BenchmarkCase.Descriptor.Type == typeof(TokenCacheStrategyBenchmarks))
                .ToArray();
            if (reports.Length == 0 || reports.Any(report => !report.Success || report.ResultStatistics is null))
            {
                throw new InvalidOperationException("Cannot report incomplete or failed cache strategy benchmarks.");
            }

            var groups = reports.GroupBy(report => (
                Scenario: report.BenchmarkCase.Descriptor.Categories.Single(),
                Tokens: (int)report.BenchmarkCase.Parameters.Items.Single(
                    parameter => parameter.Name == nameof(TokenCacheStrategyBenchmarks.TokensPerPartition)).Value))
                .OrderBy(group => group.Key.Scenario, StringComparer.Ordinal)
                .ThenBy(group => group.Key.Tokens)
                .ToArray();
            var text = new StringBuilder();
            text.AppendLine("# Token cache strategy benchmark results");
            text.AppendLine();
            text.AppendLine($"Environment: {RuntimeInformation.FrameworkDescription}; {RuntimeInformation.OSDescription}; {RuntimeInformation.ProcessArchitecture}.");
            text.AppendLine();
            text.AppendLine("Client credentials, two tenant partitions, 3,000-character synthetic tokens, one scope per request. All stores are process-local concurrent dictionaries.");
            text.AppendLine("WarmHit includes cache lookup and expiry checking. CacheMiss requests an absent scope. ExpiredRefresh replaces an expired access token (not a refresh-token grant).");
            text.AppendLine("Miss/refresh fixtures are reset outside timing before each single-invocation iteration. HTTP is mocked; no identity-service, Redis, disk, or network latency is measured.");
            text.AppendLine("External caching returns AuthenticationResult directly on hits and disables MSAL's internal cache on misses/refreshes. This single-threaded benchmark does not model stampede protection.");
            text.AppendLine("Allocated bytes are per operation, not retained cache size. Mean/standard deviation describe this machine/run, not performance guarantees.");
            text.AppendLine();
            text.AppendLine("## Measured results");
            text.AppendLine();
            text.AppendLine("| Scenario | Tokens/partition | Strategy | Mean (us) | StdDev (us) | Allocated (B/op) |");
            text.AppendLine("| --- | ---: | --- | ---: | ---: | ---: |");
            foreach (var group in groups)
            {
                foreach (string strategy in new[] { "Json", "Snapshot", "External" })
                {
                    BenchmarkReport report = Find(group, strategy);
                    text.AppendLine(FormattableString.Invariant(
                        $"| {group.Key.Scenario} | {group.Key.Tokens} | {strategy} | {report.ResultStatistics.Mean / 1000:F4} | {report.ResultStatistics.StandardDeviation / 1000:F4} | {Allocated(report)} |"));
                }
            }
            text.AppendLine();
            text.AppendLine("## Strategy comparison");
            text.AppendLine();
            text.AppendLine("Speedup = JSON mean / strategy mean (higher is better). Allocation ratio = strategy bytes / JSON bytes (lower is better). JSON is the 1.00x baseline.");
            text.AppendLine();
            text.AppendLine("| Scenario | Tokens/partition | JSON speedup | Snapshot speedup | External speedup | JSON allocation ratio | Snapshot allocation ratio | External allocation ratio |");
            text.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
            foreach (var group in groups)
            {
                BenchmarkReport json = Find(group, "Json");
                BenchmarkReport snapshot = Find(group, "Snapshot");
                BenchmarkReport external = Find(group, "External");
                text.AppendLine(FormattableString.Invariant(
                    $"| {group.Key.Scenario} | {group.Key.Tokens} | 1.00x | {json.ResultStatistics.Mean / snapshot.ResultStatistics.Mean:F2}x | {json.ResultStatistics.Mean / external.ResultStatistics.Mean:F2}x | 1.00x | {(double)Allocated(snapshot) / Allocated(json):F2}x | {(double)Allocated(external) / Allocated(json):F2}x |"));
            }
            return text.ToString();
        }

        private static BenchmarkReport Find(IEnumerable<BenchmarkReport> reports, string strategy)
        {
            return reports.Single(report => report.BenchmarkCase.Descriptor.WorkloadMethod.Name.StartsWith(strategy, StringComparison.Ordinal));
        }

        private static long Allocated(BenchmarkReport report)
        {
            return report.GcStats.GetBytesAllocatedPerOperation(report.BenchmarkCase)
                ?? throw new InvalidOperationException("Cache strategy reports require memory diagnostics.");
        }
    }
}
