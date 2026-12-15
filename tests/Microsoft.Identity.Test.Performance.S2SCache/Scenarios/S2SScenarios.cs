// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Globalization;
using System.Linq;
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
        public static readonly string[] All = { "cold", "mixed", "warm", "race" };

        // Scenarios pinned to a fixed CPU budget so throughput is CPU-bound and comparable across machines.
        public static readonly string[] Pinned = { "cold", "mixed", "warm" };

        public static Task RunAsync(string scenario, ScenarioContext context) => scenario switch
        {
            "cold" => ColdAsync(context),
            "mixed" => MixedAsync(context),
            "warm" => WarmAsync(context),
            "race" => RaceAsync(context),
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
    }
}
