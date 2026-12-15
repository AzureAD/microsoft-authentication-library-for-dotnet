using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.ApiConfig.Parameters;
using Microsoft.Identity.Client.Cache.Items;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.Internal.Requests;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Client.TelemetryCore.Internal.Events;
#if BENCHMARK_DOTNET
using BenchmarkDotNet.Attributes;
#endif

namespace Microsoft.Identity.Test.Performance
{
#if BENCHMARK_DOTNET
    [MemoryDiagnoser]
#endif
    public class TokenCacheLookupStorageBenchmarks
    {
        private const string Environment = "login.microsoftonline.com";
        private const string Tenant = "benchmark-tenant";
        private const string ClientId = "benchmark-client";
        private const string Audience = "https://authorization-server.example/";
        private const string Resource = "https://resource.example/api";
        private ConfidentialClientApplication _application;
        private ITokenCacheInternal _cache;
        private RejectNetworkFactory _httpFactory;
        private AuthenticationRequestParameters _hit;
        private AuthenticationRequestParameters _miss;
        private AuthenticationRequestParameters _partitionMiss;
        private AuthenticationRequestParameters _componentMiss;
        private AuthenticationRequestParameters _caseVariant;
        private AuthenticationRequestParameters _insert;
        private MsalTokenResponse _replacement;
        private MsalTokenResponse _insertion;
        private static readonly string s_replacement = new string('r', 1000);

#if BENCHMARK_DOTNET
        [ParamsSource(nameof(CacheSizes))]
#endif
        public (int Accounts, int TokensPerAccount) CacheSize { get; set; } = (1, 10);

        public IEnumerable<(int, int)> CacheSizes => new[] { (1, 10), (1, 100), (1, 1000), (1, 10000) };

#if BENCHMARK_DOTNET
#if IDJAG_SCOPE_POLICY
        [Params("Ordinary", "OrdinaryMixed", "IdJagMixed")]
#else
        [Params("Ordinary")]
#endif
#endif
        public string Scenario { get; set; } = "Ordinary";

        private bool IsMixed => Scenario != "Ordinary";
        private bool RequestIdJag => Scenario == "IdJagMixed";

#if !BENCHMARK_DOTNET
        public static async Task Main()
        {
#if IDJAG_SCOPE_POLICY
            string[] scenarios = { "Ordinary", "OrdinaryMixed", "IdJagMixed" };
#else
            string[] scenarios = { "Ordinary" };
#endif
            foreach (var size in new TokenCacheLookupStorageBenchmarks().CacheSizes)
            {
                foreach (string scenario in scenarios)
                {
                    var benchmark = new TokenCacheLookupStorageBenchmarks { CacheSize = size, Scenario = scenario };
                    try
                    {
                        await benchmark.SetupAsync().ConfigureAwait(false);
                        await benchmark.LookupHitAsync().ConfigureAwait(false);
                        await benchmark.LookupScopeMissAsync().ConfigureAwait(false);
                        await benchmark.LookupPartitionMissAsync().ConfigureAwait(false);
                        await benchmark.LookupComponentMissAsync().ConfigureAwait(false);
                        await benchmark.LookupCaseVariantAsync().ConfigureAwait(false);
                        await benchmark.ReplaceAsync().ConfigureAwait(false);
                        await benchmark.InsertAndRemoveAsync().ConfigureAwait(false);
                        if (benchmark.SerializeCache().Length == 0)
                        {
                            throw new InvalidOperationException("Serialized cache is empty.");
                        }
                        Console.WriteLine($"Validated {scenario}: {size}");
                    }
                    finally
                    {
                        benchmark.Cleanup();
                    }
                }
            }
        }
#endif

#if BENCHMARK_DOTNET
        [GlobalSetup]
#endif
        public async Task SetupAsync()
        {
            _httpFactory = new RejectNetworkFactory();
            _application = ConfidentialClientApplicationBuilder.Create(ClientId)
                .WithAuthority($"https://{Environment}/{Tenant}")
                .WithRedirectUri("https://app.example/callback")
                .WithClientSecret(Guid.NewGuid().ToString("N"))
                .WithInstanceDiscovery(false)
                .WithLegacyCacheCompatibility(false)
                .WithExperimentalFeatures()
                .WithHttpClientFactory(_httpFactory)
                .BuildConcrete();
            _cache = _application.UserTokenCacheInternal;
            for (int account = 0; account < CacheSize.Accounts; account++)
            {
                for (int token = 0; token < CacheSize.TokensPerAccount; token++)
                {
                    AddItem(account, token, false);
                    if (IsMixed)
                    {
                        AddItem(account, token, true);
                    }
                }
            }
            _hit = CreateRequest(0, "Files.Read0", RequestIdJag);
            _miss = CreateRequest(0, "Missing.Scope", RequestIdJag);
            _partitionMiss = CreateRequest(CacheSize.Accounts, "Files.Read0", RequestIdJag);
            _componentMiss = CreateRequest(0, "Files.Read0", RequestIdJag, unmatchedComponents: true);
            _caseVariant = CreateRequest(0, "files.read0", RequestIdJag);
            _insert = CreateRequest(0, "Files.New", RequestIdJag);
            _replacement = CreateResponse("Files.Read0", s_replacement);
            _insertion = CreateResponse("Files.New", new string('n', 1000));
            int expectedCount = CacheSize.Accounts * CacheSize.TokensPerAccount * (IsMixed ? 2 : 1);
            if (_cache.Accessor.GetAllAccessTokens().Count != expectedCount ||
                (await _cache.FindAccessTokenAsync(_hit).ConfigureAwait(false))?.Secret != Secret(0, 0, RequestIdJag) ||
                await _cache.FindAccessTokenAsync(_miss).ConfigureAwait(false) is not null ||
                await _cache.FindAccessTokenAsync(_partitionMiss).ConfigureAwait(false) is not null ||
                await _cache.FindAccessTokenAsync(_componentMiss).ConfigureAwait(false) is not null)
            {
                throw new InvalidOperationException("Cache lookup setup did not preserve the expected entries.");
            }
            var caseMatch = await _cache.FindAccessTokenAsync(_caseVariant).ConfigureAwait(false);
            if (RequestIdJag ? caseMatch is not null : caseMatch?.Secret != Secret(0, 0, false))
            {
                throw new InvalidOperationException("Cache lookup did not honor the scope comparison policy.");
            }
            await ReplaceAsync().ConfigureAwait(false);
            if ((await _cache.FindAccessTokenAsync(_hit).ConfigureAwait(false))?.Secret != s_replacement ||
                _cache.Accessor.GetAllAccessTokens().Count != expectedCount)
            {
                throw new InvalidOperationException("Cache replacement did not replace exactly one entry.");
            }
            if (IsMixed && (await _cache.FindAccessTokenAsync(CreateRequest(0, "Files.Read0", !RequestIdJag)).ConfigureAwait(false))?.Secret != Secret(0, 0, !RequestIdJag))
            {
                throw new InvalidOperationException("Replacing a token changed the other token kind.");
            }
            var inserted = await _cache.SaveTokenResponseAsync(_insert, _insertion).ConfigureAwait(false);
            if (_cache.Accessor.GetAllAccessTokens().Count != expectedCount + 1 ||
                (await _cache.FindAccessTokenAsync(_insert).ConfigureAwait(false))?.Secret != _insertion.AccessToken)
            {
                throw new InvalidOperationException("Cache insertion did not create one retrievable entry.");
            }
            _cache.Accessor.DeleteAccessToken(inserted.Item1);
            if (_cache.Accessor.GetAllAccessTokens().Count != expectedCount ||
                await _cache.FindAccessTokenAsync(_insert).ConfigureAwait(false) is not null)
            {
                throw new InvalidOperationException("Insertion cleanup did not restore the populated cache.");
            }
            byte[] serialized = SerializeCache();
            ((ITokenCacheSerializer)_cache).DeserializeMsalV3(serialized, shouldClearExistingCache: true);
            if (_cache.Accessor.GetAllAccessTokens().Count != expectedCount ||
                (await _cache.FindAccessTokenAsync(_hit).ConfigureAwait(false))?.Secret != s_replacement ||
                (IsMixed && (await _cache.FindAccessTokenAsync(CreateRequest(0, "Files.Read0", !RequestIdJag)).ConfigureAwait(false))?.Secret != Secret(0, 0, !RequestIdJag)))
            {
                throw new InvalidOperationException("Full-cache serialization changed stored token identities.");
            }
            Console.WriteLine($"Cache footprint: scenario={Scenario}; accounts={CacheSize.Accounts}; tokensPerAccountPerKind={CacheSize.TokensPerAccount}; entries={expectedCount}; serializedBytes={serialized.Length}");
        }

#if BENCHMARK_DOTNET
        [Benchmark]
#endif
        public Task LookupHitAsync() => _cache.FindAccessTokenAsync(_hit);

        internal Func<Task<bool>> CreateLookupOperation()
        {
            var request = CreateRequest(0, "Files.Read0", RequestIdJag);
            return async () => await _cache.FindAccessTokenAsync(request).ConfigureAwait(false) is not null;
        }

#if BENCHMARK_DOTNET
        [Benchmark]
#endif
        public Task LookupScopeMissAsync() => _cache.FindAccessTokenAsync(_miss);

    #if BENCHMARK_DOTNET
        [Benchmark]
    #endif
        public Task LookupPartitionMissAsync() => _cache.FindAccessTokenAsync(_partitionMiss);

    #if BENCHMARK_DOTNET
        [Benchmark]
    #endif
        public Task LookupComponentMissAsync() => _cache.FindAccessTokenAsync(_componentMiss);

    #if BENCHMARK_DOTNET
        [Benchmark]
    #endif
        public Task LookupCaseVariantAsync() => _cache.FindAccessTokenAsync(_caseVariant);

#if BENCHMARK_DOTNET
        [Benchmark]
#endif
        public Task ReplaceAsync() => _cache.SaveTokenResponseAsync(_hit, _replacement);

    #if BENCHMARK_DOTNET
        [Benchmark]
    #endif
        public async Task InsertAndRemoveAsync()
        {
            var inserted = await _cache.SaveTokenResponseAsync(_insert, _insertion).ConfigureAwait(false);
            _cache.Accessor.DeleteAccessToken(inserted.Item1);
        }

    #if BENCHMARK_DOTNET
        [Benchmark]
    #endif
        public byte[] SerializeCache() => ((ITokenCacheSerializer)_cache).SerializeMsalV3();

#if BENCHMARK_DOTNET
        [GlobalCleanup]
#endif
        public void Cleanup() => _httpFactory?.Dispose();

        private void AddItem(int account, int token, bool idJag)
        {
            var components = idJag ? new SortedList<string, string>(StringComparer.Ordinal)
            {
                ["msal.id_jag.audience"] = Audience,
                ["msal.id_jag.resource"] = Resource
            } : null;
            var item = new MsalAccessTokenCacheItem(Environment, ClientId,
                CreateResponse($"Files.Read{token}", Secret(account, token, idJag)), Tenant, HomeAccountId(account),
                cacheKeyComponents: components
#if IDJAG_SCOPE_POLICY
                , scopeCaseSensitive: idJag
#endif
            );
            _cache.Accessor.SaveAccessToken(item);
        }

        private AuthenticationRequestParameters CreateRequest(int account, string scope, bool idJag, bool unmatchedComponents = false)
        {
            var common = new AcquireTokenCommonParameters
            {
                Scopes = new[] { scope },
                ApiId = ApiEvent.ApiIds.AcquireTokenSilent
            };
#if IDJAG_SCOPE_POLICY
            if (idJag)
            {
                common.IdJagAudience = Audience;
                common.IdJagResource = unmatchedComponents ? Resource + "/missing" : Resource;
            }
#endif
            var context = new RequestContext(_application.ServiceBundle, Guid.NewGuid(), null)
            {
                ApiEvent = new ApiEvent(Guid.NewGuid())
            };
            var components = unmatchedComponents && !idJag ? new SortedList<string, string>
            {
                ["partition"] = "missing"
            } : null;
            return new AuthenticationRequestParameters(_application.ServiceBundle, _cache, common, context,
                _application.ServiceBundle.Config.Authority, HomeAccountId(account), components)
            {
                Account = new Account(HomeAccountId(account), "benchmark@example.test", Environment)
            };
        }

        private static string HomeAccountId(int account) => $"user-{account}.{Tenant}";
        private static string Secret(int account, int token, bool idJag) => $"{account}:{token}:{idJag}:" + new string('x', 1000);

        private static MsalTokenResponse CreateResponse(string scope, string secret) => new MsalTokenResponse
        {
            AccessToken = secret,
            TokenType = "Bearer",
            Scope = scope,
            ExpiresIn = 3600,
            ExtendedExpiresIn = 7200
        };

        private sealed class RejectNetworkFactory : IMsalHttpClientFactory, IDisposable
        {
            private readonly HttpClient _client = new HttpClient(new RejectNetworkHandler());
            public HttpClient GetHttpClient() => _client;
            public void Dispose() => _client.Dispose();
        }

        private sealed class RejectNetworkHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => throw new InvalidOperationException("Network access is outside the cache benchmark.");
        }
    }
}