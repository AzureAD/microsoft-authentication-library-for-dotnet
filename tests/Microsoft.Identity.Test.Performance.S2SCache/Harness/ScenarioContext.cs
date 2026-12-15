// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Globalization;
using Microsoft.Identity.Test.Performance.S2SCache.Sources;

namespace Microsoft.Identity.Test.Performance.S2SCache.Harness
{
    internal sealed class ScenarioContext
    {
        private readonly Action<PhaseResult> _emit;

        public ScenarioContext(CacheMode mode, CredentialKind credential, bool smoke, Options options, EnvironmentInfo environment, Action<PhaseResult> emit)
        {
            Mode = mode;
            Credential = credential;
            Smoke = smoke;
            Options = options;
            Environment = environment;
            _emit = emit;
        }

        public CacheMode Mode { get; }

        public CredentialKind Credential { get; }

        public bool Smoke { get; }

        public Options Options { get; }

        public EnvironmentInfo Environment { get; }

        public TimeSpan EstsLatency => TimeSpan.FromMilliseconds(Options.GetDouble("latency-ms", 5));

        public ITokenSource CreateSource(FakeEsts ests) => TokenSourceFactory.Create(Mode, ests, Credential);

        public void Emit(PhaseResult result)
        {
            result.TaskDelay5Ms = Environment.TaskDelay5MsActualMs;
            Log(string.Create(
                CultureInfo.InvariantCulture,
                $"{result.Scenario} [{result.Variant}] callers={result.Callers}: {result.Throughput:F0} req/s, p50={result.P50Ms:F3} ms, p99={result.P99Ms:F3} ms, ESTS/req={result.EstsCallsPerRequest:F3}, CPU={result.CpuUsPerRequest:F1} us/req, alloc={result.AllocatedBytesPerRequest / 1024:F1} KB/req, errors={result.Errors + result.WrongTokens}"));
            _emit(result);
        }

        public void Log(string message) => Console.WriteLine($"[{Mode}] {message}");
    }
}
