// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Test.Performance.S2SCache.Harness;
using Microsoft.Identity.Test.Performance.S2SCache.Sources;

namespace Microsoft.Identity.Test.Performance.S2SCache.Scenarios
{
    /// <summary>
    /// S2S (AcquireTokenForClient) scenarios. Requests that must not be merged by request coalescing use distinct tenants.
    /// </summary>
    internal static class S2SScenarios
    {
#if USE_IDENTITY_WEB || MSAL_APP_TOKEN_STORE
        public static readonly string[] All = { "warm", "mixed", "race", "same-key", "l2", "fleet", "fleet-steady", "memory", "cold" };
#else
        public static readonly string[] All = { "warm", "mixed", "race", "same-key", "l2", "memory", "cold" };
#endif

        // Scenarios pinned to a fixed CPU budget so throughput is CPU-bound and comparable across machines.
        public static readonly string[] Pinned = { "cold", "mixed", "warm", "same-key", "l2" };

        public static Task RunAsync(string scenario, ScenarioContext context) => scenario switch
        {
            "cold" => ColdAsync(context),
            "mixed" => MixedAsync(context),
            "warm" => WarmAsync(context),
            "race" => RaceAsync(context),
            "same-key" => SameKeyAsync(context),
            "l2" => L2Async(context),
#if USE_IDENTITY_WEB || MSAL_APP_TOKEN_STORE
            "fleet" => FleetRefreshAsync(context),
            "fleet-steady" => FleetSteadyAsync(context),
#endif
            "memory" => MemoryAsync(context),
            _ => throw new ArgumentException($"Unknown scenario '{scenario}'. Known: {string.Join(", ", All)}."),
        };

        /// <summary>
        /// Runs a short mixed miss/hit load on a throwaway source so measured phases do not include JIT tiering.
        /// </summary>
        public static async Task WarmUpProcessAsync(ScenarioContext context)
        {
            for (int round = 0; round < 2; round++)
            {
                using var ests = new FakeEsts(TimeSpan.Zero);
                using ITokenSource source = context.CreateSource(ests);
                string[] tenants = Tenants.Range(0xF000 + round, 500);
                await LoadGenerator.ClosedLoopAsync(16, 1, 4000, TimeSpan.Zero, async sequence =>
                {
                    int index = (int)(sequence % 1000);
                    await source.GetTokenAsync(index < 500 ? tenants[index] : null, (int)(sequence % Audiences.Names.Length), default).ConfigureAwait(false);
                    return 0;
                }).ConfigureAwait(false);
                await Task.Delay(500).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Headline: acquisition under load. Every request targets a tenant that no other request uses, so every request
        /// is a cache miss that must reach the token endpoint and cannot be coalesced with another request.
        /// </summary>
        private static async Task ColdAsync(ScenarioContext context)
        {
            int[] levels = context.Options.GetInts("callers", context.Smoke ? new[] { 1, 8, 64 } : new[] { 1, 8, 64, 512, 2048 });
            int requests = context.Options.GetInt("requests", context.Smoke ? 1000 : 20_000);
            int block = 1;
            foreach (int callers in levels)
            {
                int count = callers == 1 ? Math.Min(requests, context.Smoke ? 100 : 1000) : requests;
                string[] tenants = Tenants.Range(block++, count);
                string[] expected = tenants.Select(t => FakeTokens.Signature(t, 0)).ToArray();

                using var ests = new FakeEsts(context.EstsLatency);
                using ITokenSource source = context.CreateSource(ests);
                var measurement = Measurement.Start(ests);
                LoadResult load = await LoadGenerator.ClosedLoopAsync(callers, 1, count, TimeSpan.Zero, async sequence =>
                {
                    string token = await source.GetTokenAsync(tenants[sequence], 0, default).ConfigureAwait(false);
                    return FakeTokens.Matches(token, expected[sequence]) ? 0 : LoadGenerator.WrongToken;
                }).ConfigureAwait(false);

                PhaseResult result = measurement.Complete(context, "cold", "unique tenant per request", callers, load, source);
                result.Tenants = count;
                result.Audiences = 1;
                context.Emit(result);
            }
        }

        /// <summary>
        /// Half the requests hit 10 pre-warmed tenants, half are first-time tenants. Measures whether misses for new tenants
        /// slow down or evict cached tokens for warm tenants (warm refetches).
        /// </summary>
        private static async Task MixedAsync(ScenarioContext context)
        {
            const int WarmTenants = 10;
            int[] levels = context.Options.GetInts("callers", context.Smoke ? new[] { 8, 64 } : new[] { 8, 64, 512 });
            int requests = context.Options.GetInt("requests", context.Smoke ? 1000 : 20_000);
            int block = 0x100;
            foreach (int callers in levels)
            {
                string[] warm = Tenants.Range(0xA000 + block, WarmTenants);
                string[] cold = Tenants.Range(block++, (requests / 2) + 1);
                string[] warmExpected = warm.Select(t => FakeTokens.Signature(t, 0)).ToArray();
                string[] coldExpected = cold.Select(t => FakeTokens.Signature(t, 0)).ToArray();

                using var ests = new FakeEsts(context.EstsLatency);
                using ITokenSource source = context.CreateSource(ests);
                foreach (string tenant in warm)
                {
                    await source.GetTokenAsync(tenant, 0, default).ConfigureAwait(false);
                }

                var measurement = Measurement.Start(ests);
                LoadResult load = await LoadGenerator.ClosedLoopAsync(callers, 2, requests, TimeSpan.Zero, async sequence =>
                {
                    long index = sequence >> 1;
                    if ((sequence & 1) == 0)
                    {
                        int w = (int)(index % WarmTenants);
                        string warmToken = await source.GetTokenAsync(warm[w], 0, default).ConfigureAwait(false);
                        return FakeTokens.Matches(warmToken, warmExpected[w]) ? 0 : LoadGenerator.WrongToken;
                    }

                    string coldToken = await source.GetTokenAsync(cold[index], 0, default).ConfigureAwait(false);
                    return FakeTokens.Matches(coldToken, coldExpected[index]) ? 1 : LoadGenerator.WrongToken;
                }).ConfigureAwait(false);

                PhaseResult result = measurement.Complete(context, "mixed", "50% warm (10 tenants) / 50% new tenant", callers, load, source);
                result.Tenants = WarmTenants;
                result.Audiences = 1;
                result.WarmP50Ms = load.ByCategory[0].PercentileNanoseconds(50) / 1e6;
                result.WarmP99Ms = load.ByCategory[0].PercentileNanoseconds(99) / 1e6;
                result.ColdP50Ms = load.ByCategory[1].PercentileNanoseconds(50) / 1e6;
                result.ColdP99Ms = load.ByCategory[1].PercentileNanoseconds(99) / 1e6;
                result.Refetches = result.EstsCalls - load.ByCategory[1].Count;
                context.Emit(result);
            }
        }

        /// <summary>
        /// Warm hot path: 3 audiences per tenant, all cached; 2 s warm-up then a timed closed loop.
        /// </summary>
        private static async Task WarmAsync(ScenarioContext context)
        {
            int[] tenantVariants = context.Options.GetInts("tenants", new[] { 1, 100 });
            int[] levels = context.Options.GetInts("callers", context.Smoke ? new[] { 1, 64 } : new[] { 1, 8, 64, 512, 2048 });
            TimeSpan warmUp = TimeSpan.FromSeconds(context.Options.GetDouble("warmup-seconds", context.Smoke ? 0.3 : 2));
            TimeSpan measure = TimeSpan.FromSeconds(context.Options.GetDouble("measure-seconds", context.Smoke ? 1 : 10));
            int audiences = Audiences.Names.Length;

            foreach (int tenantCount in tenantVariants)
            {
                string[] tenants = tenantCount == 1 ? new string[] { null } : Tenants.Range(0xB000 + tenantCount, tenantCount);
                int combinations = tenants.Length * audiences;
                string[] expected = Enumerable.Range(0, combinations)
                    .Select(i => FakeTokens.Signature(tenants[i / audiences] ?? BenchConstants.HomeTenant, i % audiences))
                    .ToArray();

                using var ests = new FakeEsts(context.EstsLatency);
                using ITokenSource source = context.CreateSource(ests);
                for (int i = 0; i < combinations; i++)
                {
                    await source.GetTokenAsync(tenants[i / audiences], i % audiences, default).ConfigureAwait(false);
                }

                async ValueTask<int> OperationAsync(long sequence)
                {
                    int i = (int)(sequence % combinations);
                    string token = await source.GetTokenAsync(tenants[i / audiences], i % audiences, default).ConfigureAwait(false);
                    return FakeTokens.Matches(token, expected[i]) ? 0 : LoadGenerator.WrongToken;
                }

                string variant = string.Create(CultureInfo.InvariantCulture, $"{tenantCount} tenant(s) x {audiences} audiences");
                foreach (int callers in levels)
                {
                    await LoadGenerator.ClosedLoopAsync(callers, 1, 0, warmUp, OperationAsync).ConfigureAwait(false);
                    var measurement = Measurement.Start(ests);
                    LoadResult load = await LoadGenerator.ClosedLoopAsync(callers, 1, 0, measure, OperationAsync).ConfigureAwait(false);
                    PhaseResult result = measurement.Complete(context, "warm", variant, callers, load, source);
                    result.Tenants = tenantCount;
                    result.Audiences = audiences;
                    result.Refetches = result.EstsCalls;
                    context.Emit(result);
                }
            }
        }

        /// <summary>
        /// Lookup race: a warm cache, tokens valid for an hour, nothing due for refresh. Any token
        /// endpoint call during the run is a refetch of a token that was already cached.
        /// </summary>
        private static async Task RaceAsync(ScenarioContext context)
        {
            int[] levels = context.Options.GetInts("callers", context.Smoke ? new[] { 8 } : new[] { 1, 8, 64 });
            int[] tenantVariants = context.Options.GetInts("tenants", new[] { 1, 16 });
            int requests = context.Options.GetInt("requests", context.Smoke ? 5000 : 200_000);

            foreach (int callers in levels)
            {
                foreach (int tenantCount in tenantVariants)
                {
                    int count = callers == 1 ? requests / 10 : requests;
                    string[] tenants = tenantCount == 1 ? new string[] { null } : Tenants.Range(0xC000 + tenantCount, tenantCount);
                    string[] expected = tenants.Select(t => FakeTokens.Signature(t ?? BenchConstants.HomeTenant, 0)).ToArray();

                    using var ests = new FakeEsts(context.EstsLatency, expiresInSeconds: 3600);
                    using ITokenSource source = context.CreateSource(ests);
                    foreach (string tenant in tenants)
                    {
                        await source.GetTokenAsync(tenant, 0, default).ConfigureAwait(false);
                    }

                    await Task.Delay(200).ConfigureAwait(false);
                    var measurement = Measurement.Start(ests);
                    LoadResult load = await LoadGenerator.ClosedLoopAsync(callers, 1, count, TimeSpan.Zero, async sequence =>
                    {
                        int i = (int)(sequence % tenants.Length);
                        string token = await source.GetTokenAsync(tenants[i], 0, default).ConfigureAwait(false);
                        return FakeTokens.Matches(token, expected[i]) ? 0 : LoadGenerator.WrongToken;
                    }).ConfigureAwait(false);

                    PhaseResult result = measurement.Complete(
                        context, "race", string.Create(CultureInfo.InvariantCulture, $"{tenantCount} tenant(s)"), callers, load, source);
                    result.Tenants = tenantCount;
                    result.Audiences = 1;
                    result.Refetches = result.EstsCalls;
                    result.RequestsPerRefetch = result.EstsCalls > 0 ? result.Requests / (double)result.EstsCalls : null;
                    context.Emit(result);
                }
            }
        }

        private static async Task SameKeyAsync(ScenarioContext context)
        {
            int[] callersPerKey = context.Options.GetInts("callers", context.Smoke ? new[] { 8, 64 } : new[] { 8, 64, 512 });
            int keyCount = context.Options.GetInt("keys", context.Smoke ? 2 : 16);

            foreach (int callers in callersPerKey)
            {
                string[] tenants = Tenants.Range(0xD000 + callers, keyCount);
                string[] expected = tenants.Select(t => FakeTokens.Signature(t, 0)).ToArray();
                using var ests = new FakeEsts(context.EstsLatency);
                using ITokenSource source = context.CreateSource(ests);
                var measurement = Measurement.Start(ests, source);
                LoadResult load = await SynchronizedSameKeyBurstAsync(source, tenants, expected, callers).ConfigureAwait(false);
                PhaseResult result = measurement.Complete(
                    context, "same-key", $"{keyCount} keys", callers, load, source);
                result.Tenants = keyCount;
                result.Refetches = result.EstsCalls;
                result.TokenCallsPerKey = result.EstsCalls / (double)keyCount;
                result.RequestsPerRefetch = result.EstsCalls > 0 ? result.Requests / (double)result.EstsCalls : null;
                context.Emit(result);
            }
        }

        private static async Task<LoadResult> SynchronizedSameKeyBurstAsync(
            ITokenSource source,
            string[] tenants,
            string[] expected,
            int callersPerKey)
        {
            var load = new LoadResult { ByCategory = new[] { new LatencyHistogram() } };
            var elapsed = Stopwatch.StartNew();
            for (int key = 0; key < tenants.Length; key++)
            {
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                int tenantIndex = key;
                var callers = new Task<BurstOutcome>[callersPerKey];
                for (int caller = 0; caller < callersPerKey; caller++)
                {
                    callers[caller] = ExecuteAsync(tenantIndex, start.Task);
                }

                start.SetResult();
                BurstOutcome[] outcomes = await Task.WhenAll(callers).ConfigureAwait(false);
                foreach (BurstOutcome outcome in outcomes)
                {
                    if (outcome.Error is not null)
                    {
                        load.Errors++;
                        load.FirstError ??= outcome.Error;
                    }
                    else if (outcome.Category == LoadGenerator.WrongToken)
                    {
                        load.WrongTokens++;
                    }
                    else
                    {
                        load.All.Record(outcome.ElapsedNanoseconds);
                        load.ByCategory[0].Record(outcome.ElapsedNanoseconds);
                    }
                }
            }

            load.Elapsed = elapsed.Elapsed;
            return load;

            async Task<BurstOutcome> ExecuteAsync(int tenantIndex, Task startSignal)
            {
                await startSignal.ConfigureAwait(false);
                long started = Stopwatch.GetTimestamp();
                try
                {
                    string token = await source.GetTokenAsync(tenants[tenantIndex], 0, default).ConfigureAwait(false);
                    long duration = (long)((Stopwatch.GetTimestamp() - started) * (1_000_000_000.0 / Stopwatch.Frequency));
                    int category = FakeTokens.Matches(token, expected[tenantIndex]) ? 0 : LoadGenerator.WrongToken;
                    return new BurstOutcome(duration, category, null);
                }
                catch (Exception ex)
                {
                    return new BurstOutcome(0, LoadGenerator.WrongToken, ex.GetType().Name + ": " + ex.Message);
                }
            }
        }

        private static async Task L2Async(ScenarioContext context)
        {
            double[] latencies = context.Options.GetDoubles("l2-latencies-ms", new[] { 0d, 15d, 200d });
            int[] callersLevels = context.Options.GetInts("callers", context.Smoke ? new[] { 1, 8 } : new[] { 1, 8, 64 });
            TimeSpan measure = TimeSpan.FromSeconds(context.Options.GetDouble("measure-seconds", context.Smoke ? 0.3 : 2));
            const string tenant = "00000000-0000-4000-8000-00000000d00d";
            string expected = FakeTokens.Signature(tenant, 0);

            foreach (double latency in latencies)
            {
                using var ests = new FakeEsts(TimeSpan.Zero);
                using ITokenSource source = context.CreateSource(ests, latency);
                string warmToken = await source.GetTokenAsync(tenant, 0, default).ConfigureAwait(false);
                if (!FakeTokens.Matches(warmToken, expected))
                {
                    throw new InvalidOperationException("Warm-up returned a token for the wrong key.");
                }

                foreach (int callers in callersLevels)
                {
                    var operation = new Func<long, ValueTask<int>>(async _ =>
                    {
                        string token = await source.GetTokenAsync(tenant, 0, default).ConfigureAwait(false);
                        return FakeTokens.Matches(token, expected) ? 0 : LoadGenerator.WrongToken;
                    });
                    await LoadGenerator.ClosedLoopAsync(callers, 1, 0, TimeSpan.FromMilliseconds(100), operation).ConfigureAwait(false);
                    var measurement = Measurement.Start(ests, source);
                    LoadResult load = await LoadGenerator.ClosedLoopAsync(callers, 1, 0, measure, operation).ConfigureAwait(false);
                    PhaseResult result = measurement.Complete(
                        context, "l2", $"L2 delay {latency:F0} ms", callers, load, source);
                    result.Refetches = result.EstsCalls;
                    context.Emit(result);
                }
            }
        }

#if USE_IDENTITY_WEB || MSAL_APP_TOKEN_STORE
        private static async Task FleetRefreshAsync(ScenarioContext context)
        {
            if (!TokenSourceFactory.HasL2(context.Mode))
            {
                context.Log("fleet skipped: this mode has no distributed cache.");
                return;
            }

            int instanceCount = context.Options.GetInt("instances", context.Smoke ? 3 : 20);
            int refreshInSeconds = context.Options.GetInt("refresh-in-seconds", context.Smoke ? 5 : 60);
            int refreshWaitSeconds = context.Options.GetInt(
                "refresh-wait-seconds",
                context.Smoke ? 2 : refreshInSeconds + 302);
            int expiresInSeconds = Math.Max(refreshInSeconds + 300, 600);
            const string tenant = "00000000-0000-4000-8000-00000000f1ee";
            string expected = FakeTokens.Signature(tenant, 0);

            using var ests = new FakeEsts(TimeSpan.Zero, expiresInSeconds, refreshInSeconds);
            using var sharedL2 = new FakeDistributedCache(TimeSpan.Zero);
            ITokenSource[] instances = Enumerable.Range(0, instanceCount)
                .Select(_ => context.CreateSource(ests, sharedL2: sharedL2))
                .ToArray();
            try
            {
                for (int i = 0; i < instances.Length; i++)
                {
                    string token = await instances[i].GetTokenAsync(tenant, 0, default).ConfigureAwait(false);
                    if (!FakeTokens.Matches(token, expected))
                    {
                        throw new InvalidOperationException("Fleet warm-up returned a token for the wrong key.");
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(refreshWaitSeconds)).ConfigureAwait(false);
                var measurement = Measurement.Start(ests, instances[0]);
                long callsBeforeRefresh = ests.TokenCalls;
                var burstTimer = Stopwatch.StartNew();
                LoadResult load = await SynchronizedFleetBurstAsync(instances, tenant, expected).ConfigureAwait(false);
                if (!context.Smoke)
                {
                    var refreshTimer = Stopwatch.StartNew();
                    while (ests.TokenCalls < callsBeforeRefresh + instanceCount && refreshTimer.Elapsed < TimeSpan.FromSeconds(15))
                    {
                        await Task.Delay(20).ConfigureAwait(false);
                    }

                    await Task.Delay(200).ConfigureAwait(false);
                }

                load.Elapsed = burstTimer.Elapsed;
                PhaseResult result = measurement.Complete(
                    context, "fleet", $"{instanceCount} instances, refresh_in {refreshInSeconds} s, wait {refreshWaitSeconds} s", instanceCount, load, instances[0]);
                result.Tenants = 1;
                result.Refetches = result.EstsCalls;
                result.RequestsPerRefetch = result.EstsCalls > 0 ? result.Requests / (double)result.EstsCalls : null;
                context.Emit(result);
            }
            finally
            {
                foreach (ITokenSource instance in instances)
                {
                    instance.Dispose();
                }
            }
        }

        /// <summary>
        /// Every instance keeps calling across a refresh window, as a service under steady traffic does. Instances that
        /// share a distributed cache should refresh the token about once between them; instances that only consult their
        /// own in-memory cache on a hit each refresh it themselves.
        /// </summary>
        private static async Task FleetSteadyAsync(ScenarioContext context)
        {
            if (!TokenSourceFactory.HasL2(context.Mode))
            {
                context.Log("fleet-steady skipped: this mode has no distributed cache.");
                return;
            }

            int instanceCount = context.Options.GetInt("instances", context.Smoke ? 3 : 20);
            int refreshInSeconds = context.Options.GetInt("refresh-in-seconds", context.Smoke ? 4 : 330);
            int durationSeconds = context.Options.GetInt("duration-seconds", context.Smoke ? 6 : 300);
            int intervalMs = context.Options.GetInt("interval-ms", 100);
            const string tenant = "00000000-0000-4000-8000-00000000f1ef";
            string expected = FakeTokens.Signature(tenant, 0);

            using var ests = new FakeEsts(TimeSpan.Zero, BenchConstants.DefaultExpiresInSeconds, refreshInSeconds);
            using var sharedL2 = new FakeDistributedCache(TimeSpan.Zero);
            ITokenSource[] instances = Enumerable.Range(0, instanceCount)
                .Select(_ => context.CreateSource(ests, sharedL2: sharedL2))
                .ToArray();
            try
            {
                foreach (ITokenSource instance in instances)
                {
                    await instance.GetTokenAsync(tenant, 0, default).ConfigureAwait(false);
                }

                var measurement = Measurement.Start(ests, instances[0]);
                LoadResult load = await LoadGenerator.ClosedLoopAsync(
                    instanceCount,
                    1,
                    0,
                    TimeSpan.FromSeconds(durationSeconds),
                    async sequence =>
                    {
                        string token = await instances[sequence % instanceCount].GetTokenAsync(tenant, 0, default).ConfigureAwait(false);
                        await Task.Delay(intervalMs).ConfigureAwait(false);
                        return FakeTokens.Matches(token, expected) ? 0 : LoadGenerator.WrongToken;
                    }).ConfigureAwait(false);
                await Task.Delay(500).ConfigureAwait(false);

                PhaseResult result = measurement.Complete(
                    context, "fleet-steady", $"{instanceCount} instances, refresh_in {refreshInSeconds} s, {durationSeconds} s of traffic", instanceCount, load, instances[0]);
                result.Tenants = 1;
                result.Refetches = result.EstsCalls;
                result.RequestsPerRefetch = result.EstsCalls > 0 ? result.Requests / (double)result.EstsCalls : null;
                context.Emit(result);
            }
            finally
            {
                foreach (ITokenSource instance in instances)
                {
                    instance.Dispose();
                }
            }
        }

        private static async Task<LoadResult> SynchronizedFleetBurstAsync(ITokenSource[] instances, string tenant, string expected)
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var outcomes = new Task<BurstOutcome>[instances.Length];
            for (int i = 0; i < instances.Length; i++)
            {
                int instance = i;
                outcomes[i] = ExecuteAsync(instance);
            }

            var elapsed = Stopwatch.StartNew();
            gate.SetResult();
            BurstOutcome[] results = await Task.WhenAll(outcomes).ConfigureAwait(false);
            var load = new LoadResult { ByCategory = new[] { new LatencyHistogram() }, Elapsed = elapsed.Elapsed };
            foreach (BurstOutcome outcome in results)
            {
                if (outcome.Error is not null)
                {
                    load.Errors++;
                    load.FirstError ??= outcome.Error;
                }
                else if (outcome.Category == LoadGenerator.WrongToken)
                {
                    load.WrongTokens++;
                }
                else
                {
                    load.All.Record(outcome.ElapsedNanoseconds);
                    load.ByCategory[0].Record(outcome.ElapsedNanoseconds);
                }
            }

            return load;

            async Task<BurstOutcome> ExecuteAsync(int index)
            {
                await gate.Task.ConfigureAwait(false);
                long started = Stopwatch.GetTimestamp();
                try
                {
                    string token = await instances[index].GetTokenAsync(tenant, 0, default).ConfigureAwait(false);
                    long duration = (long)((Stopwatch.GetTimestamp() - started) * (1_000_000_000.0 / Stopwatch.Frequency));
                    int category = FakeTokens.Matches(token, expected) ? 0 : LoadGenerator.WrongToken;
                    return new BurstOutcome(duration, category, null);
                }
                catch (Exception ex)
                {
                    return new BurstOutcome(0, LoadGenerator.WrongToken, ex.GetType().Name + ": " + ex.Message);
                }
            }
        }
#endif

        public static int[] MemoryEntryCounts(Options options) =>
            options.GetInts("entries", options.Flag("smoke") ? new[] { 100 } : new[] { 1000, 10000, 20000 });

        private static async Task MemoryAsync(ScenarioContext context)
        {
            foreach (int count in MemoryEntryCounts(context.Options))
            {
                using var ests = new FakeEsts(TimeSpan.Zero);
                using ITokenSource source = context.CreateSource(ests);
                CollectFullGc();
                long before = GC.GetTotalMemory(forceFullCollection: true);

                string[] tenants = Tenants.Range(0xE000 + count % 0x1000, count);
                for (int i = 0; i < tenants.Length; i++)
                {
                    await source.GetTokenAsync(tenants[i], 0, default).ConfigureAwait(false);
                }

                CollectFullGc();
                long after = GC.GetTotalMemory(forceFullCollection: true);
                long retainedBytes = Math.Max(0, after - before - source.L2StoredBytes);
                var result = new PhaseResult
                {
                    Scenario = "memory",
                    Variant = $"{count} tokens",
                    Mode = context.Mode.ToString(),
                    Requests = count,
                    Tenants = count,
                    CacheEntries = source.CacheEntries,
                    RetainedBytes = retainedBytes,
                    RetainedBytesPerToken = retainedBytes / (double)count,
                    L2StoredBytes = source.L2StoredBytes,
                    EstsCalls = ests.TokenCalls,
                    EstsCallsPerRequest = ests.TokenCalls / (double)count,
                };
                context.Emit(result);
            }
        }

        private static void CollectFullGc()
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        }

        private readonly record struct BurstOutcome(long ElapsedNanoseconds, int Category, string Error);
    }
}
