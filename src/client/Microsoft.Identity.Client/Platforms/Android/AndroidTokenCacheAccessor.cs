// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Android.App;
using Android.Content;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.Identity.Client.Cache;
using Microsoft.Identity.Client.Cache.Items;
using Microsoft.Identity.Client.Cache.Keys;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.Utils;

namespace Microsoft.Identity.Client.Platforms.Android
{
    internal class AndroidTokenCacheAccessor : ITokenCacheAccessor, ILegacyCacheIdentityFilter, INativeCacheExclusiveScope
    {
        private const string AccessTokenSharedPreferenceName = "com.microsoft.identity.client.accessToken";
        private const string RefreshTokenSharedPreferenceName = "com.microsoft.identity.client.refreshToken";
        private const string IdTokenSharedPreferenceName = "com.microsoft.identity.client.idToken";
        private const string AccountSharedPreferenceName = "com.microsoft.identity.client.Account";

        // Native mutations must be atomic across accessor instances in this process.
        private static readonly object s_cacheLock = new object();

        public void RunExclusive(Action action)
        {
            lock (s_cacheLock)
            {
                action();
            }
        }

        private readonly (ISharedPreferences Legacy, ISharedPreferences Subject) _accessTokenSharedPreference;
        private readonly (ISharedPreferences Legacy, ISharedPreferences Subject) _refreshTokenSharedPreference;
        private readonly (ISharedPreferences Legacy, ISharedPreferences Subject) _idTokenSharedPreference;
        private readonly (ISharedPreferences Legacy, ISharedPreferences Subject) _accountSharedPreference;

        private readonly RequestContext _requestContext;

        public AndroidTokenCacheAccessor() : this(requestContext: null)
        {
        }

        public AndroidTokenCacheAccessor(RequestContext requestContext)
            : this(name => Application.Context.GetSharedPreferences(name, FileCreationMode.Private), requestContext)
        {
        }

        internal AndroidTokenCacheAccessor(Func<string, ISharedPreferences> getPreferences, RequestContext requestContext)
        {
            if (getPreferences is null)
            {
                throw new ArgumentNullException(nameof(getPreferences));
            }

            _requestContext = requestContext;
            _accessTokenSharedPreference = OpenPreferences(AccessTokenSharedPreferenceName);
            _refreshTokenSharedPreference = OpenPreferences(RefreshTokenSharedPreferenceName);
            _idTokenSharedPreference = OpenPreferences(IdTokenSharedPreferenceName);
            _accountSharedPreference = OpenPreferences(AccountSharedPreferenceName);

            (ISharedPreferences Legacy, ISharedPreferences Subject) OpenPreferences(string name)
            {
                var legacy = getPreferences(name);
                // Separate storage makes legacy collisions ineligible without changing shared cache formats.
                var subject = getPreferences(name + ".subject.v1");
                if (legacy is null || subject is null)
                {
                    throw new MsalClientException(MsalError.FailedToCreateSharedPreference, "Fail to create SharedPreference");
                }

                return (legacy, subject);
            }
        }

        #region SaveItem
        public void SaveAccessToken(MsalAccessTokenCacheItem item)
        {
            Save(item, cached => cached.CacheKey, _accessTokenSharedPreference, MsalAccessTokenCacheItem.FromJsonString,
                json => MsalAccessTokenCacheItem.FromJObject(JsonHelper.ParseIntoJsonObject(json), true));
        }

        public void SaveRefreshToken(MsalRefreshTokenCacheItem item)
        {
            Save(item, cached => cached.CacheKey, _refreshTokenSharedPreference, MsalRefreshTokenCacheItem.FromJsonString,
                json => MsalRefreshTokenCacheItem.FromJObject(JsonHelper.ParseIntoJsonObject(json), true));
        }

        public void SaveIdToken(MsalIdTokenCacheItem item)
        {
            Save(item, cached => cached.CacheKey, _idTokenSharedPreference, MsalIdTokenCacheItem.FromJsonString,
                json => MsalIdTokenCacheItem.FromJObject(JsonHelper.ParseIntoJsonObject(json), true));
        }

        public void SaveAccount(MsalAccountCacheItem item)
        {
            Save(item, cached => cached.CacheKey, _accountSharedPreference, MsalAccountCacheItem.FromJsonString);
        }

        private static (ISharedPreferences Preferences, string Key) GetStorage(
            MsalCacheItemBase item, string cacheKey, (ISharedPreferences Legacy, ISharedPreferences Subject) store)
        {
            item.IsAndroidCacheItem = true;
            // Length-prefix the exact subject so neither case folding nor delimiters can merge identities.
            return item.IsAndroidSubject
                ? (store.Subject, item.HomeAccountId.Length.ToString(CultureInfo.InvariantCulture) + ":" + item.HomeAccountId + ":" + cacheKey)
                : (store.Legacy, cacheKey);
        }

        private static void Save<T>(T item, Func<T, string> getCacheKey,
            (ISharedPreferences Legacy, ISharedPreferences Subject) store, Func<string, T> deserialize,
            Func<string, T> deserializeExact = null) where T : MsalCacheItemBase
        {
            lock (s_cacheLock)
            {
                string cacheKey = getCacheKey(item);
                var storage = GetStorage(item, cacheKey, store);
                string existingPayload = storage.Preferences.GetString(storage.Key, null);
                var existing = Read(existingPayload, deserialize);
                if (!item.IsAndroidSubject && existing?.IsAndroidSubject == true)
                {
                    throw new MsalClientException(MsalError.UserMismatch,
                        "A legacy Android subject entry conflicts with this account. Clear the cache and sign in again.");
                }

                var legacy = ReadLegacy(item, cacheKey, store, deserialize, out string legacyKey);
                var editor = storage.Preferences.Edit();
                if (item is MsalCredentialCacheItemBase { IsClientIdCaseSensitive: true } &&
                    existing is not null && existing.MatchesAccountIdentity(item.HomeAccountId, item.RawClientInfo))
                {
                    existing = Read(existingPayload, deserializeExact);
                    string existingKey = getCacheKey(existing);
                    var destination = GetStorage(existing, existingKey, store);
                    if (!string.Equals(destination.Key, storage.Key, StringComparison.Ordinal) &&
                        string.Equals(GetStorage(existing, existingKey.ToLowerInvariant(), store).Key, storage.Key, StringComparison.Ordinal) &&
                        destination.Preferences.GetString(destination.Key, null) is null)
                    {
                        // Preserve the collided legacy entry without replacing an already-upgraded credential.
                        editor.PutString(destination.Key, existing.ToJObject().ToString());
                    }
                }
                editor.PutString(storage.Key, item.ToJObject().ToString());
                if (legacy is not null)
                {
                    editor.Remove(legacyKey);
                }
                if (item is MsalRefreshTokenCacheItem { IsClientIdCaseSensitive: true } refreshToken)
                {
                    // Older OIDC responses containing foci stored client refresh tokens under a family key.
                    foreach (string familyKey in GetLegacyFamilyRefreshTokenKeys(refreshToken, storage, store))
                    {
                        editor.Remove(familyKey);
                    }
                }
                editor.Apply();
            }
        }

        private static List<string> GetLegacyFamilyRefreshTokenKeys(MsalRefreshTokenCacheItem query,
            (ISharedPreferences Preferences, string Key) storage, (ISharedPreferences Legacy, ISharedPreferences Subject) store)
        {
            var keys = new List<string>();
            foreach (var entry in storage.Preferences.All)
            {
                if (string.Equals(entry.Key, storage.Key, StringComparison.Ordinal) || entry.Value is not string json)
                {
                    continue;
                }

                var cached = Read(json, MsalRefreshTokenCacheItem.FromJsonString);
                if (cached is not null && !string.IsNullOrEmpty(cached.FamilyId) &&
                    string.Equals(cached.Environment, query.Environment, StringComparison.OrdinalIgnoreCase) &&
                    MatchesIdentity(cached, query) &&
                    string.Equals(GetStorage(cached, cached.CacheKey, store).Key, entry.Key, StringComparison.Ordinal))
                {
                    keys.Add(entry.Key);
                }
            }

            return keys;
        }
        #endregion

        #region DeleteItem
        public void DeleteAccessToken(MsalAccessTokenCacheItem item)
        {
            Delete(item, item.CacheKey, _accessTokenSharedPreference, MsalAccessTokenCacheItem.FromJsonString,
                json => MsalAccessTokenCacheItem.FromJObject(JsonHelper.ParseIntoJsonObject(json), true),
                cached => cached.CacheKey);
        }

        public void DeleteRefreshToken(MsalRefreshTokenCacheItem item)
        {
            Delete(item, item.CacheKey, _refreshTokenSharedPreference, MsalRefreshTokenCacheItem.FromJsonString,
                json => MsalRefreshTokenCacheItem.FromJObject(JsonHelper.ParseIntoJsonObject(json), true),
                cached => cached.CacheKey);
        }

        public void DeleteIdToken(MsalIdTokenCacheItem item)
        {
            Delete(item, item.CacheKey, _idTokenSharedPreference, MsalIdTokenCacheItem.FromJsonString,
                json => MsalIdTokenCacheItem.FromJObject(JsonHelper.ParseIntoJsonObject(json), true),
                cached => cached.CacheKey);
        }

        public void DeleteAccount(MsalAccountCacheItem item)
        {
            Delete(item, item.CacheKey, _accountSharedPreference, MsalAccountCacheItem.FromJsonString);

        }

        private static void Delete<T>(T item, string cacheKey,
            (ISharedPreferences Legacy, ISharedPreferences Subject) store, Func<string, T> deserialize)
            where T : MsalCacheItemBase
        {
            lock (s_cacheLock)
            {
                var storage = GetStorage(item, cacheKey, store);
                var editor = storage.Preferences.Edit();
                editor.Remove(storage.Key);
                if (ReadLegacy(item, cacheKey, store, deserialize, out string legacyKey) is not null)
                {
                    editor.Remove(legacyKey);
                }
                editor.Apply();
            }
        }

        private static void Delete<T>(T item, string cacheKey,
            (ISharedPreferences Legacy, ISharedPreferences Subject) store, Func<string, T> deserialize,
            Func<string, T> deserializeExact, Func<T, string> getCacheKey) where T : MsalCacheItemBase
        {
            lock (s_cacheLock)
            {
                var storage = GetStorage(item, cacheKey, store);
                var editor = storage.Preferences.Edit();
                var cached = Read(storage.Preferences.GetString(storage.Key, null), deserialize);
                if (cached is not null && MatchesIdentity(cached, item))
                {
                    editor.Remove(storage.Key);
                }

                var exactItem = deserializeExact(item.ToJObject().ToString());
                string exactKey = getCacheKey(exactItem);
                var exactStorage = GetStorage(exactItem, exactKey, store);
                if (!string.Equals(exactStorage.Key, storage.Key, StringComparison.Ordinal))
                {
                    string exactPayload = exactStorage.Preferences.GetString(exactStorage.Key, null);
                    cached = string.IsNullOrWhiteSpace(exactPayload) ? null : Read(exactPayload, deserializeExact);
                    if (cached is not null && MatchesIdentity(cached, item))
                    {
                        editor.Remove(exactStorage.Key);
                    }
                }

                if (ReadLegacy(item, cacheKey, store, deserialize, out string legacyKey) is not null)
                {
                    editor.Remove(legacyKey);
                }
                editor.Apply();
            }
        }

        private static void DeleteAll((ISharedPreferences Legacy, ISharedPreferences Subject) store)
        {
            var editor = store.Legacy.Edit();
            editor.Clear();
            editor.Apply();
            editor = store.Subject.Edit();
            editor.Clear();
            editor.Apply();
        }

        public void Clear(ILoggerAdapter requestlogger)
        {
            lock (s_cacheLock)
            {
                DeleteAll(_accessTokenSharedPreference);
                DeleteAll(_refreshTokenSharedPreference);
                DeleteAll(_idTokenSharedPreference);
                DeleteAll(_accountSharedPreference);
            }
        }

        #endregion

        #region GetItem
        public MsalIdTokenCacheItem GetIdToken(MsalAccessTokenCacheItem accessTokenCacheItem, bool isClientIdCaseSensitive = false)
        {
            var item = accessTokenCacheItem.GetIdTokenItem(isClientIdCaseSensitive);
            return GetItem(item, item.CacheKey, _idTokenSharedPreference, MsalIdTokenCacheItem.FromJsonString);
        }
        #endregion

        #region GetAll
        public List<MsalAccessTokenCacheItem> GetAllAccessTokens(string optionalPartitionKey = null, ILoggerAdapter requestlogger = null)
        {
            return GetAll(_accessTokenSharedPreference, MsalAccessTokenCacheItem.FromJsonString, requestlogger);
        }

        public List<MsalRefreshTokenCacheItem> GetAllRefreshTokens(string optionalPartitionKey = null, ILoggerAdapter requestlogger = null)
        {
            return GetAll(_refreshTokenSharedPreference, MsalRefreshTokenCacheItem.FromJsonString, requestlogger);
        }

        public List<MsalIdTokenCacheItem> GetAllIdTokens(string optionalPartitionKey = null, ILoggerAdapter requestlogger = null)
        {
            return GetAll(_idTokenSharedPreference, MsalIdTokenCacheItem.FromJsonString, requestlogger);
        }

        public List<MsalAccountCacheItem> GetAllAccounts(string optionalPartitionKey = null, ILoggerAdapter requestlogger = null)
        {
            return GetAll(_accountSharedPreference, MsalAccountCacheItem.FromJsonString, requestlogger);
        }

        private List<T> GetAll<T>((ISharedPreferences Legacy, ISharedPreferences Subject) store,
            Func<string, T> deserialize, ILoggerAdapter logger) where T : MsalCacheItemBase
        {
            var items = ReadAll(store, deserialize, logger);
            var ambiguousIdentities = GetAmbiguousIdentities();
            if (items.RemoveAll(item => ambiguousIdentities.Contains(GetIdentityKey(item))) > 0)
            {
                (logger ?? _requestContext?.Logger)?.Warning("Ignoring ambiguous Android account identities; clear the cache and sign in again.");
            }

            return items;
        }

        private List<T> ReadAll<T>((ISharedPreferences Legacy, ISharedPreferences Subject) store,
            Func<string, T> deserialize, ILoggerAdapter logger = null, bool includeLegacySubjects = false) where T : MsalCacheItemBase
        {
            var items = store.Legacy.All.Values.Cast<string>().Select(json => Read(json, deserialize)).ToList();
            if (!includeLegacySubjects && items.RemoveAll(item => item.IsAndroidSubject) > 0)
            {
                (logger ?? _requestContext?.Logger)?.Warning("Ignoring legacy Android subject entries; sign-in is required.");
            }

            items.AddRange(store.Subject.All.Values.Cast<string>().Select(json => Read(json, deserialize)));
            return items;
        }

        private HashSet<string> GetAmbiguousIdentities()
        {
            var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_accessTokenSharedPreference.Legacy.All.Count == 0 &&
                _refreshTokenSharedPreference.Legacy.All.Count == 0 &&
                _idTokenSharedPreference.Legacy.All.Count == 0 &&
                _accountSharedPreference.Legacy.All.Count == 0)
            {
                return ambiguous;
            }

            // IAccount does not encode identity provenance. Keep both sides of a mixed collision
            // ineligible, including orphaned credentials, so removal cannot reactivate the other side.
            // Legacy subject records remain identity evidence even though they cannot be acquired.
            return GetAmbiguousIdentities(ReadAllItems(), GetIdentityKey);
        }

        private static HashSet<string> GetAmbiguousIdentities(
            IEnumerable<MsalCacheItemBase> items, Func<MsalCacheItemBase, string> getKey)
        {
            var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var identities = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                string key = getKey(item);
                if (string.IsNullOrEmpty(key))
                {
                    continue;
                }

                if (identities.TryGetValue(key, out bool isSubject) && isSubject != item.IsAndroidSubject)
                {
                    ambiguous.Add(key);
                }
                else
                {
                    identities[key] = item.IsAndroidSubject;
                }
            }

            return ambiguous;
        }

        private IEnumerable<MsalCacheItemBase> ReadAllItems()
        {
            return ReadAll(_accessTokenSharedPreference, MsalAccessTokenCacheItem.FromJsonString, includeLegacySubjects: true)
                .Cast<MsalCacheItemBase>()
                .Concat(ReadAll(_refreshTokenSharedPreference, MsalRefreshTokenCacheItem.FromJsonString, includeLegacySubjects: true))
                .Concat(ReadAll(_idTokenSharedPreference, MsalIdTokenCacheItem.FromJsonString, includeLegacySubjects: true))
                .Concat(ReadAll(_accountSharedPreference, MsalAccountCacheItem.FromJsonString, includeLegacySubjects: true));
        }

        private IEnumerable<MsalCacheItemBase> ReadIdentityEvidence(IEnumerable<string> environments) =>
            ReadAllItems().Where(item => environments is null || environments.ContainsOrdinalIgnoreCase(item.Environment));

        public Func<string, bool> GetAccountFilter(IEnumerable<string> environments)
        {
            var ambiguous = GetAmbiguousIdentities(ReadIdentityEvidence(environments), item => item.HomeAccountId);
            return homeAccountId => !ambiguous.Contains(homeAccountId);
        }

        public Func<IAccount, string, bool> GetLegacyAccountFilter(IEnumerable<string> environments)
        {
            var items = ReadIdentityEvidence(environments).ToList();
            var ambiguous = GetAmbiguousIdentities(items, item => item.HomeAccountId);
            var homeAccountIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var usernames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var uniqueIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                // ADAL itself may be the only remaining CI-backed side of a collision.
                if (item.IsAndroidSubject || ambiguous.Contains(item.HomeAccountId))
                {
                    homeAccountIds.Add(item.HomeAccountId);
                    uniqueIds.Add(AccountId.ParseFromString(item.HomeAccountId)?.ObjectId);
                    string username = item is MsalAccountCacheItem account
                        ? account.PreferredUsername
                        : (item as MsalIdTokenCacheItem)?.GetUsername();
                    if (!string.IsNullOrEmpty(username))
                    {
                        usernames.Add(username);
                    }
                }
            }

            return (account, uniqueId) => !homeAccountIds.Contains(account.HomeAccountId?.Identifier) &&
                !usernames.Contains(account.Username) &&
                (account.HomeAccountId is not null || string.IsNullOrEmpty(uniqueId) || !uniqueIds.Contains(uniqueId));
        }

        private static string GetIdentityKey(MsalCacheItemBase item)
        {
            string environment = item.Environment ?? string.Empty;
            return environment.Length.ToString(CultureInfo.InvariantCulture) + ":" + environment + item.HomeAccountId;
        }

        private T GetItem<T>(MsalCacheItemBase query, string cacheKey,
            (ISharedPreferences Legacy, ISharedPreferences Subject) store, Func<string, T> deserialize) where T : MsalCacheItemBase
        {
            lock (s_cacheLock)
            {
                var storage = GetStorage(query, cacheKey, store);
                var item = Read(storage.Preferences.GetString(storage.Key, null), deserialize)
                   ?? ReadLegacy(query, cacheKey, store, deserialize, out _);
                if (item is null || (MatchesIdentity(item, query) &&
                   !GetAmbiguousIdentities().Contains(GetIdentityKey(item))))
                {
                   return item;
                }
            }

            _requestContext?.Logger.Warning("Ignoring an Android cache record with a different or ambiguous identity.");
            return null;
        }

        private static T ReadLegacy<T>(MsalCacheItemBase query, string cacheKey,
            (ISharedPreferences Legacy, ISharedPreferences Subject) store, Func<string, T> deserialize,
            out string legacyKey) where T : MsalCacheItemBase
        {
            var storage = GetStorage(query, cacheKey.ToLowerInvariant(), store);
            legacyKey = storage.Key;
            if (query is not MsalCredentialCacheItemBase { IsClientIdCaseSensitive: true } ||
                string.Equals(cacheKey, cacheKey.ToLowerInvariant(), StringComparison.Ordinal))
            {
                return null;
            }
            var item = Read(storage.Preferences.GetString(storage.Key, null), deserialize);
            return item is not null && MatchesIdentity(item, query) ? item : null;
        }

        private static bool MatchesIdentity(MsalCacheItemBase item, MsalCacheItemBase query) =>
            item.MatchesAccountIdentity(query.HomeAccountId, query.RawClientInfo) &&
            (query is not MsalCredentialCacheItemBase credential ||
                item is MsalCredentialCacheItemBase cached &&
                string.Equals(cached.ClientId, credential.ClientId,
                    credential.IsClientIdCaseSensitive || cached.IsClientIdCaseSensitive
                        ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)) &&
            (query is not MsalRefreshTokenCacheItem refreshToken ||
                item is MsalRefreshTokenCacheItem cachedRefreshToken &&
                string.Equals(cachedRefreshToken.OboCacheKey ?? "", refreshToken.OboCacheKey ?? "", StringComparison.Ordinal));

        private static T Read<T>(string json, Func<string, T> deserialize) where T : MsalCacheItemBase
        {
            var item = deserialize(json);
            if (item is not null)
            {
                item.IsAndroidCacheItem = true;
            }

            return item;
        }
        #endregion

        public int EntryCount { get; } = 0; // not implemented for Android

        public MsalAccountCacheItem GetAccount(MsalAccountCacheItem accountCacheItem)
        {
            return GetItem(accountCacheItem, accountCacheItem.CacheKey, _accountSharedPreference, MsalAccountCacheItem.FromJsonString);
        }

        /// <summary>
        /// This method is used during token cache serialization which is not supported for Android.
        /// </summary>
        public bool HasAccessOrRefreshTokens()
        {
            throw new NotSupportedException();
        }

        #region App Metadata - not used on Android
        public MsalAppMetadataCacheItem ReadAppMetadata(MsalAppMetadataCacheItem appMetadataItem)
        {
            throw new NotImplementedException();
        }

        public void WriteAppMetadata(MsalAppMetadataCacheItem appMetadata)
        {
            throw new NotImplementedException();
        }

        public void SaveAppMetadata(MsalAppMetadataCacheItem item)
        {
            throw new NotImplementedException();
        }

        public List<MsalAppMetadataCacheItem> GetAllAppMetadata()
        {
            throw new NotImplementedException();
        }

        public MsalAppMetadataCacheItem GetAppMetadata(MsalAppMetadataCacheItem appMetadataItem)
        {
            throw new NotImplementedException();
        }
        #endregion
    }
}
