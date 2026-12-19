// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Identity.Client.AuthScheme;
using Microsoft.Identity.Client.Cache.Keys;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Client.Utils;

using System.Text.Json.Nodes;
using System.Text.Json;
using JObject = System.Text.Json.Nodes.JsonObject;

namespace Microsoft.Identity.Client.Cache.Items
{
    internal class MsalAccessTokenCacheItem : MsalCredentialCacheItemBase
    {
        private string[] _extraKeyParts;
        private string _credentialDescriptor;

        internal MsalAccessTokenCacheItem(
            string preferredCacheEnv,
            string clientId,
            MsalTokenResponse response,
            string tenantId,
            string homeAccountId,
            string keyId = null,
            string oboCacheKey = null,
            IEnumerable<string> persistedCacheParameters = null,
            SortedList<string, string> cacheKeyComponents = null,
            bool scopeCaseSensitive = false)
            : this(
                scopes: ScopeHelper.OrderScopesAlphabetically(response.Scope, scopeCaseSensitive), // order scopes to avoid cache duplication. This is not in the hot path.
                cachedAt: DateTimeOffset.UtcNow,
                expiresOn: DateTimeHelpers.DateTimeOffsetFromDuration(response.ExpiresIn),
                extendedExpiresOn: DateTimeHelpers.DateTimeOffsetFromDuration(response.ExtendedExpiresIn),
                refreshOn: DateTimeHelpers.DateTimeOffsetFromDuration(response.RefreshIn),
                tenantId: tenantId,
                keyId: keyId,
                tokenType: response.TokenType,
                scopeCaseSensitive: scopeCaseSensitive)
        {
            Environment = preferredCacheEnv;
            ClientId = clientId;
            Secret = response.AccessToken;
            RawClientInfo = response.ClientInfo;
            HomeAccountId = homeAccountId;
            OboCacheKey = oboCacheKey;

            InitializeAdditionalCacheKeyComponents(cacheKeyComponents);
#if !MOBILE
            PersistedCacheParameters = AcquireCacheParametersFromResponse(persistedCacheParameters, response.ExtensionData);
#endif
            InitCacheKey();
        }

#if !MOBILE
        private IDictionary<string, string> AcquireCacheParametersFromResponse(
                                                    IEnumerable<string> persistedCacheParameters,
                                                    Dictionary<string, JsonElement> extraDataFromResponse)
        {
            if (persistedCacheParameters == null || !persistedCacheParameters.Any())
            {
                return null;
            }

            var cacheParameters = extraDataFromResponse?
                                    .Where(x => persistedCacheParameters.Contains(x.Key, StringComparer.InvariantCultureIgnoreCase))
                                    .ToDictionary(x => x.Key, x => x.Value.ToString());
            return cacheParameters;
        }
        
        internal void AddAdditionalCacheParameters(Dictionary<string, string> additionalCacheParameters)
        {
            if (additionalCacheParameters != null)
            {
                if (PersistedCacheParameters == null)
                {
                    PersistedCacheParameters = new Dictionary<string, string>(additionalCacheParameters);
                }
                else
                {
                    foreach (var kvp in additionalCacheParameters)
                    {
                        PersistedCacheParameters[kvp.Key] = kvp.Value;
                    }
                }
            }
        }

#endif
        internal /* for test */ MsalAccessTokenCacheItem(
            string preferredCacheEnv,
            string clientId,
            string scopes,
            string tenantId,
            string secret,
            DateTimeOffset cachedAt,
            DateTimeOffset expiresOn,
            DateTimeOffset extendedExpiresOn,
            string rawClientInfo,
            string homeAccountId,
            string keyId = null,
            DateTimeOffset? refreshOn = null,
            string tokenType = StorageJsonValues.TokenTypeBearer,
            string oboCacheKey = null,
            SortedList<string, string> cacheKeyComponents = null,
            bool scopeCaseSensitive = false)
            : this(scopes, cachedAt, expiresOn, extendedExpiresOn, refreshOn, tenantId, keyId, tokenType, scopeCaseSensitive)
        {
            Environment = preferredCacheEnv;
            ClientId = clientId;
            Secret = secret;
            RawClientInfo = rawClientInfo;
            HomeAccountId = homeAccountId;
            OboCacheKey = oboCacheKey;

            InitializeAdditionalCacheKeyComponents(cacheKeyComponents);

            InitCacheKey();
        }

        private MsalAccessTokenCacheItem(
            string scopes,
            DateTimeOffset cachedAt,
            DateTimeOffset expiresOn,
            DateTimeOffset extendedExpiresOn,
            DateTimeOffset? refreshOn,
            string tenantId,
            string keyId,
            string tokenType,
            bool scopeCaseSensitive = false)
        {
            CredentialType = StorageJsonValues.CredentialTypeAccessToken;

            ScopeString = scopes;
            ScopeSet = scopeCaseSensitive
                ? ScopeHelper.ConvertStringToCaseSensitiveScopeSet(scopes)
                : ScopeHelper.ConvertStringToScopeSet(scopes);

            ExpiresOn = expiresOn;
            ExtendedExpiresOn = extendedExpiresOn;
            RefreshOn = refreshOn;

            TenantId = tenantId ?? "";
            KeyId = keyId;
            TokenType = tokenType;

            CachedAt = cachedAt;
        }

        /// <summary>
        /// Creates a new object with a different expires on
        /// </summary>
        internal MsalAccessTokenCacheItem WithExpiresOn(DateTimeOffset expiresOn)
        {
            MsalAccessTokenCacheItem newAtItem = new MsalAccessTokenCacheItem(
               Environment,
               ClientId,
               ScopeString,
               TenantId,
               Secret,
               CachedAt,
               expiresOn,
               ExtendedExpiresOn,
               RawClientInfo,
               HomeAccountId,
               KeyId,
               RefreshOn,
               TokenType,
               OboCacheKey,
               AdditionalCacheKeyComponents,
               ScopeCaseSensitive);

            return newAtItem;
        }

        private static SortedList<string, string> CopyAdditionalCacheKeyComponents(IDictionary<string, string> components, bool scopeCaseSensitive)
        {
            var comparer = scopeCaseSensitive ? StringComparer.Ordinal : null;
            return new SortedList<string, string>(components, comparer);
        }

        private void InitializeAdditionalCacheKeyComponents(SortedList<string, string> cacheKeyComponents)
        {
            if (cacheKeyComponents != null && cacheKeyComponents.Any())
            {
                AdditionalCacheKeyComponents = ScopeCaseSensitive && !ReferenceEquals(cacheKeyComponents.Comparer, StringComparer.Ordinal)
                    ? CopyAdditionalCacheKeyComponents(cacheKeyComponents, scopeCaseSensitive: true)
                    : cacheKeyComponents;
                CredentialType = StorageJsonValues.CredentialTypeAccessTokenExtended;
            }
        }

        //internal for test
        internal void InitCacheKey()
        {
            _extraKeyParts = null;
            _credentialDescriptor = StorageJsonValues.CredentialTypeAccessToken;

            if (AuthSchemeHelper.StoreTokenTypeInCacheKey(TokenType))
            {
                _extraKeyParts = new[] { TokenType };
                _credentialDescriptor = StorageJsonValues.CredentialTypeAccessTokenWithAuthScheme;
            }

            if (AdditionalCacheKeyComponents != null)
            {
                _credentialDescriptor = StorageJsonValues.CredentialTypeAccessTokenExtended;
                string additionalKey = CoreHelpers.ComputeAccessTokenExtCacheKey(AdditionalCacheKeyComponents);
                if (_extraKeyParts != null)
                {
                    _extraKeyParts = _extraKeyParts.Concat(new[] { additionalKey }).ToArray();
                }
                else
                {
                    _extraKeyParts = new[] { additionalKey };
                }
            }

            if (ScopeCaseSensitive)
            {
                CacheKey = MsalCacheKeys.GetCaseSensitiveCredentialKey(
                    HomeAccountId, Environment, _credentialDescriptor + "-cs", ClientId, TenantId, ScopeString, _extraKeyParts);
            }
            else
            {
                CacheKey = MsalCacheKeys.GetCredentialKey(
                    HomeAccountId, Environment, _credentialDescriptor, ClientId, TenantId, ScopeString, _extraKeyParts);
            }

            iOSCacheKeyLazy = new Lazy<IiOSKey>(InitiOSKey);
        }

        internal string ToLogString(bool piiEnabled = false)
        {
            string accountId = piiEnabled ? HomeAccountId : HomeAccountId?.GetHashCode().ToString();
            return ScopeCaseSensitive
                ? MsalCacheKeys.GetCaseSensitiveCredentialKey(accountId, Environment, _credentialDescriptor + "-cs", ClientId, TenantId, ScopeString, _extraKeyParts)
                : MsalCacheKeys.GetCredentialKey(accountId, Environment, _credentialDescriptor, ClientId, TenantId, ScopeString, _extraKeyParts);
        }

        #region iOS

        private IiOSKey InitiOSKey()
        {
            string iOSAccount = MsalCacheKeys.GetiOSAccountKey(HomeAccountId, Environment);

            string iOSService = ScopeCaseSensitive
                ? MsalCacheKeys.GetCaseSensitiveiOSServiceKey(_credentialDescriptor + "-cs", ClientId, TenantId, ScopeString, _extraKeyParts)
                : MsalCacheKeys.GetiOSServiceKey(_credentialDescriptor, ClientId, TenantId, ScopeString, _extraKeyParts);

            string iOSGeneric = MsalCacheKeys.GetiOSGenericKey(_credentialDescriptor, ClientId, TenantId);

            int iOSType = (int)MsalCacheKeys.iOSCredentialAttrType.AccessToken;

            return new IosKey(iOSAccount, iOSService, iOSGeneric, iOSType);
        }

        #endregion

        internal string TenantId
        {
            get; private set;
        }

        /// <summary>
        /// Used to find the token in the cache. 
        /// Can be a token assertion hash (normal OBO flow) or a user provided key (long-running OBO flow).
        /// </summary>
        internal string OboCacheKey { get; set; }

        /// <summary>
        /// Used when the token is bound to a public / private key pair which is identified by a key id (kid). 
        /// Currently used by PoP tokens
        /// </summary>
        internal string KeyId { get; }

        internal string TokenType { get; }

        internal HashSet<string> ScopeSet { get; }

        internal bool ScopeCaseSensitive => ReferenceEquals(ScopeSet.Comparer, StringComparer.Ordinal);

        internal string ScopeString { get; }

        internal DateTimeOffset ExpiresOn { get; private set; }

        internal DateTimeOffset ExtendedExpiresOn { get; private set; }

        internal DateTimeOffset? RefreshOn { get; private set; }

        internal DateTimeOffset CachedAt { get; private set; }

        public bool IsExtendedLifeTimeToken { get; set; }

        internal string CacheKey { get; private set; }

        internal SortedList<string, string> AdditionalCacheKeyComponents { get; private set; }

        /// <summary>
        /// Additional parameters that were requested in the token request and are stored in the cache.
        /// These are acquired from the response and are stored in the cache for later use.
        /// </summary>
        internal IDictionary<string, string> PersistedCacheParameters { get; private set; }

        private Lazy<IiOSKey> iOSCacheKeyLazy;
        public IiOSKey iOSCacheKey => iOSCacheKeyLazy.Value;

        internal MsalAccessTokenCacheItem CloneForSnapshot()
        {
            // Match V3 timestamp precision and omit request-only state such as IsExtendedLifeTimeToken.
            var copy = new MsalAccessTokenCacheItem(
                ScopeString ?? "", NormalizeSnapshotTimestamp(CachedAt),
                NormalizeSnapshotTimestamp(ExpiresOn),
                NormalizeSnapshotTimestamp(ExtendedExpiresOn),
                RefreshOn.HasValue && NormalizeSnapshotTimestamp(RefreshOn.Value).ToUnixTimeSeconds() != 0
                    ? NormalizeSnapshotTimestamp(RefreshOn.Value) : (DateTimeOffset?)null,
                TenantId ?? "", string.IsNullOrEmpty(KeyId) ? null : KeyId,
                string.IsNullOrEmpty(TokenType) || TokenType.Equals(StorageJsonValues.TokenTypeBearer, StringComparison.OrdinalIgnoreCase)
                    ? StorageJsonValues.TokenTypeBearer : TokenType,
                ScopeCaseSensitive)
            {
                Environment = Environment ?? "",
                ClientId = ClientId ?? "",
                Secret = Secret ?? "",
                RawClientInfo = RawClientInfo ?? "",
                HomeAccountId = HomeAccountId ?? "",
                OboCacheKey = string.IsNullOrEmpty(OboCacheKey) ? null : OboCacheKey,
                CredentialType = CredentialType ?? "",
                AdditionalFieldsJson = AdditionalFieldsJson,
                AdditionalCacheKeyComponents = AdditionalCacheKeyComponents is null ? null :
                    CopyAdditionalCacheKeyComponents(AdditionalCacheKeyComponents, ScopeCaseSensitive),
                PersistedCacheParameters = PersistedCacheParameters is null ? null :
                    new Dictionary<string, string>(PersistedCacheParameters)
            };
            copy.InitCacheKey();
            return copy;
        }

        private static DateTimeOffset NormalizeSnapshotTimestamp(DateTimeOffset value)
        {
            // V3 truncates towards zero, unlike ToUnixTimeSeconds for pre-epoch values.
            var epoch = new DateTimeOffset(1970, 1, 1, 0, 0, 0, TimeSpan.Zero);
            return DateTimeOffset.FromUnixTimeSeconds((long)(value - epoch).TotalSeconds);
        }

        internal static MsalAccessTokenCacheItem FromJsonString(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            return FromJObject(JsonHelper.ParseIntoJsonObject(json));
        }

        internal static MsalAccessTokenCacheItem FromJObject(JObject j)
        {
            long cachedAtUnixTimestamp = JsonHelper.ExtractParsedIntOrZero(j, StorageJsonKeys.CachedAt);
            long expiresOnUnixTimestamp = JsonHelper.ExtractParsedIntOrZero(j, StorageJsonKeys.ExpiresOn);
            long refreshOnUnixTimestamp = JsonHelper.ExtractParsedIntOrZero(j, StorageJsonKeys.RefreshOn);

            // This handles a bug with the name in previous MSAL.  It used "ext_expires_on" instead of
            // "extended_expires_on" per spec, so this works around that.
            long ext_expires_on = JsonHelper.ExtractParsedIntOrZero(j, StorageJsonKeys.ExtendedExpiresOn_MsalCompat);
            long extendedExpiresOnUnixTimestamp = JsonHelper.ExtractParsedIntOrZero(j, StorageJsonKeys.ExtendedExpiresOn);
            if (extendedExpiresOnUnixTimestamp == 0 && ext_expires_on > 0)
            {
                extendedExpiresOnUnixTimestamp = ext_expires_on;
            }
            string tenantId = JsonHelper.ExtractExistingOrEmptyString(j, StorageJsonKeys.Realm);
            string oboCacheKey = JsonHelper.ExtractExistingOrDefault<string>(j, StorageJsonKeys.UserAssertionHash);
            string keyId = JsonHelper.ExtractExistingOrDefault<string>(j, StorageJsonKeys.KeyId);
            string tokenType = JsonHelper.ExtractExistingOrDefault<string>(j, StorageJsonKeys.TokenType) ?? StorageJsonValues.TokenTypeBearer;
            string scopes = JsonHelper.ExtractExistingOrEmptyString(j, StorageJsonKeys.Target);
            bool scopeCaseSensitive = JsonHelper.ExtractExistingOrDefault<bool>(j, StorageJsonKeys.ScopeCaseSensitive);
            var additionalCacheKeyComponents = JsonHelper.ExtractInnerJsonAsDictionary(j, StorageJsonKeys.CacheExtensions);
            var persistedCacheParameters = JsonHelper.ExtractInnerJsonAsDictionary(j, StorageJsonKeys.PersistedCacheParameters);

            var item = new MsalAccessTokenCacheItem(
                scopes: scopes,
                expiresOn: DateTimeHelpers.UnixTimestampToDateTime(expiresOnUnixTimestamp),
                extendedExpiresOn: DateTimeHelpers.UnixTimestampToDateTime(extendedExpiresOnUnixTimestamp),
                refreshOn: DateTimeHelpers.UnixTimestampToDateTimeOrNull(refreshOnUnixTimestamp),
                cachedAt: DateTimeHelpers.UnixTimestampToDateTime(cachedAtUnixTimestamp),
                tenantId: tenantId,
                keyId: keyId,
                tokenType: tokenType,
                scopeCaseSensitive: scopeCaseSensitive);

            if (additionalCacheKeyComponents != null)
            {
                item.AdditionalCacheKeyComponents = CopyAdditionalCacheKeyComponents(additionalCacheKeyComponents, scopeCaseSensitive);
                item.CredentialType = StorageJsonValues.CredentialTypeAccessTokenExtended;
            }

            item.PersistedCacheParameters = persistedCacheParameters;
            item.OboCacheKey = oboCacheKey;
            item.PopulateFieldsFromJObject(j);

            item.InitCacheKey();

            return item;
        }

        internal override JObject ToJObject()
        {
            var json = base.ToJObject();

            var extExpiresUnixTimestamp = DateTimeHelpers.DateTimeToUnixTimestamp(ExtendedExpiresOn);
            SetItemIfValueNotNull(json, StorageJsonKeys.Realm, TenantId);
            SetItemIfValueNotNull(json, StorageJsonKeys.Target, ScopeString);
            if (ScopeCaseSensitive)
            {
                json[StorageJsonKeys.ScopeCaseSensitive] = true;
            }
            SetItemIfValueNotNull(json, StorageJsonKeys.UserAssertionHash, OboCacheKey);
            SetItemIfValueNotNull(json, StorageJsonKeys.CachedAt, DateTimeHelpers.DateTimeToUnixTimestamp(CachedAt));
            SetItemIfValueNotNull(json, StorageJsonKeys.ExpiresOn, DateTimeHelpers.DateTimeToUnixTimestamp(ExpiresOn));
            SetItemIfValueNotNull(json, StorageJsonKeys.ExtendedExpiresOn, extExpiresUnixTimestamp);
            SetItemIfValueNotNull(json, StorageJsonKeys.KeyId, KeyId);
            SetItemIfValueNotNullOrDefault(json, StorageJsonKeys.TokenType, TokenType, StorageJsonValues.TokenTypeBearer);
            SetItemIfValueNotNull(
                json,
                StorageJsonKeys.RefreshOn,
                RefreshOn.HasValue ? DateTimeHelpers.DateTimeToUnixTimestamp(RefreshOn.Value) : null);

            // previous versions of MSAL used "ext_expires_on" instead of the correct "extended_expires_on".
            // this is here for back compatibility
            SetItemIfValueNotNull(json, StorageJsonKeys.ExtendedExpiresOn_MsalCompat, extExpiresUnixTimestamp);

            StoreDictionaryInJson(json, StorageJsonKeys.CacheExtensions, AdditionalCacheKeyComponents);
            StoreDictionaryInJson(json, StorageJsonKeys.PersistedCacheParameters, PersistedCacheParameters);
            return json;
        }

        private void StoreDictionaryInJson(JObject json, string key, IDictionary<string, string> values)
        {
            if (values != null)
            {
                var obj = new JsonObject();

                foreach (KeyValuePair<string, string> value in values)
                {
                    obj[value.Key] = value.Value;
                }

                json[key] = obj;
            }
        }

        internal string ToJsonString()
        {
            return ToJObject().ToString();
        }

        internal MsalIdTokenCacheItem GetIdTokenItem()
        {
            return new MsalIdTokenCacheItem(Environment, ClientId, Secret, RawClientInfo, HomeAccountId, TenantId);
        }

        internal bool IsExpiredWithBuffer()
        {
            return ExpiresOn < DateTime.UtcNow + Constants.AccessTokenExpirationBuffer;
        }
    }
}
