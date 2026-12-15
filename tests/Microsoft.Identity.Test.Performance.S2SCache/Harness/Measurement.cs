// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Test.Performance.S2SCache.Sources;

namespace Microsoft.Identity.Test.Performance.S2SCache.Harness
{
    internal sealed class PhaseResult
    {
        public string Scenario { get; set; }
        public string Variant { get; set; }
        public string Mode { get; set; }
        public int Callers { get; set; }
        public int Tenants { get; set; }
        public int Audiences { get; set; }
        public long Requests { get; set; }
        public long Errors { get; set; }
        public long WrongTokens { get; set; }
        public string FirstError { get; set; }
        public double ElapsedSeconds { get; set; }
        public double Throughput { get; set; }
        public double MeanMs { get; set; }
        public double P50Ms { get; set; }
        public double P90Ms { get; set; }
        public double P99Ms { get; set; }
        public double P999Ms { get; set; }
        public double MaxMs { get; set; }
        public double? WarmP50Ms { get; set; }
        public double? WarmP99Ms { get; set; }
        public double? ColdP50Ms { get; set; }
        public double? ColdP99Ms { get; set; }
        public long EstsCalls { get; set; }
        public double EstsCallsPerRequest { get; set; }
        public long? Refetches { get; set; }
        public double? RequestsPerRefetch { get; set; }
        public long UnexpectedHttpCalls { get; set; }
        public double CpuUsPerRequest { get; set; }
        public double AllocatedBytesPerRequest { get; set; }
        public int Gen0 { get; set; }
        public int Gen1 { get; set; }
        public int Gen2 { get; set; }
        public double GcPauseMs { get; set; }
        public long LockContentions { get; set; }
        public int CacheEntries { get; set; }
        public long L2Reads { get; set; }
        public long L2Writes { get; set; }
        public long L2Refreshes { get; set; }
        public long L2StoredBytes { get; set; }
        public long RetainedBytes { get; set; }
        public double RetainedBytesPerToken { get; set; }
        public long PeakWorkingSetBytes { get; set; }
        public long PeakManagedHeapBytes { get; set; }
        public long LiveHeapAfterBytes { get; set; }
        public double? TokenCallsPerKey { get; set; }
        public double TaskDelay5Ms { get; set; }
    }

    internal sealed class EnvironmentInfo
    {
        public string Runtime { get; set; } = RuntimeInformation.FrameworkDescription;
        public string OS { get; set; } = RuntimeInformation.OSDescription;
        public string Architecture { get; set; } = RuntimeInformation.ProcessArchitecture.ToString();
        public int ProcessorCount { get; set; } = Environment.ProcessorCount;
        public bool ServerGc { get; set; } = GCSettings.IsServerGC;
        public string GcLatencyMode { get; set; } = GCSettings.LatencyMode.ToString();
        public string MsalVersion { get; set; } =
            typeof(ConfidentialClientApplication).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        public double Sleep1MsActualMs { get; set; }
        public double TaskDelay5MsActualMs { get; set; }

        public static async Task<EnvironmentInfo> CaptureAsync()
        {
            var info = new EnvironmentInfo();
            var stopwatch = Stopwatch.StartNew();
            for (int i = 0; i < 20; i++)
            {
                Thread.Sleep(1);
            }

            info.Sleep1MsActualMs = stopwatch.Elapsed.TotalMilliseconds / 20;
            stopwatch.Restart();
            for (int i = 0; i < 20; i++)
            {
                await Task.Delay(5).ConfigureAwait(false);
            }

            info.TaskDelay5MsActualMs = stopwatch.Elapsed.TotalMilliseconds / 20;
            return info;
        }
    }

    /// <summary>
    /// Captures process-wide counters around one measured phase. Phases run one at a time in a dedicated process.
    /// </summary>
    internal sealed class Measurement
    {
        private const int MemorySampleIntervalMs = 50;

        private readonly FakeEsts _ests;
        private readonly TimeSpan _cpu;
        private readonly long _allocated;
        private readonly int _gen0;
        private readonly int _gen1;
        private readonly int _gen2;
        private readonly TimeSpan _pause;
        private readonly long _lockContentions;
        private readonly long _estsCalls;
        private readonly long _unexpected;
        private readonly long _l2Reads;
        private readonly long _l2Writes;
        private readonly long _l2Refreshes;
        private readonly Thread _memorySampler;
        private volatile bool _stopSampling;
        private long _peakWorkingSet;
        private long _peakManagedHeap;

        private Measurement(FakeEsts ests, ITokenSource source)
        {
            _ests = ests;
            _cpu = ProcessorTime();
            _allocated = GC.GetTotalAllocatedBytes(precise: true);
            _gen0 = GC.CollectionCount(0);
            _gen1 = GC.CollectionCount(1);
            _gen2 = GC.CollectionCount(2);
            _pause = GC.GetTotalPauseDuration();
            _lockContentions = Monitor.LockContentionCount;
            _estsCalls = ests.TokenCalls;
            _unexpected = ests.UnexpectedCalls + ests.DiscoveryCalls;
            _l2Reads = source?.L2Reads ?? 0;
            _l2Writes = source?.L2Writes ?? 0;
            _l2Refreshes = source?.L2Refreshes ?? 0;

            // A dedicated thread so sampling continues while the thread pool is saturated.
            SampleMemory();
            _memorySampler = new Thread(() =>
            {
                while (!_stopSampling)
                {
                    Thread.Sleep(MemorySampleIntervalMs);
                    SampleMemory();
                }
            })
            { IsBackground = true, Name = "memory sampler" };
            _memorySampler.Start();
        }

        public static Measurement Start(FakeEsts ests, ITokenSource source = null)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            return new Measurement(ests, source);
        }

        public PhaseResult Complete(ScenarioContext context, string scenario, string variant, int callers, LoadResult load, ITokenSource source)
        {
            TimeSpan cpu = ProcessorTime() - _cpu;
            long allocated = GC.GetTotalAllocatedBytes(precise: true) - _allocated;
            long requests = load.All.Count;
            double perRequest = Math.Max(1, requests);
            long estsCalls = _ests.TokenCalls - _estsCalls;
            int gen0 = GC.CollectionCount(0) - _gen0;
            int gen1 = GC.CollectionCount(1) - _gen1;
            int gen2 = GC.CollectionCount(2) - _gen2;
            double gcPauseMs = (GC.GetTotalPauseDuration() - _pause).TotalMilliseconds;
            long lockContentions = Monitor.LockContentionCount - _lockContentions;

            _stopSampling = true;
            _memorySampler.Join();
            SampleMemory();

            return new PhaseResult
            {
                Scenario = scenario,
                Variant = variant,
                Mode = context.Mode.ToString(),
                Callers = callers,
                Requests = requests,
                Errors = load.Errors,
                WrongTokens = load.WrongTokens,
                FirstError = load.FirstError,
                ElapsedSeconds = load.Elapsed.TotalSeconds,
                Throughput = requests / load.Elapsed.TotalSeconds,
                MeanMs = load.All.MeanNanoseconds / 1e6,
                P50Ms = load.All.PercentileNanoseconds(50) / 1e6,
                P90Ms = load.All.PercentileNanoseconds(90) / 1e6,
                P99Ms = load.All.PercentileNanoseconds(99) / 1e6,
                P999Ms = load.All.PercentileNanoseconds(99.9) / 1e6,
                MaxMs = load.All.MaxNanoseconds / 1e6,
                EstsCalls = estsCalls,
                EstsCallsPerRequest = estsCalls / perRequest,
                UnexpectedHttpCalls = _ests.UnexpectedCalls + _ests.DiscoveryCalls - _unexpected,
                CpuUsPerRequest = cpu.TotalMicroseconds / perRequest,
                AllocatedBytesPerRequest = allocated / perRequest,
                Gen0 = gen0,
                Gen1 = gen1,
                Gen2 = gen2,
                GcPauseMs = gcPauseMs,
                LockContentions = lockContentions,
                CacheEntries = source.CacheEntries,
                L2Reads = source.L2Reads - _l2Reads,
                L2Writes = source.L2Writes - _l2Writes,
                L2Refreshes = source.L2Refreshes - _l2Refreshes,
                L2StoredBytes = source.L2StoredBytes,
                PeakWorkingSetBytes = Interlocked.Read(ref _peakWorkingSet),
                PeakManagedHeapBytes = Interlocked.Read(ref _peakManagedHeap),
                LiveHeapAfterBytes = GC.GetTotalMemory(forceFullCollection: true),
            };
        }

        private void SampleMemory()
        {
            InterlockedMax(ref _peakWorkingSet, Environment.WorkingSet);
            InterlockedMax(ref _peakManagedHeap, GC.GetTotalMemory(forceFullCollection: false));
        }

        private static void InterlockedMax(ref long target, long value)
        {
            long current = Interlocked.Read(ref target);
            while (value > current)
            {
                long previous = Interlocked.CompareExchange(ref target, value, current);
                if (previous == current)
                {
                    return;
                }

                current = previous;
            }
        }

        private static TimeSpan ProcessorTime()
        {
            using var process = Process.GetCurrentProcess();
            return process.TotalProcessorTime;
        }
    }
}
