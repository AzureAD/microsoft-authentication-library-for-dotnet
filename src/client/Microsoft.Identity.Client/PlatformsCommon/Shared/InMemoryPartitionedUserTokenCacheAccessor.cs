// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Identity.Client.Cache;
using Microsoft.Identity.Client.Cache.Items;
using Microsoft.Identity.Client.Cache.Keys;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.Utils;

namespace Microsoft.Identity.Client.PlatformsCommon.Shared
{
    /// <summary>
    /// Stores tokens for users.
    /// Partitions the access and refresh token collections by a user assertion hash in case of OBO and by home account ID otherwise.
    /// Partitions the ID token and account collections by home account ID.
    /// App metadata collection is not partitioned.
    /// </summary>
    internal class InMemoryPartitionedUserTokenCacheAccessor : ITokenCacheAccessor
    {
        // perf: do not use ConcurrentDictionary.Values as it takes a lock
        // internal for test only
        internal readonly ConcurrentDictionary<string, ConcurrentDictionary<string, MsalAccessTokenCacheItem>> AccessTokenCacheDictionary;
        internal readonly ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentDictionary<string, MsalAccessTokenCacheItem>>> AdditionalAccessTokenCachePartitions;
        internal readonly ConcurrentDictionary<string, ConcurrentDictionary<string, MsalRefreshTokenCacheItem>> RefreshTokenCacheDictionary;
        internal readonly ConcurrentDictionary<string, ConcurrentDictionary<string, MsalIdTokenCacheItem>> IdTokenCacheDictionary;
        internal readonly ConcurrentDictionary<string, ConcurrentDictionary<string, MsalAccountCacheItem>> AccountCacheDictionary;
        internal readonly ConcurrentDictionary<string, MsalAppMetadataCacheItem> AppMetadataDictionary;

        // static versions to support the "shared cache" mode
        private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, MsalAccessTokenCacheItem>> s_accessTokenCacheDictionary =
          new ConcurrentDictionary<string, ConcurrentDictionary<string, MsalAccessTokenCacheItem>>();
        private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentDictionary<string, MsalAccessTokenCacheItem>>> s_additionalAccessTokenCachePartitions =
            new ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentDictionary<string, MsalAccessTokenCacheItem>>>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, MsalRefreshTokenCacheItem>> s_refreshTokenCacheDictionary =
             new ConcurrentDictionary<string, ConcurrentDictionary<string, MsalRefreshTokenCacheItem>>();
        private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, MsalIdTokenCacheItem>> s_idTokenCacheDictionary =
             new ConcurrentDictionary<string, ConcurrentDictionary<string, MsalIdTokenCacheItem>>();
        private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, MsalAccountCacheItem>> s_accountCacheDictionary =
             new ConcurrentDictionary<string, ConcurrentDictionary<string, MsalAccountCacheItem>>();
        private static readonly ConcurrentDictionary<string, MsalAppMetadataCacheItem> s_appMetadataDictionary =
            new ConcurrentDictionary<string, MsalAppMetadataCacheItem>();

        private static int s_entryCount = 0;

        protected readonly ILoggerAdapter _logger;
        private readonly CacheOptions _tokenCacheAccessorOptions;

        private int _entryCount = 0;

        public int EntryCount => GetEntryCountRef();

        public InMemoryPartitionedUserTokenCacheAccessor(ILoggerAdapter logger, CacheOptions tokenCacheAccessorOptions)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _tokenCacheAccessorOptions = tokenCacheAccessorOptions ?? new CacheOptions();

            if (_tokenCacheAccessorOptions.UseSharedCache)
            {
                AccessTokenCacheDictionary = s_accessTokenCacheDictionary;
                AdditionalAccessTokenCachePartitions = s_additionalAccessTokenCachePartitions;
                RefreshTokenCacheDictionary = s_refreshTokenCacheDictionary;
                IdTokenCacheDictionary = s_idTokenCacheDictionary;
                AccountCacheDictionary = s_accountCacheDictionary;
                AppMetadataDictionary = s_appMetadataDictionary;
            }
            else
            {
                AccessTokenCacheDictionary = new ConcurrentDictionary<string, ConcurrentDictionary<string, MsalAccessTokenCacheItem>>();
                AdditionalAccessTokenCachePartitions = new ConcurrentDictionary<string, ConcurrentDictionary<string, ConcurrentDictionary<string, MsalAccessTokenCacheItem>>>(StringComparer.Ordinal);
                RefreshTokenCacheDictionary = new ConcurrentDictionary<string, ConcurrentDictionary<string, MsalRefreshTokenCacheItem>>();
                IdTokenCacheDictionary = new ConcurrentDictionary<string, ConcurrentDictionary<string, MsalIdTokenCacheItem>>();
                AccountCacheDictionary = new ConcurrentDictionary<string, ConcurrentDictionary<string, MsalAccountCacheItem>>();
                AppMetadataDictionary = new ConcurrentDictionary<string, MsalAppMetadataCacheItem>();
            }
        }

        #region Add
        public void SaveAccessToken(MsalAccessTokenCacheItem item)
        {
            string itemKey = item.CacheKey;
            string partitionKey = CacheKeyFactory.GetKeyFromCachedItem(item);

            var dictionary = GetAccessTokenDictionary(
                CacheKeyFactory.GetAccessTokenPartitionDiscriminator(item.AdditionalCacheKeyComponents), createIfMissing: true);
            var partition = dictionary.GetOrAdd(partitionKey, _ => new ConcurrentDictionary<string, MsalAccessTokenCacheItem>());
            bool added = partition.TryAdd(itemKey, item);
            // only increment the entry count if this is a new item
            if (added)
            {
                System.Threading.Interlocked.Increment(ref GetEntryCountRef());
            }
            else
            {
                partition[itemKey] = item;
            }
        }

        public void SaveRefreshToken(MsalRefreshTokenCacheItem item)
        {
            string itemKey = item.CacheKey;
            string partitionKey = CacheKeyFactory.GetKeyFromCachedItem(item);

            RefreshTokenCacheDictionary
                .GetOrAdd(partitionKey, _ => new ConcurrentDictionary<string, MsalRefreshTokenCacheItem>())[itemKey] = item;
        }

        public void SaveIdToken(MsalIdTokenCacheItem item)
        {
            string itemKey = item.CacheKey;
            string partitionKey = CacheKeyFactory.GetKeyFromCachedItem(item);

            IdTokenCacheDictionary
                .GetOrAdd(partitionKey, _ => new ConcurrentDictionary<string, MsalIdTokenCacheItem>())[itemKey] = item;
        }

        public void SaveAccount(MsalAccountCacheItem item)
        {
            string itemKey = item.CacheKey;
            string partitionKey = CacheKeyFactory.GetKeyFromCachedItem(item);

            AccountCacheDictionary
                .GetOrAdd(partitionKey, _ => new ConcurrentDictionary<string, MsalAccountCacheItem>())[itemKey] = item;
        }

        public void SaveAppMetadata(MsalAppMetadataCacheItem item)
        {
            string key = item.CacheKey;
            AppMetadataDictionary[key] = item;
        }
        #endregion

        #region Get

        public MsalIdTokenCacheItem GetIdToken(MsalAccessTokenCacheItem accessTokenCacheItem)
        {
            string partitionKey = CacheKeyFactory.GetIdTokenKeyFromCachedItem(accessTokenCacheItem);

            IdTokenCacheDictionary.TryGetValue(partitionKey, out var partition);
            if (partition != null && partition.TryGetValue(accessTokenCacheItem.GetIdTokenItem().CacheKey, out var idToken))
            {
                return idToken;
            }

            _logger.WarningPii(
                $"[Internal cache] Could not find an id token for the access token with key {accessTokenCacheItem.CacheKey}",
                $"[Internal cache] Could not find an id token for the access token for realm {accessTokenCacheItem.TenantId} ");
            return null;
        }

        public MsalAccountCacheItem GetAccount(MsalAccountCacheItem accountCacheItem)
        {
            string partitionKey = CacheKeyFactory.GetKeyFromAccount(accountCacheItem);

            AccountCacheDictionary.TryGetValue(partitionKey, out var partition);
            MsalAccountCacheItem cacheItem = null;
            partition?.TryGetValue(accountCacheItem.CacheKey, out cacheItem);
            return cacheItem;
        }

        public MsalAppMetadataCacheItem GetAppMetadata(MsalAppMetadataCacheItem appMetadataItem)
        {
            AppMetadataDictionary.TryGetValue(appMetadataItem.CacheKey, out MsalAppMetadataCacheItem cacheItem);
            return cacheItem;
        }
        #endregion

        #region Delete
        public void DeleteAccessToken(MsalAccessTokenCacheItem item)
        {
            string partitionKey = CacheKeyFactory.GetKeyFromCachedItem(item);

            var dictionary = GetAccessTokenDictionary(
                CacheKeyFactory.GetAccessTokenPartitionDiscriminator(item.AdditionalCacheKeyComponents), createIfMissing: false);
            if (dictionary is not null && dictionary.TryGetValue(partitionKey, out var partition))
            {
                bool removed = partition.TryRemove(item.CacheKey, out _);
                if (removed)
                {
                    System.Threading.Interlocked.Decrement(ref GetEntryCountRef());
                }
                else
                {
                    _logger.InfoPii(
                        () => $"[Internal cache] Cannot delete access token because it was not found in the cache. Key {item.CacheKey}.",
                        () => "[Internal cache] Cannot delete access token because it was not found in the cache.");
                }
            }
        }

        public void DeleteRefreshToken(MsalRefreshTokenCacheItem item)
        {
            string partitionKey = CacheKeyFactory.GetKeyFromCachedItem(item);

            RefreshTokenCacheDictionary.TryGetValue(partitionKey, out var partition);
            if (partition == null || !partition.TryRemove(item.CacheKey, out _))
            {
                _logger.InfoPii(
                    () => $"[Internal cache] Cannot delete refresh token because it was not found in the cache. Key {item.CacheKey}.",
                    () => "[Internal cache] Cannot delete refresh token because it was not found in the cache.");
            }
        }

        public void DeleteIdToken(MsalIdTokenCacheItem item)
        {
            string partitionKey = CacheKeyFactory.GetKeyFromCachedItem(item);

            IdTokenCacheDictionary.TryGetValue(partitionKey, out var partition);
            if (partition == null || !partition.TryRemove(item.CacheKey, out _))
            {
                _logger.InfoPii(
                    () => $"[Internal cache] Cannot delete ID token because it was not found in the cache. Key {item.CacheKey}.",
                    () => "[Internal cache] Cannot delete ID token because it was not found in the cache.");
            }
        }

        public void DeleteAccount(MsalAccountCacheItem item)
        {
            string partitionKey = CacheKeyFactory.GetKeyFromCachedItem(item);

            AccountCacheDictionary.TryGetValue(partitionKey, out var partition);
            if (partition == null || !partition.TryRemove(item.CacheKey, out _))
            {
                _logger.InfoPii(
                    () => $"[Internal cache] Cannot delete account because it was not found in the cache. Key {item.CacheKey}.",
                    () => "[Internal cache] Cannot delete account because it was not found in the cache");
            }
        }
        #endregion

        #region Get All

        /// WARNING: if partitionKey is null, this API is slow as it loads all tokens, not just from 1 partition. 
        /// It should only support external token caching, in the hope that the external token cache is partitioned.
        public virtual List<MsalAccessTokenCacheItem> GetAllAccessTokens(string partitionKey = null, ILoggerAdapter requestlogger = null, string partitionDiscriminator = null)
        {
            var logger = requestlogger ?? _logger;
            var dictionary = GetAccessTokenDictionary(partitionDiscriminator ?? string.Empty, createIfMissing: false);
            int partitionCount = dictionary?.Count ?? 0;
            var tokens = dictionary is null ? new List<MsalAccessTokenCacheItem>() : GetAccessTokens(dictionary, partitionKey);
            if (partitionDiscriminator is null)
            {
                foreach (var bucket in AdditionalAccessTokenCachePartitions)
                {
                    partitionCount += bucket.Value.Count;
                    tokens.AddRange(GetAccessTokens(bucket.Value, partitionKey));
                }
            }
            logger.Always($"[Internal cache] Total number of cache partitions found while getting access tokens: {partitionCount}");
            return tokens;
        }

        private ConcurrentDictionary<string, ConcurrentDictionary<string, MsalAccessTokenCacheItem>> GetAccessTokenDictionary(
            string partitionDiscriminator, bool createIfMissing)
        {
            if (partitionDiscriminator.Length == 0)
            {
                return AccessTokenCacheDictionary;
            }
            if (createIfMissing)
            {
                return AdditionalAccessTokenCachePartitions.GetOrAdd(partitionDiscriminator,
                    _ => new ConcurrentDictionary<string, ConcurrentDictionary<string, MsalAccessTokenCacheItem>>());
            }
            AdditionalAccessTokenCachePartitions.TryGetValue(partitionDiscriminator, out var dictionary);
            return dictionary;
        }

        private static List<MsalAccessTokenCacheItem> GetAccessTokens(
            ConcurrentDictionary<string, ConcurrentDictionary<string, MsalAccessTokenCacheItem>> dictionary,
            string partitionKey)
        {
            if (string.IsNullOrEmpty(partitionKey))
            {
                return dictionary.SelectMany(dict => dict.Value).Select(kv => kv.Value).ToList();
            }
            dictionary.TryGetValue(partitionKey, out var partition);
            return partition?.Select(kv => kv.Value).ToList() ?? new List<MsalAccessTokenCacheItem>();
        }

        /// WARNING: if partitionKey is null, this API is slow as it loads all tokens, not just from 1 partition. 
        /// It should only support external token caching, in the hope that the external token cache is partitioned.
        public virtual List<MsalRefreshTokenCacheItem> GetAllRefreshTokens(string partitionKey = null, ILoggerAdapter requestlogger = null)
        {
            List<MsalRefreshTokenCacheItem> result;
            var logger = requestlogger ?? _logger;
            logger.AlwaysPii(
                $"[Internal cache] Total number of cache partitions found while getting refresh tokens: {RefreshTokenCacheDictionary.Count}. PartitionKey {partitionKey}",
                $"[Internal cache] Total number of cache partitions found while getting refresh tokens: {RefreshTokenCacheDictionary.Count}. PartitionKey  {!string.IsNullOrEmpty(partitionKey)}");

            if (string.IsNullOrEmpty(partitionKey))
            {
                result = RefreshTokenCacheDictionary.SelectMany(dict => dict.Value).Select(kv => kv.Value).ToList();
                logger.Verbose(() => $"[Internal cache] GetAllRefreshTokens (no partition) found {result.Count} refresh tokens:");

            }
            else
            {
                RefreshTokenCacheDictionary.TryGetValue(partitionKey, out ConcurrentDictionary<string, MsalRefreshTokenCacheItem> partition);

                result = partition?.Select(kv => kv.Value)?.ToList() ?? CollectionHelpers.GetEmptyList<MsalRefreshTokenCacheItem>();
                if (logger.IsLoggingEnabled(LogLevel.Verbose))
                {
                    logger.Verbose(() => $"[Internal cache] GetAllRefreshTokens (with partition - exists? {partition != null})) found {result.Count} refresh tokens:");
                    if (RefreshTokenCacheDictionary.Count == 1 && result.Count == 0)
                    {
                        logger.VerbosePii(
                            () => $"[Internal cache] 0 RTs and 1 partition. Partition in cache is {RefreshTokenCacheDictionary.Keys.First()}",
                            () => "[Internal cache] 0 RTs and 1 partition] 0 RTs and 1 partition.");
                    }
                }
            }

            return result;
        }

        /// WARNING: if partitionKey is null, this API is slow as it loads all tokens, not just from 1 partition. 
        /// It should only support external token caching, in the hope that the external token cache is partitioned.
        public virtual List<MsalIdTokenCacheItem> GetAllIdTokens(string partitionKey = null, ILoggerAdapter requestlogger = null)
        {
            if (string.IsNullOrEmpty(partitionKey))
            {
                return IdTokenCacheDictionary.SelectMany(dict => dict.Value).Select(kv => kv.Value).ToList();
            }
            else
            {
                IdTokenCacheDictionary.TryGetValue(partitionKey, out ConcurrentDictionary<string, MsalIdTokenCacheItem> partition);
                return partition?.Select(kv => kv.Value)?.ToList() ?? CollectionHelpers.GetEmptyList<MsalIdTokenCacheItem>();
            }
        }

        /// WARNING: if partitionKey is null, this API is slow as it loads all tokens, not just from 1 partition. 
        /// It should only support external token caching, in the hope that the external token cache is partitioned.
        public virtual List<MsalAccountCacheItem> GetAllAccounts(string partitionKey = null, ILoggerAdapter requestlogger = null)
        {
            var logger = requestlogger ?? _logger;
            List<MsalAccountCacheItem> result;

            logger.AlwaysPii(
                $"[Internal cache] Total number of cache partitions found while getting accounts: {AccountCacheDictionary.Count}. PartitionKey {partitionKey}",
                $"[Internal cache] Total number of cache partitions found while getting accounts: {AccountCacheDictionary.Count}. PartitionKey  {!string.IsNullOrEmpty(partitionKey)}");

            if (string.IsNullOrEmpty(partitionKey))
            {
                result = AccountCacheDictionary.SelectMany(dict => dict.Value).Select(kv => kv.Value).ToList();
                logger.Verbose(() => $"[Internal cache] GetAllAccounts (no partition) found {result.Count} accounts.");
            }
            else
            {
                AccountCacheDictionary.TryGetValue(partitionKey, out ConcurrentDictionary<string, MsalAccountCacheItem> partition);
                result = partition?.Select(kv => kv.Value)?.ToList() ?? CollectionHelpers.GetEmptyList<MsalAccountCacheItem>();

                if (logger.IsLoggingEnabled(LogLevel.Verbose))
                {
                    logger.Verbose(() => $"[Internal cache] GetAllAccounts (with partition - exists? {partition != null}) found {result.Count} accounts.");
                    if (AccountCacheDictionary.Count == 1 && result.Count == 0)
                    {
                        // get dictionary first key                        
                        logger.VerbosePii(
                            () => $"[Internal cache] 0 RTs and 1 partition. Partition in cache is {AccountCacheDictionary.Keys.First()}",
                            () => "[Internal cache] 0 RTs and 1 partition] 0 RTs and 1 partition.");
                    }
                }
            }

            return result;
        }

        public virtual List<MsalAppMetadataCacheItem> GetAllAppMetadata()
        {
            return AppMetadataDictionary.Select(kv => kv.Value).ToList();
        }
        #endregion

        public void SetiOSKeychainSecurityGroup(string keychainSecurityGroup)
        {
            throw new NotImplementedException();
        }

        public virtual void Clear(ILoggerAdapter requestlogger = null)
        {
            var logger = requestlogger ?? _logger;
            logger.Always("[Internal cache] Clearing user token cache accessor.");
            AccessTokenCacheDictionary.Clear();
            AdditionalAccessTokenCachePartitions.Clear();
            RefreshTokenCacheDictionary.Clear();
            IdTokenCacheDictionary.Clear();
            AccountCacheDictionary.Clear();
            // app metadata isn't removable
            System.Threading.Interlocked.Exchange(ref GetEntryCountRef(), 0);

        }

        /// WARNING: this API is slow as it loads all tokens, not just from 1 partition. 
        /// It should only support external token caching, in the hope that the external token cache is partitioned.
        public virtual bool HasAccessOrRefreshTokens()
        {
            return RefreshTokenCacheDictionary.Any(partition => partition.Value.Count > 0) ||
                    AccessTokenCacheDictionary.Any(partition => partition.Value.Any(token => !token.Value.IsExpiredWithBuffer())) ||
                    AdditionalAccessTokenCachePartitions.Any(bucket => bucket.Value.Any(partition =>
                        partition.Value.Any(token => !token.Value.IsExpiredWithBuffer())));
        }

        private ref int GetEntryCountRef()
        {
            return ref _tokenCacheAccessorOptions.UseSharedCache ? ref s_entryCount : ref _entryCount;
        }

        public static void ClearStaticCacheForTest()
        {
            s_accessTokenCacheDictionary.Clear();
            s_additionalAccessTokenCachePartitions.Clear();
            s_refreshTokenCacheDictionary.Clear();
            s_idTokenCacheDictionary.Clear();
            s_accountCacheDictionary.Clear();
            s_appMetadataDictionary.Clear();
            Interlocked.Exchange(ref s_entryCount, 0);
        }
    }
}
