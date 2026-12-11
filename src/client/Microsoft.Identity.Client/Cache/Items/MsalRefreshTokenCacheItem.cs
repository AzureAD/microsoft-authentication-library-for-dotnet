// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Identity.Client.Cache.Keys;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Client.Utils;
using JObject = System.Text.Json.Nodes.JsonObject;

namespace Microsoft.Identity.Client.Cache.Items
{
    internal class MsalRefreshTokenCacheItem : MsalCredentialCacheItemBase
    {
        internal MsalRefreshTokenCacheItem()
        {
            CredentialType = StorageJsonValues.CredentialTypeRefreshToken;
        }

        internal MsalRefreshTokenCacheItem(
            string preferredCacheEnv,
            string clientId,
            MsalTokenResponse response,
            string homeAccountId,
            SortedList<string, string> cacheKeyComponents = null,
            bool isClientIdCaseSensitive = false)
            : this(
                  preferredCacheEnv,
                  clientId,
                  response.RefreshToken,
                  response.ClientInfo,
                  response.FamilyId,
                  homeAccountId,
                  cacheKeyComponents,
                  isClientIdCaseSensitive)
        {
        }

        internal MsalRefreshTokenCacheItem(
            string preferredCacheEnv,
            string clientId,
            string secret,
            string rawClientInfo,
            string familyId,
            string homeAccountId,
            SortedList<string, string> cacheKeyComponents = null,
            bool isClientIdCaseSensitive = false)
            : this()
        {
            ClientId = clientId;
            IsClientIdCaseSensitive = isClientIdCaseSensitive;
            Environment = preferredCacheEnv;
            Secret = secret;
            RawClientInfo = rawClientInfo;
            FamilyId = isClientIdCaseSensitive ? null : familyId;
            HomeAccountId = homeAccountId;

            // Do not partition FRTs — they are shared across apps by design
            if (string.IsNullOrWhiteSpace(FamilyId) && cacheKeyComponents != null && cacheKeyComponents.Any())
            {
                AdditionalCacheKeyComponents = cacheKeyComponents;
            }

            InitCacheKey();
        }

        //Internal for test
        internal void InitCacheKey()
        {
            string key;
            // FRT
            if (!string.IsNullOrWhiteSpace(FamilyId))
            {
                char d = MsalCacheKeys.CacheKeyDelimiter;
                key = $"{HomeAccountId}{d}{Environment}{d}{StorageJsonValues.CredentialTypeRefreshToken}{d}{FamilyId}{d}{d}".ToLowerInvariant();

            }
            else if (AdditionalCacheKeyComponents != null && AdditionalCacheKeyComponents.Count > 0)
            {
                // Pass the partition hash through additionalKeys so it is included
                // in the ToLowerInvariant() call inside GetCredentialKey, keeping
                // cache key casing consistent with the AT partition pattern.
                key = MsalCacheKeys.GetCredentialKey(
                       IsClientIdCaseSensitive,
                       HomeAccountId,
                       Environment,
                       StorageJsonValues.CredentialTypeRefreshToken,
                       ClientId,
                       tenantId: null,
                       scopes: null,
                       CoreHelpers.ComputeAccessTokenExtCacheKey(AdditionalCacheKeyComponents));
            }
            else
            {
                key = MsalCacheKeys.GetCredentialKey(
                       IsClientIdCaseSensitive,
                       HomeAccountId,
                       Environment,
                       StorageJsonValues.CredentialTypeRefreshToken,
                       ClientId,
                       tenantId: null,
                       scopes: null);
            }

            CacheKey = key;

            iOSCacheKeyLazy = new Lazy<IiOSKey>(() => InitiOSKey());
        }

        internal string ToLogString(bool piiEnabled = false)
        {
            string additionalKeys = AdditionalCacheKeyComponents != null && AdditionalCacheKeyComponents.Count > 0
                ? CoreHelpers.ComputeAccessTokenExtCacheKey(AdditionalCacheKeyComponents)
                : null;

            return MsalCacheKeys.GetCredentialKey(
                IsClientIdCaseSensitive,
                piiEnabled ? HomeAccountId : HomeAccountId?.GetHashCode().ToString(),
                Environment,
                StorageJsonValues.CredentialTypeRefreshToken,
                ClientId,
                tenantId: null,
                scopes: null,
                additionalKeys);
        }

        #region iOS
        private IiOSKey InitiOSKey()
        {
            string iOSService = GetiOSService();

            string iOSGeneric = GetiOSGeneric();

            string iOSAccount = MsalCacheKeys.GetiOSAccountKey(HomeAccountId, Environment);

            int iOSType = (int)MsalCacheKeys.iOSCredentialAttrType.RefreshToken;

            return new IosKey(iOSAccount, iOSService, iOSGeneric, iOSType);
        }

        private string GetiOSGeneric()
        {

            // FRT
            if (!string.IsNullOrWhiteSpace(FamilyId))
            {
                return $"{StorageJsonValues.CredentialTypeRefreshToken}{MsalCacheKeys.CacheKeyDelimiter}{FamilyId}{MsalCacheKeys.CacheKeyDelimiter}".ToLowerInvariant();
            }

            return MsalCacheKeys.GetiOSGenericKey(IsClientIdCaseSensitive, StorageJsonValues.CredentialTypeRefreshToken, ClientId, tenantId: null);

        }

        public string GetiOSService()
        {
            // FRT
            if (!string.IsNullOrWhiteSpace(FamilyId))
            {
                return $"{StorageJsonValues.CredentialTypeRefreshToken}{MsalCacheKeys.CacheKeyDelimiter}{FamilyId}{MsalCacheKeys.CacheKeyDelimiter}{MsalCacheKeys.CacheKeyDelimiter}".ToLowerInvariant();
            }

            if (AdditionalCacheKeyComponents != null && AdditionalCacheKeyComponents.Count > 0)
            {
                return MsalCacheKeys.GetiOSServiceKey(
                    IsClientIdCaseSensitive,
                    StorageJsonValues.CredentialTypeRefreshToken,
                    ClientId,
                    tenantId: null,
                    scopes: null,
                    CoreHelpers.ComputeAccessTokenExtCacheKey(AdditionalCacheKeyComponents));
            }

            return MsalCacheKeys.GetiOSServiceKey(IsClientIdCaseSensitive, StorageJsonValues.CredentialTypeRefreshToken, ClientId, tenantId: null, scopes: null);
        }

        #endregion

        /// <summary>
        /// Optional. A value here means the token in an FRT.
        /// </summary>
        public string FamilyId { get; set; }

        /// <summary>
        /// Used to find the token in the cache.
        /// Can be a token assertion hash (normal OBO flow) or a user provided key (long-running OBO flow).
        /// </summary>
        internal string OboCacheKey { get; set; }

        /// <summary>
        /// Family Refresh Tokens, can be used for all clients part of the family
        /// </summary>
        public bool IsFRT => !string.IsNullOrEmpty(FamilyId);

        /// <summary>
        /// Additional key-value components used to partition this RT in the cache.
        /// Never set on FRTs (family refresh tokens are shared across apps).
        /// </summary>
        internal SortedList<string, string> AdditionalCacheKeyComponents { get; private set; }

        public string CacheKey { get; private set; }

        private Lazy<IiOSKey> iOSCacheKeyLazy;
        public IiOSKey iOSCacheKey => iOSCacheKeyLazy.Value;

        internal MsalRefreshTokenCacheItem CloneForSnapshot()
        {
            return new MsalRefreshTokenCacheItem(
                Environment ?? "", ClientId ?? "", Secret ?? "",
                RawClientInfo ?? "", FamilyId ?? "", HomeAccountId ?? "",
                AdditionalCacheKeyComponents is null ? null :
                    new SortedList<string, string>(AdditionalCacheKeyComponents),
                IsClientIdCaseSensitive)
            {
                OboCacheKey = OboCacheKey ?? "",
                CredentialType = CredentialType ?? "",
                AdditionalFieldsJson = AdditionalFieldsJson
            };
        }

        internal static MsalRefreshTokenCacheItem FromJsonString(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            return FromJObject(JsonHelper.ParseIntoJsonObject(json));
        }

        internal static MsalRefreshTokenCacheItem FromJObject(JObject j, bool isClientIdCaseSensitive = false)
        {
            var item = new MsalRefreshTokenCacheItem();
            item.FamilyId = JsonHelper.ExtractExistingOrEmptyString(j, StorageJsonKeys.FamilyId);
            item.OboCacheKey = JsonHelper.ExtractExistingOrEmptyString(j, StorageJsonKeys.UserAssertionHash);

            var additionalCacheKeyComponents = JsonHelper.ExtractInnerJsonAsDictionary(j, StorageJsonKeys.CacheExtensions);
            if (additionalCacheKeyComponents != null && string.IsNullOrWhiteSpace(item.FamilyId))
            {
                item.AdditionalCacheKeyComponents = new SortedList<string, string>(additionalCacheKeyComponents);
            }

            item.PopulateFieldsFromJObject(j);
            item.IsClientIdCaseSensitive |= isClientIdCaseSensitive;
            if (item.IsClientIdCaseSensitive)
            {
                item.FamilyId = null;
            }
            item.InitCacheKey();

            return item;
        }

        internal override JObject ToJObject()
        {
            var json = base.ToJObject();
            SetItemIfValueNotNull(json, StorageJsonKeys.FamilyId, FamilyId);
            SetItemIfValueNotNull(json, StorageJsonKeys.UserAssertionHash, OboCacheKey);

            if (AdditionalCacheKeyComponents != null && AdditionalCacheKeyComponents.Count > 0)
            {
                StoreDictionaryInJson(json, StorageJsonKeys.CacheExtensions, AdditionalCacheKeyComponents);
            }

            return json;
        }

        private static void StoreDictionaryInJson(JObject json, string key, IDictionary<string, string> values)
        {
            if (values != null)
            {
                var innerJson = new JObject();
                foreach (var kvp in values)
                {
                    innerJson[kvp.Key] = kvp.Value;
                }
                json[key] = innerJson;
            }
        }

        internal string ToJsonString()
        {
            return ToJObject().ToString();
        }
    }
}
