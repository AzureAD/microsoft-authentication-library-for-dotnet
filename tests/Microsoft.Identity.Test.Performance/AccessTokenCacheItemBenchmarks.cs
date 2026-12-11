using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Identity.Client.Cache.Items;
using Microsoft.Identity.Client.OAuth2;
#if BENCHMARK_DOTNET
using BenchmarkDotNet.Attributes;
#endif

namespace Microsoft.Identity.Test.Performance
{
#if BENCHMARK_DOTNET
    [MemoryDiagnoser]
#endif
    public class AccessTokenCacheItemBenchmarks
    {
        private MsalTokenResponse _response;
        private SortedList<string, string> _components;
        private MsalAccessTokenCacheItem _item;
        private string _serialized;

#if BENCHMARK_DOTNET
        [Params(1, 8)]
#endif
        public int ScopeCount { get; set; } = 1;

#if BENCHMARK_DOTNET
        [Params(false, true)]
#endif
        public bool WithAdditionalComponents { get; set; }

#if BENCHMARK_DOTNET
#if IDJAG_SCOPE_POLICY
        [Params(false, true)]
#else
        [Params(false)]
#endif
#endif
        public bool CaseSensitive { get; set; }

        public int SerializedBytes => Encoding.UTF8.GetByteCount(_serialized);

#if BENCHMARK_DOTNET
        [GlobalSetup]
#endif
        public void Setup()
        {
            _response = new MsalTokenResponse
            {
                AccessToken = new string('x', 1000),
                TokenType = "Bearer",
                Scope = string.Join(" ", Enumerable.Range(0, ScopeCount).Select(index => $"Files.Read{index}")),
                ExpiresIn = 3600,
                ExtendedExpiresIn = 7200
            };
            _components = WithAdditionalComponents
                ? new SortedList<string, string>(CaseSensitive ? StringComparer.Ordinal : null)
                {
                    [CaseSensitive ? "msal.id_jag.audience" : "session"] = "https://authorization-server.example/",
                    [CaseSensitive ? "msal.id_jag.resource" : "partition"] = "https://resource.example/api"
                }
                : null;
            _item = CreateItem();
            _serialized = _item.ToJsonString();
            if (_item.CacheKey != MsalAccessTokenCacheItem.FromJsonString(_serialized).CacheKey ||
                _item.CacheKey != _item.CloneForSnapshot().CacheKey)
            {
                throw new InvalidOperationException("Benchmark setup changed cache identity during a round trip.");
            }
        }

#if BENCHMARK_DOTNET
        [Benchmark]
#endif
        public object Construct() => CreateItem();

#if BENCHMARK_DOTNET
        [Benchmark]
#endif
        public string Serialize() => _item.ToJsonString();

#if BENCHMARK_DOTNET
        [Benchmark]
#endif
        public object Deserialize() => MsalAccessTokenCacheItem.FromJsonString(_serialized);

#if BENCHMARK_DOTNET
        [Benchmark]
#endif
        public object SnapshotClone() => _item.CloneForSnapshot();

        private MsalAccessTokenCacheItem CreateItem() => new MsalAccessTokenCacheItem(
            "login.microsoftonline.com", "benchmark-client", _response, "benchmark-tenant", "benchmark-user",
            cacheKeyComponents: _components
#if IDJAG_SCOPE_POLICY
            , scopeCaseSensitive: CaseSensitive
#endif
        );
    }
}