// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Identity.Test.Performance.S2SCache.Benchmarks;
using Microsoft.Identity.Test.Performance.S2SCache.Harness;
using Microsoft.Identity.Test.Performance.S2SCache.Scenarios;
using Microsoft.Identity.Test.Performance.S2SCache.Sources;

namespace Microsoft.Identity.Test.Performance.S2SCache
{
    internal static class Program
    {
        private const string ResultPrefix = "RESULT ";
        private const string EnvironmentPrefix = "ENV ";

        // Task.Delay(5) above this means the 1 ms timer resolution request was not honored (default tick is 15.6 ms).
        private const double MaxTaskDelay5Ms = 8;

        // Options consumed by the orchestrator; everything else is passed through to child processes.
        private static readonly HashSet<string> s_orchestratorOptions = new(StringComparer.OrdinalIgnoreCase) { "scenarios", "modes", "out", "cpus", "no-pin" };

        public static async Task<int> Main(string[] args)
        {
            if (args.Length == 0)
            {
                PrintUsage();
                return 1;
            }

            string[] rest = args.Skip(1).ToArray();
            switch (args[0])
            {
                case "run":
                    return await RunAsync(Options.Parse(rest)).ConfigureAwait(false);
                case "child":
                    return await RunChildAsync(Options.Parse(rest)).ConfigureAwait(false);
                case "bdn":
                    return BdnEntry.Run(rest);
                default:
                    PrintUsage();
                    return 1;
            }
        }

        private static void PrintUsage()
        {
            Console.WriteLine("Usage:");
            Console.WriteLine("  run   [--scenarios warm,mixed,race,same-key,l2,fleet,fleet-steady,memory,cold] [--modes MsalInMemory,MsalSnapshotsOn,MsalSnapshotsOff,ExternalCache,MsalAppTokenStore,MsalAppTokenStoreL2]");
            Console.WriteLine("        [--smoke] [--cpus 4] [--no-pin] [--out dir]");
            Console.WriteLine("        [--callers 1,8,64] [--requests N] [--tenants 1,100] [--keys 16] [--entries 1000,10000]");
            Console.WriteLine("        [--instances 20] [--refresh-in-seconds 60] [--latency-ms 5] [--l2-latencies-ms 0,15,200]");
            Console.WriteLine("        [--warmup-seconds 2] [--measure-seconds 10]");
            Console.WriteLine("  child --scenario <name> --mode <mode> [same scenario options]   (one scenario and mode in this process)");
            Console.WriteLine("  bdn   [--short] [BenchmarkDotNet options, e.g. --filter *WarmHit*]");
        }

        private static async Task<int> RunChildAsync(Options options)
        {
            NativeMethods.EnableHighResolutionTimer();
            string scenario = options.Get("scenario", null) ?? throw new ArgumentException("--scenario is required.");
            CacheMode mode = Enum.Parse<CacheMode>(options.Get("mode", null) ?? throw new ArgumentException("--mode is required."), ignoreCase: true);

            EnvironmentInfo environment = await EnvironmentInfo.CaptureAsync().ConfigureAwait(false);
            for (int attempt = 1; attempt < 3 && environment.TaskDelay5MsActualMs > MaxTaskDelay5Ms; attempt++)
            {
                NativeMethods.EnableHighResolutionTimer();
                await Task.Delay(500).ConfigureAwait(false);
                environment = await EnvironmentInfo.CaptureAsync().ConfigureAwait(false);
            }

            Console.WriteLine(EnvironmentPrefix + JsonSerializer.Serialize(environment));
            if (environment.TaskDelay5MsActualMs > MaxTaskDelay5Ms && options.GetDouble("latency-ms", 5) > 0 && !options.Flag("allow-coarse-timer"))
            {
                Console.Error.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Timer resolution request not honored: Task.Delay(5) took {environment.TaskDelay5MsActualMs:F2} ms. Token endpoint latency would be wrong; aborting. Pass --allow-coarse-timer to run anyway."));
                return 3;
            }

            var context = new ScenarioContext(mode, options.Flag("smoke"), options, environment, r => Console.WriteLine(ResultPrefix + JsonSerializer.Serialize(r)));
            await S2SScenarios.WarmUpProcessAsync(context).ConfigureAwait(false);
            await S2SScenarios.RunAsync(scenario, context).ConfigureAwait(false);
            context.Log(string.Create(CultureInfo.InvariantCulture, $"MSAL warning-or-higher log entries: {WarningIdentityLogger.Entries}"));
            foreach (KeyValuePair<string, long> message in WarningIdentityLogger.TopMessages(5))
            {
                context.Log(string.Create(CultureInfo.InvariantCulture, $"  {message.Value,10:N0} x {message.Key}"));
            }

            return 0;
        }

        private static async Task<int> RunAsync(Options options)
        {
            string[] scenarios = options.GetList("scenarios", S2SScenarios.All);
            string[] modes = options.GetList("modes", Enum.GetNames<CacheMode>());
            int cpus = options.GetInt("cpus", 4);
            bool pin = !options.Flag("no-pin");
            string outputDirectory = Path.GetFullPath(options.Get(
                "out", Path.Combine("artifacts", "s2s-cache-bench", DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture))));
            Directory.CreateDirectory(outputDirectory);

            var results = new List<PhaseResult>();
            var environments = new Dictionary<string, EnvironmentInfo>(StringComparer.Ordinal);
            var failures = new List<string>();
            foreach (string scenario in scenarios)
            {
                foreach (string mode in modes)
                {
                    bool pinned = pin && S2SScenarios.Pinned.Contains(scenario, StringComparer.Ordinal) && cpus < Environment.ProcessorCount;

                    // Memory is measured as heap growth, so each token count needs a fresh process.
                    string[] entryCounts = scenario == "memory"
                        ? S2SScenarios.MemoryEntryCounts(options).Select(c => c.ToString(CultureInfo.InvariantCulture)).ToArray()
                        : new string[] { null };
                    foreach (string entries in entryCounts)
                    {
                        Console.WriteLine($"=== {scenario} / {mode}{(entries is null ? string.Empty : $" / {entries} tokens")}{(pinned ? $" (pinned to {cpus} CPUs)" : string.Empty)}");
                        int exitCode = await RunChildProcessAsync(scenario, mode, pinned ? cpus : 0, options, entries, results, environments).ConfigureAwait(false);
                        if (exitCode != 0)
                        {
                            failures.Add($"{scenario}/{mode} exited with {exitCode}");
                        }
                    }
                }
            }

            await File.WriteAllLinesAsync(Path.Combine(outputDirectory, "results.jsonl"), results.Select(r => JsonSerializer.Serialize(r))).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(outputDirectory, "environments.json"), JsonSerializer.Serialize(environments)).ConfigureAwait(false);
            string report = ReportWriter.Write(results, environments, failures, Environment.ProcessorCount);
            await File.WriteAllTextAsync(Path.Combine(outputDirectory, "results.md"), report).ConfigureAwait(false);
            Console.WriteLine();
            Console.WriteLine(report);
            Console.WriteLine($"Results written to {outputDirectory}");
            return failures.Count == 0 ? 0 : 1;
        }

        private static async Task<int> RunChildProcessAsync(
            string scenario,
            string mode,
            int cpus,
            Options options,
            string entries,
            List<PhaseResult> results,
            Dictionary<string, EnvironmentInfo> environments)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                start.ArgumentList.Add(typeof(Program).Assembly.Location);
            }

            foreach (string argument in new[] { "child", "--scenario", scenario, "--mode", mode })
            {
                start.ArgumentList.Add(argument);
            }

            foreach (KeyValuePair<string, string> option in options.Values.Where(o => !s_orchestratorOptions.Contains(o.Key)))
            {
                if (entries is not null && string.Equals(option.Key, "entries", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                start.ArgumentList.Add("--" + option.Key);
                start.ArgumentList.Add(option.Value);
            }

            if (entries is not null)
            {
                start.ArgumentList.Add("--entries");
                start.ArgumentList.Add(entries);
            }

            if (cpus > 0)
            {
                start.Environment["DOTNET_PROCESSOR_COUNT"] = cpus.ToString(CultureInfo.InvariantCulture);
            }

            using var process = new Process { StartInfo = start };
            object gate = new();
            process.OutputDataReceived += (_, line) =>
            {
                if (line.Data is null)
                {
                    return;
                }

                lock (gate)
                {
                    if (line.Data.StartsWith(ResultPrefix, StringComparison.Ordinal))
                    {
                        results.Add(JsonSerializer.Deserialize<PhaseResult>(line.Data.Substring(ResultPrefix.Length)));
                    }
                    else if (line.Data.StartsWith(EnvironmentPrefix, StringComparison.Ordinal))
                    {
                        environments[scenario + "/" + mode] = JsonSerializer.Deserialize<EnvironmentInfo>(line.Data.Substring(EnvironmentPrefix.Length));
                    }
                    else
                    {
                        Console.WriteLine("  " + line.Data);
                    }
                }
            };
            process.ErrorDataReceived += (_, line) =>
            {
                if (line.Data != null)
                {
                    Console.WriteLine("  ERR " + line.Data);
                }
            };

            process.Start();
            if (cpus > 0 && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux()))
            {
                process.ProcessorAffinity = (nint)((1L << cpus) - 1);
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }
    }

    internal static class ReportWriter
    {
        private static readonly string[] s_modeOrder = Enum.GetNames<CacheMode>();

        public static string Write(
            IReadOnlyList<PhaseResult> results,
            IReadOnlyDictionary<string, EnvironmentInfo> environments,
            IReadOnlyList<string> failures,
            int machineProcessors)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# MSAL S2S token cache benchmarks");
            sb.AppendLine();
            EnvironmentInfo env = environments.Values.FirstOrDefault();
            if (env != null)
            {
                sb.AppendLine(Invariant($"- Runtime: {env.Runtime}, {env.Architecture}, {env.OS}; Server GC: {env.ServerGc} ({env.GcLatencyMode})"));
                sb.AppendLine(Invariant($"- MSAL: {env.MsalVersion}"));
                sb.AppendLine(Invariant($"- Machine logical processors: {machineProcessors}"));
                sb.AppendLine(Invariant($"- Per scenario/mode (CPUs, measured Task.Delay(5)): {string.Join(", ", environments.Select(e => $"{e.Key}={e.Value.ProcessorCount}/{e.Value.TaskDelay5MsActualMs:F1} ms"))}"));
            }

            foreach (string failure in failures)
            {
                sb.AppendLine("- FAILED: " + failure);
            }

            sb.AppendLine();
            sb.AppendLine("Latency is the time for one `AcquireTokenForClient` call: median, and p99 (99% of calls were faster). " +
                "\"Token requests\" are calls to the in-process fake token endpoint; nothing goes over the network. " +
                "\"Unneeded token requests\" are token requests for a token that was already cached.");
            sb.AppendLine();
            sb.AppendLine("Memory footprint, sampled every 50 ms during the phase: *peak working set* is the physical memory used by the " +
                "whole process (runtime and benchmark included); *peak managed heap* is the .NET heap including garbage not yet " +
                "collected; *live heap after GC* is what survives a full garbage collection at the end of the phase.");

            Table(sb, results, "warm", "Cache hits: every token is already cached",
                new[] { "Tokens cached", "Concurrent callers", "Mode", "Hits/s", "Median ms", "p99 ms", "CPU µs per hit", "KB allocated per hit", "Peak working set MB", "Peak managed heap MB", "Live heap after GC MB", "Unneeded token requests", "Errors" },
                r => new[] { r.Variant, I(r.Callers), r.Mode, F(r.Throughput, 0), F(r.P50Ms, 4), F(r.P99Ms, 3), F(r.CpuUsPerRequest, 2), F(r.AllocatedBytesPerRequest / 1024, 2), Mb(r.PeakWorkingSetBytes), Mb(r.PeakManagedHeapBytes), Mb(r.LiveHeapAfterBytes), I(r.Refetches), Errors(r) });

            Table(sb, results, "mixed", "Hits during misses: half the requests hit 10 cached tenants, half are new tenants",
                new[] { "Concurrent callers", "Mode", "Requests/s", "Cached tenant median ms", "Cached tenant p99 ms", "New tenant median ms", "New tenant p99 ms", "Peak working set MB", "Peak managed heap MB", "Live heap after GC MB", "Unneeded token requests", "Errors" },
                r => new[] { I(r.Callers), r.Mode, F(r.Throughput, 0), F(r.WarmP50Ms, 3), F(r.WarmP99Ms, 3), F(r.ColdP50Ms, 3), F(r.ColdP99Ms, 3), Mb(r.PeakWorkingSetBytes), Mb(r.PeakManagedHeapBytes), Mb(r.LiveHeapAfterBytes), I(r.Refetches), Errors(r) });

            Table(sb, results, "race", "Lookup race: cached tokens valid for an hour, so every token request is unneeded",
                new[] { "Tenants", "Concurrent callers", "Mode", "Requests", "Unneeded token requests", "One unneeded request every N requests", "Requests/s", "Errors" },
                r => new[] { r.Variant, I(r.Callers), r.Mode, I(r.Requests), I(r.Refetches), r.RequestsPerRefetch.HasValue ? F(r.RequestsPerRefetch.Value, 0) : "never", F(r.Throughput, 0), Errors(r) });

            Table(sb, results, "same-key", "Same-key burst: concurrent callers ask for the same uncached token",
                new[] { "Keys", "Callers per key", "Mode", "Requests", "Token requests per key (ideal: 1)", "Median ms", "p99 ms", "Errors" },
                r => new[] { I(r.Tenants), I(r.Callers), r.Mode, I(r.Requests), F(r.TokenCallsPerKey ?? 0, 1), F(r.P50Ms, 3), F(r.P99Ms, 3), Errors(r) });

            Table(sb, results, "l2", "Slow L2: cache hits while the distributed cache has latency (only IdentityWebL1L2 and MsalAppTokenStoreL2 use L2)",
                new[] { "L2 latency", "Concurrent callers", "Mode", "Hits/s", "Median ms", "p99 ms", "L2 reads", "L2 writes", "L2 refreshes", "Peak working set MB", "Errors" },
                r => new[] { r.Variant, I(r.Callers), r.Mode, F(r.Throughput, 0), F(r.P50Ms, 3), F(r.P99Ms, 3), I(r.L2Reads), I(r.L2Writes), I(r.L2Refreshes), Mb(r.PeakWorkingSetBytes), Errors(r) });

            Table(sb, results, "fleet", "Fleet refresh: app instances sharing one L2 request a token after its refresh time",
                new[] { "Setup", "Mode", "Requests", "Token requests", "L2 reads", "L2 writes", "L2 refreshes", "Median ms", "p99 ms", "Errors" },
                r => new[] { r.Variant, r.Mode, I(r.Requests), I(r.EstsCalls), I(r.L2Reads), I(r.L2Writes), I(r.L2Refreshes), F(r.P50Ms, 3), F(r.P99Ms, 3), Errors(r) });

            Table(sb, results, "fleet-steady", "Fleet under steady traffic: app instances sharing one L2 keep calling across the refresh time",
                new[] { "Setup", "Mode", "Requests", "Token requests (ideal: about 1 per refresh)", "L2 reads", "L2 writes", "Errors" },
                r => new[] { r.Variant, r.Mode, I(r.Requests), I(r.EstsCalls), I(r.L2Reads), I(r.L2Writes), Errors(r) });

            Table(sb, results, "memory", "Memory: managed heap retained by the cache (one process per token count)",
                new[] { "Tokens cached", "Mode", "Retained MB", "Bytes per token", "Fake L2 bytes (excluded)" },
                r => new[] { I(r.Requests), r.Mode, F(r.RetainedBytes / (1024.0 * 1024.0), 1), F(r.RetainedBytesPerToken, 0), I(r.L2StoredBytes) });

            Table(sb, results, "cold", "Cache misses under load: every request is a new tenant (network-bound in production)",
                new[] { "Concurrent callers", "Mode", "Requests/s", "Median ms", "p99 ms", "CPU µs per request", "KB allocated per request", "Peak working set MB", "Peak managed heap MB", "Live heap after GC MB", "Lock contentions", "Errors" },
                r => new[] { I(r.Callers), r.Mode, F(r.Throughput, 0), F(r.P50Ms, 3), F(r.P99Ms, 3), F(r.CpuUsPerRequest, 1), F(r.AllocatedBytesPerRequest / 1024, 1), Mb(r.PeakWorkingSetBytes), Mb(r.PeakManagedHeapBytes), Mb(r.LiveHeapAfterBytes), I(r.LockContentions), Errors(r) });

            List<PhaseResult> withErrors = results.Where(r => r.FirstError != null || r.UnexpectedHttpCalls > 0).ToList();
            if (withErrors.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("## Errors");
                foreach (PhaseResult r in withErrors)
                {
                    sb.AppendLine(Invariant($"- {r.Scenario}/{r.Mode} callers={r.Callers} [{r.Variant}]: {r.FirstError}; unexpected HTTP calls={r.UnexpectedHttpCalls}"));
                }
            }

            return sb.ToString();
        }

        private static void Table(StringBuilder sb, IReadOnlyList<PhaseResult> results, string scenario, string title, string[] headers, Func<PhaseResult, string[]> row)
        {
            List<PhaseResult> rows = results.Where(r => r.Scenario == scenario)
                .OrderBy(r => r.Variant, StringComparer.Ordinal)
                .ThenBy(r => r.Callers)
                .ThenBy(r => Array.IndexOf(s_modeOrder, r.Mode))
                .ToList();
            if (rows.Count == 0)
            {
                return;
            }

            sb.AppendLine();
            sb.AppendLine("## " + title);
            sb.AppendLine();
            sb.AppendLine("| " + string.Join(" | ", headers) + " |");
            sb.AppendLine("|" + string.Concat(Enumerable.Repeat("---|", headers.Length)));
            foreach (PhaseResult r in rows)
            {
                sb.AppendLine("| " + string.Join(" | ", row(r)) + " |");
            }
        }

        private static string Errors(PhaseResult r) => I(r.Errors + r.WrongTokens);

        private static string Mb(long bytes) => F(bytes / (1024.0 * 1024.0), 0);

        private static string I(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

        private static string I(long? value) => value.HasValue ? I(value.Value) : "-";

        private static string F(double value, int decimals) => value.ToString("N" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

        private static string F(double? value, int decimals) => value.HasValue ? F(value.Value, decimals) : "-";

        private static string Invariant(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);
    }
}
