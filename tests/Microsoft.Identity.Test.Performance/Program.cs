// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Order;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;

namespace Microsoft.Identity.Test.Performance
{
    public partial class Program
    {
        static partial void AddSnapshotBenchmarks(List<Type> benchmarks);

        public static void Main(string[] args)
        {
#if !USE_IDENTITY_WEB
            if (args.Contains("--cache-request-rate", StringComparer.Ordinal))
            {
                CacheRequestRateTests.RunAsync(args).GetAwaiter().GetResult();
                return;
            }
#endif
            Logger.Log("Started running performance tests.");

            try
            {
                var benchmarkTypes = new List<Type> {
                    typeof(AcquireTokenForClientCacheTests),
                    typeof(AcquireTokenForOboCacheTests),
                    typeof(TokenCacheTests),
                    typeof(AcquireTokenNoCacheTests),
                };
                AddSnapshotBenchmarks(benchmarkTypes);
                var config =
#if DEBUG
                    new DebugInProcessConfig() // Allows debugging into benchmarks
                        .WithOptions(ConfigOptions.DontOverwriteResults) // When debugging locally
#else
                    DefaultConfig.Instance
                        .AddJob(Job.Default.WithId("Job-PerfTests"))
#endif
                        .WithOptions(ConfigOptions.DisableLogFile)
                        .WithOptions(ConfigOptions.StopOnFirstError)
                        //.WithOptions(ConfigOptions.JoinSummary) // Should be commented for Benchmark GitHub Action to work.
                        .WithOrderer(new DefaultOrderer(SummaryOrderPolicy.Method))
                        .HideColumns(Column.UnrollFactor, Column.Type, Column.InvocationCount, Column.Job)
                        .AddDiagnoser(MemoryDiagnoser.Default); // https://benchmarkdotnet.org/articles/configs/diagnosers.html
                        //.AddDiagnoser(new EtwProfiler()) // https://adamsitnik.com/ETW-Profiler/

                var runner = BenchmarkSwitcher.FromTypes(benchmarkTypes.ToArray());
                var results = args.Any(argument => argument == "--filter" || argument == "-f")
                    ? runner.Run(args, config)
                    : runner.RunAll(config, args);

                // If no tests ran for whatever reason, throw an exception to break the build.
                var reports = results?.SelectMany(summary => summary.Reports).ToArray();
                if (reports is null || reports.Length == 0 || reports.Any(report => !report.Success))
                {
                    throw new InvalidOperationException("No performance tests ran, or a selected benchmark failed.");
                }
            }
            catch (Exception ex)
            {
                Logger.LogError("Error running performance tests. See logs for details.");
                Logger.LogError(ex.ToString());
                throw;
            }

            Logger.Log("Completed running performance tests.");
        }
    }

    public static class Logger
    {
        private const string LogPrefix = "[Test.Performance]";
        public static void Log(string message, ConsoleColor color = ConsoleColor.Blue)
        {
            Console.ForegroundColor = color;
            Console.WriteLine($"{LogPrefix} {message}");
            Console.ForegroundColor = ConsoleColor.White;
        }
        public static void LogError(string message) => Log(message, ConsoleColor.Red);
    }
}
