// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Foundation;
using Microsoft.Identity.Client.Cache;
using Microsoft.Identity.Client.Cache.Items;
using Microsoft.Identity.Client.Cache.Keys;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.Utils;
using Security;

namespace Microsoft.Identity.Client.Platforms.iOS
{
    internal class iOSTokenCacheAccessor : ITokenCacheAccessor, INativeCacheExclusiveScope
    {
        public const string CacheKeyDelimiter = "-";

        private const bool _defaultSyncSetting = false;
        private const SecAccessible _defaultAccessiblityPolicy = SecAccessible.AfterFirstUnlockThisDeviceOnly;

        // Identifier for the keychain item used to retrieve current team ID
        private const string TeamIdKey = "DotNetTeamIDHint";
        private const string DefaultKeychainAccessGroup = "com.microsoft.adalcache";

        // Native mutations must be atomic across accessor instances in this process.
        private static readonly object s_cacheLock = new object();

        // Keychain items are shared across processes via the access group, so legacy migration also takes
        // an add-only keychain gate. The gate expires so a crashed process cannot block the cache forever.
        private const int GateCreatorType = 0x4D47;
        private const string GateService = "MsalLegacyKeyMigrationGate";
        private static readonly TimeSpan s_gateLease = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan s_gateWait = TimeSpan.FromSeconds(10);
        private static int s_gateDepth;

        private string _keychainGroup;
        private readonly RequestContext _requestContext;

        public void SetiOSKeychainSecurityGroup(string keychainSecurityGroup)
        {
            if (string.IsNullOrEmpty(keychainSecurityGroup))
            {
                _keychainGroup = GetTeamId() + '.' + DefaultKeychainAccessGroup;
            }
            else
            {
                _keychainGroup = GetTeamId() + '.' + keychainSecurityGroup;
            }
        }

        public void RunExclusive(Action action)
        {
            lock (s_cacheLock)
            {
                RunWithGate(action);
            }
        }

        // Callers must hold s_cacheLock, which also makes the depth counter safe.
        private void RunWithGate(Action action)
        {
            if (s_gateDepth > 0)
            {
                action();
                return;
            }

            AcquireGate();
            s_gateDepth++;
            try
            {
                action();
            }
            finally
            {
                s_gateDepth--;
                Remove(new IosKey(GateService, GateService, GateService, GateCreatorType));
            }
        }

        private void AcquireGate()
        {
            var gateKey = new IosKey(GateService, GateService, GateService, GateCreatorType);
            DateTime deadline = DateTime.UtcNow + s_gateWait;
            while (true)
            {
                var gateRecord = new SecRecord(SecKind.GenericPassword)
                {
                    Account = gateKey.iOSAccount,
                    Service = gateKey.iOSService,
                    Generic = gateKey.iOSGeneric,
                    CreatorType = gateKey.iOSType,
                    ValueData = NSData.FromString(
                        (DateTime.UtcNow + s_gateLease).Ticks.ToString(CultureInfo.InvariantCulture),
                        NSStringEncoding.UTF8),
                    AccessGroup = _keychainGroup,
                    Accessible = _defaultAccessiblityPolicy,
                    Synchronizable = _defaultSyncSetting,
                };

                SecStatusCode status = SecKeyChain.Add(gateRecord);
                if (status == SecStatusCode.Success)
                {
                    return;
                }

                if (status != SecStatusCode.DuplicateItem)
                {
                    throw new MsalClientException(
                        MsalError.CannotAccessPublisherKeyChain,
                        string.Format(
                            CultureInfo.InvariantCulture,
                            "Unable to coordinate a keychain cache migration. OSStatus: {0}",
                            (int)status));
                }

                if (long.TryParse(GetPayload(gateKey), NumberStyles.None, CultureInfo.InvariantCulture, out long expiry) &&
                    expiry < DateTime.UtcNow.Ticks)
                {
                    Remove(gateKey);
                    continue;
                }

                if (DateTime.UtcNow >= deadline)
                {
                    throw new MsalClientException(
                        MsalError.CannotAccessPublisherKeyChain,
                        "Timed out waiting for another process to finish a keychain cache migration.");
                }

                System.Threading.Thread.Sleep(10);
            }
        }

        private string GetTeamId()
        {
#pragma warning disable CA1422 // Validate platform compatibility
            var queryRecord = new SecRecord(SecKind.GenericPassword)
            {
                Service = "",
                Account = TeamIdKey,
                Accessible = SecAccessible.Always
            };
#pragma warning restore CA1422 // Validate platform compatibility

            SecRecord match = SecKeyChain.QueryAsRecord(queryRecord, out SecStatusCode resultCode);

            if (resultCode == SecStatusCode.ItemNotFound)
            {
                SecKeyChain.Add(queryRecord);
                match = SecKeyChain.QueryAsRecord(queryRecord, out resultCode);
            }

            if (resultCode == SecStatusCode.Success)
            {
                return match.AccessGroup.Split('.')[0];
            }

            throw new MsalClientException(
                MsalError.CannotAccessPublisherKeyChain,
                MsalErrorMessage.CannotAccessPublisherKeyChain);
        }

        public iOSTokenCacheAccessor()
        {
            SetiOSKeychainSecurityGroup(null);
        }

        public iOSTokenCacheAccessor(RequestContext requestContext) : this()
        {
            _requestContext = requestContext;
        }

#region SaveItem
        public void SaveAccessToken(MsalAccessTokenCacheItem item)
        {
            SaveCredential(item, cached => cached.iOSCacheKey, MsalAccessTokenCacheItem.FromJsonString,
                json => MsalAccessTokenCacheItem.FromJObject(JsonHelper.ParseIntoJsonObject(json), true));
        }

        public void SaveRefreshToken(MsalRefreshTokenCacheItem item)
        {
            SaveCredential(item, cached => cached.iOSCacheKey, MsalRefreshTokenCacheItem.FromJsonString,
                json => MsalRefreshTokenCacheItem.FromJObject(JsonHelper.ParseIntoJsonObject(json), true));
        }

        public void SaveIdToken(MsalIdTokenCacheItem item)
        {
            SaveCredential(item, cached => cached.iOSCacheKey, MsalIdTokenCacheItem.FromJsonString,
                json => MsalIdTokenCacheItem.FromJObject(JsonHelper.ParseIntoJsonObject(json), true));
        }

        public void SaveAccount(MsalAccountCacheItem item)
        {
            lock (s_cacheLock)
            {
                Save(item.iOSCacheKey, item.ToJsonString());
            }
        }
#endregion

#region GetItem
        public MsalIdTokenCacheItem GetIdToken(MsalAccessTokenCacheItem accessTokenCacheItem, bool isClientIdCaseSensitive = false)
        {
            var idTokenItem = accessTokenCacheItem.GetIdTokenItem(isClientIdCaseSensitive);
            var key = idTokenItem.iOSCacheKey;
            lock (s_cacheLock)
            {
                var cached = MsalIdTokenCacheItem.FromJsonString(GetPayload(key))
                    ?? ReadLegacy(idTokenItem, key, MsalIdTokenCacheItem.FromJsonString, out _);
                return cached is not null && string.Equals(cached.ClientId, idTokenItem.ClientId,
                    idTokenItem.IsClientIdCaseSensitive || cached.IsClientIdCaseSensitive
                        ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)
                    ? cached : null;
            }
        }

        public MsalAccountCacheItem GetAccount(MsalAccountCacheItem accountCacheItem)
        {
            return MsalAccountCacheItem.FromJsonString(GetPayload(accountCacheItem.iOSCacheKey));
        }
#endregion

#region DeleteItem
        public void DeleteAccessToken(MsalAccessTokenCacheItem item)
        {
            DeleteCredential(item, cached => cached.iOSCacheKey, MsalAccessTokenCacheItem.FromJsonString,
                json => MsalAccessTokenCacheItem.FromJObject(JsonHelper.ParseIntoJsonObject(json), true));
        }

        public void DeleteRefreshToken(MsalRefreshTokenCacheItem item)
        {
            DeleteCredential(item, cached => cached.iOSCacheKey, MsalRefreshTokenCacheItem.FromJsonString,
                json => MsalRefreshTokenCacheItem.FromJObject(JsonHelper.ParseIntoJsonObject(json), true));
        }

        public void DeleteIdToken(MsalIdTokenCacheItem item)
        {
            DeleteCredential(item, cached => cached.iOSCacheKey, MsalIdTokenCacheItem.FromJsonString,
                json => MsalIdTokenCacheItem.FromJObject(JsonHelper.ParseIntoJsonObject(json), true));
        }

        public void DeleteAccount(MsalAccountCacheItem item)
        {
            lock (s_cacheLock)
            {
                Remove(item.iOSCacheKey);
            }
        }

#endregion

        #region GetAllItems
        public List<MsalAccessTokenCacheItem> GetAllAccessTokens(string optionalPartitionKey = null, ILoggerAdapter requestlogger = null)
        {
            return GetPayloadAsString((int)MsalCacheKeys.iOSCredentialAttrType.AccessToken)
                .Select(x => MsalAccessTokenCacheItem.FromJsonString(x))
                .ToList();
        }

        public List<MsalRefreshTokenCacheItem> GetAllRefreshTokens(string optionalPartitionKey = null, ILoggerAdapter requestlogger = null)
        {
            return GetPayloadAsString((int)MsalCacheKeys.iOSCredentialAttrType.RefreshToken)
                .Select(x => MsalRefreshTokenCacheItem.FromJsonString(x))
                .ToList();
        }

        public List<MsalIdTokenCacheItem> GetAllIdTokens(string optionalPartitionKey = null, ILoggerAdapter requestlogger = null)
        {
            return GetPayloadAsString((int)MsalCacheKeys.iOSCredentialAttrType.IdToken)
                .Select(x => MsalIdTokenCacheItem.FromJsonString(x))
                .ToList();
        }

        public List<MsalAccountCacheItem> GetAllAccounts(string optionalPartitionKey = null, ILoggerAdapter requestlogger = null)
        {
            return GetPayloadAsString(MsalCacheKeys.iOSAuthorityTypeToAttrType[CacheAuthorityType.MSSTS.ToString()])
                .Select(x => MsalAccountCacheItem.FromJsonString(x))
                .ToList();
        }
        #endregion

        public int EntryCount { get; } = 0; // not implemented for iOS
        

        internal SecStatusCode TryGetBrokerApplicationToken(string clientId, out string appToken)
        {
            var queryRecord = new SecRecord(SecKind.GenericPassword)
            {
                AccessGroup = _keychainGroup,
                Account = clientId,
                Service = iOSBrokerConstants.iOSBroker,
            };

            SecRecord record = SecKeyChain.QueryAsRecord(queryRecord, out SecStatusCode resultCode);

            appToken = null;

            if (resultCode == SecStatusCode.Success)
            {
                appToken = record.ValueData.ToString(NSStringEncoding.UTF8);
            }

            return resultCode;
        }

        private string GetPayload(IiOSKey key)
        {
            var queryRecord = new SecRecord(SecKind.GenericPassword)
            {
                Account = key.iOSAccount,
                Service = key.iOSService,
                CreatorType = key.iOSType,
                AccessGroup = _keychainGroup
            };

            var match = SecKeyChain.QueryAsRecord(queryRecord, out SecStatusCode resultCode);

            return (resultCode == SecStatusCode.Success)
                ? match.ValueData.ToString(NSStringEncoding.UTF8)
                : string.Empty;
        }

        private ICollection<string> GetPayloadAsString(int type)
        {
            var queryRecord = new SecRecord(SecKind.GenericPassword)
            {
                CreatorType = type,
                AccessGroup = _keychainGroup
            };

            // Do not enumerate while migration temporarily has both legacy and exact-case records.
            lock (s_cacheLock)
            {
                SecRecord[] records = SecKeyChain.QueryAsRecord(queryRecord, int.MaxValue, out SecStatusCode resultCode);
                ICollection<string> res = new List<string>();

                if (resultCode == SecStatusCode.Success)
                {
                    foreach (var record in records)
                    {
                        res.Add(record.ValueData.ToString(NSStringEncoding.UTF8));
                    }
                }

                return res;
            }
        }

        private T ReadLegacy<T>(T query, IiOSKey key, Func<string, T> deserialize, out IiOSKey legacyKey)
            where T : MsalCredentialCacheItemBase
        {
            legacyKey = new IosKey(key.iOSAccount, key.iOSService.ToLowerInvariant(),
                key.iOSGeneric.ToLowerInvariant(), key.iOSType);
            if (!query.IsClientIdCaseSensitive ||
                string.Equals(key.iOSService, legacyKey.iOSService, StringComparison.Ordinal))
            {
                return null;
            }
            var item = deserialize(GetPayload(legacyKey));
            return item is not null &&
                string.Equals(item.ClientId, query.ClientId, StringComparison.Ordinal) &&
                item.MatchesAccountIdentity(query.HomeAccountId, query.RawClientInfo) &&
                (query is not MsalRefreshTokenCacheItem refreshToken ||
                    item is MsalRefreshTokenCacheItem cachedRefreshToken &&
                    string.Equals(cachedRefreshToken.OboCacheKey ?? "", refreshToken.OboCacheKey ?? "", StringComparison.Ordinal))
                ? item : null;
        }

        private static bool MatchesIdentity(MsalCredentialCacheItemBase item, MsalCredentialCacheItemBase query) =>
            item.MatchesAccountIdentity(query.HomeAccountId, query.RawClientInfo) &&
            string.Equals(item.ClientId, query.ClientId,
                item.IsClientIdCaseSensitive || query.IsClientIdCaseSensitive
                    ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) &&
            (query is not MsalRefreshTokenCacheItem refreshToken ||
                item is MsalRefreshTokenCacheItem cachedRefreshToken &&
                string.Equals(cachedRefreshToken.OboCacheKey ?? "", refreshToken.OboCacheKey ?? "", StringComparison.Ordinal));

        private void SaveCredential<T>(T item, Func<T, IiOSKey> getCacheKey, Func<string, T> deserialize,
            Func<string, T> deserializeExact)
            where T : MsalCredentialCacheItemBase
        {
            lock (s_cacheLock)
            {
                RunWithGate(() => SaveCredentialCore(item, getCacheKey, deserialize, deserializeExact));
            }
        }

        private void SaveCredentialCore<T>(T item, Func<T, IiOSKey> getCacheKey, Func<string, T> deserialize,
            Func<string, T> deserializeExact)
            where T : MsalCredentialCacheItemBase
        {
            {
                IiOSKey key = getCacheKey(item);
                IiOSKey preservedKey = null;
                string existingPayload = item.IsClientIdCaseSensitive ? GetPayload(key) : null;
                var existing = string.IsNullOrWhiteSpace(existingPayload) ? null : deserializeExact(existingPayload);
                if (existing is not null && existing.MatchesAccountIdentity(item.HomeAccountId, item.RawClientInfo))
                {
                    IiOSKey destination = getCacheKey(existing);
                    if (!string.Equals(destination.iOSService, key.iOSService, StringComparison.Ordinal) &&
                        string.Equals(destination.iOSService.ToLowerInvariant(), key.iOSService, StringComparison.Ordinal) &&
                        string.Equals(destination.iOSAccount, key.iOSAccount, StringComparison.Ordinal))
                    {
                        // Add-only must succeed before overwriting the legacy key; duplicates retain the newer entry.
                        var status = Save(destination, existing.ToJObject().ToString(), onlyIfMissing: true);
                        if (status != SecStatusCode.Success && status != SecStatusCode.DuplicateItem)
                        {
                            throw new MsalClientException(
                                MsalError.CannotAccessPublisherKeyChain,
                                string.Format(
                                    CultureInfo.InvariantCulture,
                                    "Unable to preserve a legacy keychain credential. OSStatus: {0}",
                                    (int)status));
                        }
                        if (status == SecStatusCode.Success)
                        {
                            preservedKey = destination;
                        }
                    }
                }

                SecStatusCode saveStatus;
                try
                {
                    saveStatus = Save(key, item.ToJObject().ToString());
                }
                catch
                {
                    if (preservedKey is not null)
                    {
                        RollbackPreservedCredential(preservedKey);
                    }
                    throw;
                }

                if (saveStatus != SecStatusCode.Success && preservedKey is not null)
                {
                    RollbackPreservedCredential(preservedKey);
                }

                if (saveStatus == SecStatusCode.Success &&
                    ReadLegacy(item, key, deserialize, out IiOSKey legacyKey) is not null)
                {
                    SecStatusCode removeStatus = Remove(legacyKey);
                    if (removeStatus != SecStatusCode.Success && removeStatus != SecStatusCode.ItemNotFound)
                    {
                        // Leaving both records visible would make lookups ambiguous or reuse the stale credential.
                        RollbackMigratedCredential(key, existingPayload);
                        if (preservedKey is not null)
                        {
                            RollbackPreservedCredential(preservedKey);
                        }

                        throw new MsalClientException(
                            MsalError.CannotAccessPublisherKeyChain,
                            string.Format(
                                CultureInfo.InvariantCulture,
                                "Unable to remove a legacy keychain credential. OSStatus: {0}",
                                (int)removeStatus));
                    }
                }
            }
        }

        private void RollbackMigratedCredential(IiOSKey key, string previousPayload)
        {
            bool restore = !string.IsNullOrWhiteSpace(previousPayload);
            SecStatusCode status = restore ? Save(key, previousPayload) : Remove(key);
            if (status != SecStatusCode.Success && (restore || status != SecStatusCode.ItemNotFound))
            {
                throw new MsalClientException(
                    MsalError.CannotAccessPublisherKeyChain,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Unable to roll back a migrated keychain credential. OSStatus: {0}",
                        (int)status));
            }
        }

        private void RollbackPreservedCredential(IiOSKey key)
        {
            SecStatusCode status = Remove(key);
            if (status != SecStatusCode.Success && status != SecStatusCode.ItemNotFound)
            {
                throw new MsalClientException(
                    MsalError.CannotAccessPublisherKeyChain,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "Unable to roll back a preserved legacy keychain credential. OSStatus: {0}",
                        (int)status));
            }
        }

        private void DeleteCredential<T>(T item, Func<T, IiOSKey> getCacheKey, Func<string, T> deserialize,
            Func<string, T> deserializeExact)
            where T : MsalCredentialCacheItemBase
        {
            lock (s_cacheLock)
            {
                RunWithGate(() => DeleteCredentialCore(item, getCacheKey, deserialize, deserializeExact));
            }
        }

        private void DeleteCredentialCore<T>(T item, Func<T, IiOSKey> getCacheKey, Func<string, T> deserialize,
            Func<string, T> deserializeExact)
            where T : MsalCredentialCacheItemBase
        {
            {
                IiOSKey key = getCacheKey(item);
                var cached = deserialize(GetPayload(key));
                if (cached is not null && MatchesIdentity(cached, item))
                {
                    Remove(key);
                }

                var exactItem = deserializeExact(item.ToJObject().ToString());
                IiOSKey exactKey = getCacheKey(exactItem);
                if (!string.Equals(exactKey.iOSService, key.iOSService, StringComparison.Ordinal) ||
                    !string.Equals(exactKey.iOSGeneric, key.iOSGeneric, StringComparison.Ordinal))
                {
                    string exactPayload = GetPayload(exactKey);
                    cached = string.IsNullOrWhiteSpace(exactPayload) ? null : deserializeExact(exactPayload);
                    if (cached is not null && MatchesIdentity(cached, item))
                    {
                        Remove(exactKey);
                    }
                }

                if (ReadLegacy(item, key, deserialize, out IiOSKey legacyKey) is not null)
                {
                    Remove(legacyKey);
                }
            }
        }

        private SecStatusCode Save(IiOSKey key, string payload, bool onlyIfMissing = false)
        {
            var recordToSave = new SecRecord(SecKind.GenericPassword)
            {
                Account = key.iOSAccount,
                Service = key.iOSService,
                Generic = key.iOSGeneric,
                CreatorType = key.iOSType,
                ValueData = NSData.FromString(payload, NSStringEncoding.UTF8),
                AccessGroup = _keychainGroup,
                Accessible = _defaultAccessiblityPolicy,
                Synchronizable = _defaultSyncSetting,
            };

            var secStatusCode = onlyIfMissing ? SecKeyChain.Add(recordToSave) : Update(recordToSave);

            if (!onlyIfMissing && secStatusCode == SecStatusCode.ItemNotFound)
            {
                secStatusCode = SecKeyChain.Add(recordToSave);
            }

            if (secStatusCode == SecStatusCode.MissingEntitlement)
            {
                throw new MsalClientException(
                MsalError.MissingEntitlements,
                string.Format(
                    CultureInfo.InvariantCulture,
                    MsalErrorMessage.MissingEntitlements,
                    recordToSave.AccessGroup));
            }

            return secStatusCode;
        }

        internal SecStatusCode SaveBrokerApplicationToken(string clientIdAsKey, string applicationToken)
        {
            // The broker application token is used starting w/iOS broker 6.3.19+ (v3)
            // If the application cannot be verified, an additional user consent dialog will be required the first time 
            // when the application is using the iOS broker. 
            // After initial user consent, the iOS broker will issue a token to the application that will 
            // grant application access to its own cache on subsequent broker invocations.
            // On subsequent calls, the application presents the application token to the iOS broker, this will prevent
            // the showing of the consent dialog.
            var recordToSave = new SecRecord(SecKind.GenericPassword)
            {
                Account = clientIdAsKey,
                Service = iOSBrokerConstants.iOSBroker,
                ValueData = NSData.FromString(applicationToken, NSStringEncoding.UTF8),
                AccessGroup = _keychainGroup,
                Accessible = _defaultAccessiblityPolicy,
                Synchronizable = _defaultSyncSetting
            };

            SecStatusCode secStatusCode = Update(recordToSave);

            if (secStatusCode == SecStatusCode.ItemNotFound)
            {
                secStatusCode = SecKeyChain.Add(recordToSave);
            }

            return secStatusCode;
        }

        private SecStatusCode Remove(IiOSKey key)
        {
            var record = new SecRecord(SecKind.GenericPassword)
            {
                Account = key.iOSAccount,
                Service = key.iOSService,
                CreatorType = key.iOSType,
                AccessGroup = _keychainGroup
            };

            return SecKeyChain.Remove(record);
        }

        private SecStatusCode Update(SecRecord updatedRecord)
        {
            var currentRecord = new SecRecord(SecKind.GenericPassword)
            {
                Account = updatedRecord.Account,
                Service = updatedRecord.Service,
                CreatorType = updatedRecord.CreatorType,
                AccessGroup = _keychainGroup
            };
            var attributesToUpdate = new SecRecord()
            {
                ValueData = updatedRecord.ValueData
            };

            return SecKeyChain.Update(currentRecord, attributesToUpdate);
        }

        private void RemoveByType(int type)
        {
            var queryRecord = new SecRecord(SecKind.GenericPassword)
            {
                CreatorType = type,
                AccessGroup = _keychainGroup
            };
            SecKeyChain.Remove(queryRecord);
        }

        public void Clear(ILoggerAdapter requestlogger = null)
        {
            lock (s_cacheLock)
            {
                RemoveByType((int)MsalCacheKeys.iOSCredentialAttrType.AccessToken);
                RemoveByType((int)MsalCacheKeys.iOSCredentialAttrType.RefreshToken);
                RemoveByType((int)MsalCacheKeys.iOSCredentialAttrType.IdToken);

                RemoveByType(MsalCacheKeys.iOSAuthorityTypeToAttrType[CacheAuthorityType.MSSTS.ToString()]);
            }
        }

        /// <summary>
        /// This method is used during token cache serialization which is not supported for iOS.
        /// </summary>
        public bool HasAccessOrRefreshTokens()
        {
            throw new NotSupportedException();
        }
   
        #region AppMetadata - not implemented on iOS
        public MsalAppMetadataCacheItem ReadAppMetadata(MsalAppMetadataCacheItem appMetadataItem)
        {
            //return MsalAppMetadataCacheItem.FromJsonString(GetPayload(appMetadataKey));
            throw new NotImplementedException();
        }

        public void WriteAppMetadata(MsalAppMetadataCacheItem appMetadata)
        {
            //Save(appMetadata.GetKey(), appMetadata.ToJsonString());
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
