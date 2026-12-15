// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.NoEmit;
using Microsoft.Identity.Test.Performance.S2SCache.Harness;
using Microsoft.Identity.Test.Performance.S2SCache.Sources;

namespace Microsoft.Identity.Test.Performance.S2SCache.Benchmarks
{
    internal static class BdnEntry
    {
        public static int Run(string[] args)
        {
            NativeMethods.EnableHighResolutionTimer();
            List<string> arguments = args.ToList();
            bool shortRun = arguments.Remove("--short");
            if (!arguments.Contains("--filter"))
            {
                arguments.Add("--filter");
                arguments.Add("*");
            }

            Job job = (shortRun ? Job.ShortRun : Job.Default).WithToolchain(InProcessNoEmitToolchain.Instance);
            IConfig config = DefaultConfig.Instance.AddJob(job).AddDiagnoser(MemoryDiagnoser.Default);
            IEnumerable<Summary> summaries = BenchmarkSwitcher.FromAssembly(typeof(BdnEntry).Assembly).Run(arguments.ToArray(), config);
            return summaries.Any(s => s.HasCriticalValidationErrors || s.Reports.Any(r => !r.Success)) ? 1 : 0;
        }

        internal static CredentialKind Credential =>
            Enum.Parse<CredentialKind>(Environment.GetEnvironmentVariable("S2S_BENCH_CREDENTIAL") ?? nameof(CredentialKind.Certificate), ignoreCase: true);
    }

    /// <summary>Single caller, one cached app token.</summary>
    public class WarmHitBenchmarks
    {
        private FakeEsts _ests;
        private ITokenSource _source;

        [ParamsAllValues]
        public CacheMode Mode { get; set; }

        [GlobalSetup]
        public async Task SetupAsync()
        {
            _ests = new FakeEsts(TimeSpan.Zero);
            _source = TokenSourceFactory.Create(Mode, _ests, BdnEntry.Credential);
            await _source.GetTokenAsync(null, 0, default).ConfigureAwait(false);
        }

        [Benchmark]
        public ValueTask<string> WarmHit() => _source.GetTokenAsync(null, 0, default);

        [GlobalCleanup]
        public void Cleanup()
        {
            _source.Dispose();
            _ests.Dispose();
        }
    }

    /// <summary>
    /// Single caller, every invocation is a first-time tenant (zero token endpoint latency). The source is recreated
    /// every <see cref="Generation"/> invocations to keep cache size bounded; the amortized cost is negligible.
    /// </summary>
    public class ColdAcquisitionBenchmarks
    {
        private const int Generation = 4096;
        private FakeEsts _ests;
        private ITokenSource _source;
        private string[] _tenants;
        private int _next;

        [ParamsAllValues]
        public CacheMode Mode { get; set; }

        [GlobalSetup]
        public void Setup()
        {
            _ests = new FakeEsts(TimeSpan.Zero);
            _tenants = Tenants.Range(0xD000, Generation);
            _source = TokenSourceFactory.Create(Mode, _ests, BdnEntry.Credential);
            _next = 0;
        }

        [Benchmark]
        public ValueTask<string> ColdAcquire()
        {
            if (_next == Generation)
            {
                _source.Dispose();
                _source = TokenSourceFactory.Create(Mode, _ests, BdnEntry.Credential);
                _next = 0;
            }

            return _source.GetTokenAsync(_tenants[_next++], 0, default);
        }

        [GlobalCleanup]
        public void Cleanup()
        {
            _source.Dispose();
            _ests.Dispose();
        }
    }
}
