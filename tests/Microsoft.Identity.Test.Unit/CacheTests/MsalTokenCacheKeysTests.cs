// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Linq;
using Microsoft.Identity.Client.Cache.Items;
using Microsoft.Identity.Client.Cache.Keys;
using Microsoft.Identity.Client.OAuth2;
using Microsoft.Identity.Test.Common;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit.CacheTests
{
    [TestClass]
    public class MsalTokenCacheKeysTests : TestBase
    {
        [TestMethod]
        public void CaseDistinctClientKeys_SurviveSerialization()
        {
            // Arrange
            var response = new MsalTokenResponse { Scope = "user.read", AccessToken = "access-token", TokenType = "Bearer" };
            var cache = new CacheSerializationContract(null);
            foreach (string clientId in new[] { "HighClient", "highclient" })
            {
                var access = new MsalAccessTokenCacheItem("issuer", clientId, response, "tenant", "user", isClientIdCaseSensitive: true);
                var refresh = new MsalRefreshTokenCacheItem("issuer", clientId, "refresh-token", null, null, "user", isClientIdCaseSensitive: true);
                var id = new MsalIdTokenCacheItem("issuer", clientId, "id-token", null, "user", "tenant", isClientIdCaseSensitive: true);
                var metadata = new MsalAppMetadataCacheItem(clientId, "issuer", null, isClientIdCaseSensitive: true);
                cache.AccessTokens.Add(access.CacheKey, access);
                cache.RefreshTokens.Add(refresh.CacheKey, refresh);
                cache.IdTokens.Add(id.CacheKey, id);
                cache.AppMetadata.Add(metadata.CacheKey, metadata);
            }

            // Act
            var restored = CacheSerializationContract.FromJsonString(cache.ToJsonString());

            // Assert
            Assert.HasCount(2, restored.AccessTokens);
            Assert.HasCount(2, restored.RefreshTokens);
            Assert.HasCount(2, restored.IdTokens);
            Assert.HasCount(2, restored.AppMetadata);
            CollectionAssert.AreEquivalent(cache.AccessTokens.Keys.ToArray(), restored.AccessTokens.Keys.ToArray());
            CollectionAssert.AreEquivalent(cache.RefreshTokens.Keys.ToArray(), restored.RefreshTokens.Keys.ToArray());
            CollectionAssert.AreEquivalent(cache.IdTokens.Keys.ToArray(), restored.IdTokens.Keys.ToArray());
            CollectionAssert.AreEquivalent(cache.AppMetadata.Keys.ToArray(), restored.AppMetadata.Keys.ToArray());
        }

        [TestMethod]
        public void MsalAccessTokenCacheKey()
        {
            var tokenResponse = new MsalTokenResponse();
            tokenResponse.Scope = "user.read user.write";
            tokenResponse.TokenType = "bearer";

            var item = new MsalAccessTokenCacheItem("login.microsoftonline.com", "clientId", tokenResponse, "contoso.com", "uid.utid");
            var iOSKey = item.iOSCacheKey;
            Assert.AreEqual("uid.utid-login.microsoftonline.com-accesstoken-clientid-contoso.com-user.read user.write", item.CacheKey);

            Assert.AreEqual("uid.utid-login.microsoftonline.com", iOSKey.iOSAccount);
            Assert.AreEqual("accesstoken-clientid-contoso.com-user.read user.write", iOSKey.iOSService);
            Assert.AreEqual("accesstoken-clientid-contoso.com", iOSKey.iOSGeneric);
            Assert.AreEqual((int)MsalCacheKeys.iOSCredentialAttrType.AccessToken, iOSKey.iOSType);

            var genericOidcItem = new MsalAccessTokenCacheItem("login.microsoftonline.com", "clientId", tokenResponse,
                "contoso.com", "uid.utid", isClientIdCaseSensitive: true);
            IiOSKey genericOidcKey = genericOidcItem.iOSCacheKey;
            Assert.AreEqual("uid.utid-login.microsoftonline.com-accesstoken-clientId-contoso.com-user.read user.write",
                genericOidcItem.CacheKey);
            Assert.AreEqual("accesstoken-clientId-contoso.com-user.read user.write", genericOidcKey.iOSService);
            Assert.AreEqual("accesstoken-clientId-contoso.com", genericOidcKey.iOSGeneric);
        }

        [TestMethod]
        public void MsalPOPAccessTokenCacheKey()
        {
            var tokenResponse = new MsalTokenResponse();
            tokenResponse.Scope = "user.read user.write";
            tokenResponse.TokenType = "pop";

            var item = new MsalAccessTokenCacheItem("login.microsoftonline.com", "clientId", tokenResponse, "contoso.com", "uid.utid");
            var iOSKey = item.iOSCacheKey;

            Assert.AreEqual("uid.utid-login.microsoftonline.com-accesstoken_with_authscheme-clientid-contoso.com-user.read user.write-pop", item.CacheKey);

            Assert.AreEqual("uid.utid-login.microsoftonline.com", iOSKey.iOSAccount);
            Assert.AreEqual("accesstoken_with_authscheme-clientid-contoso.com-user.read user.write-pop", iOSKey.iOSService);
            Assert.AreEqual("accesstoken_with_authscheme-clientid-contoso.com", iOSKey.iOSGeneric);
            Assert.AreEqual((int)MsalCacheKeys.iOSCredentialAttrType.AccessToken, iOSKey.iOSType);

            var genericOidcItem = new MsalAccessTokenCacheItem("login.microsoftonline.com", "clientId", tokenResponse,
                "contoso.com", "uid.utid", isClientIdCaseSensitive: true);
            IiOSKey genericOidcKey = genericOidcItem.iOSCacheKey;
            Assert.AreEqual("uid.utid-login.microsoftonline.com-accesstoken_with_authscheme-clientId-contoso.com-user.read user.write-pop",
                genericOidcItem.CacheKey);
            Assert.AreEqual("accesstoken_with_authscheme-clientId-contoso.com-user.read user.write-pop",
                genericOidcKey.iOSService);
            Assert.AreEqual("accesstoken_with_authscheme-clientId-contoso.com", genericOidcKey.iOSGeneric);
        }

        [TestMethod]
        public void GenericOidcRefreshTokensWithFamilyId_AreClientScopedAcrossHydration()
        {
            // Arrange
            const string environment = "issuer.example.test";
            const string firstPayload = "synthetic-cache-fixture-one";
            const string secondPayload = "synthetic-cache-fixture-two";
            var first = new MsalRefreshTokenCacheItem(environment, "HighClient",
                new MsalTokenResponse { RefreshToken = firstPayload, FamilyId = "1" }, "uid.utid",
                isClientIdCaseSensitive: true);
            var second = new MsalRefreshTokenCacheItem(environment, "highclient",
                new MsalTokenResponse { RefreshToken = secondPayload, FamilyId = "1" }, "uid.utid",
                isClientIdCaseSensitive: true);

            var legacyFirst = new MsalRefreshTokenCacheItem(environment, "HighClient", firstPayload,
                null, "1", "uid.utid");
            var legacySecond = new MsalRefreshTokenCacheItem(environment, "highclient", secondPayload,
                null, "1", "uid.utid");
            var firstLegacyCache = new CacheSerializationContract(null);
            firstLegacyCache.RefreshTokens.Add(legacyFirst.CacheKey, legacyFirst);
            var secondLegacyCache = new CacheSerializationContract(null);
            secondLegacyCache.RefreshTokens.Add(legacySecond.CacheKey, legacySecond);
            var hydratedFirst = CacheSerializationContract.FromJsonString(
                firstLegacyCache.ToJsonString(), "HighClient", environment).RefreshTokens.Values.Single();
            var hydratedSecond = CacheSerializationContract.FromJsonString(
                secondLegacyCache.ToJsonString(), "highclient", environment).RefreshTokens.Values.Single();

            // Assert
            Assert.IsFalse(first.IsFRT);
            Assert.IsFalse(second.IsFRT);
            Assert.AreNotEqual(first.CacheKey, second.CacheKey);
            Assert.IsFalse(hydratedFirst.IsFRT);
            Assert.IsFalse(hydratedSecond.IsFRT);
            Assert.AreNotEqual(hydratedFirst.CacheKey, hydratedSecond.CacheKey);
        }

        [TestMethod]
        public void MsalRefreshTokenCacheKey()
        {
            var item = new MsalRefreshTokenCacheItem("login.microsoftonline.com", "clientid", "secret", "rawClientInfo", "", "uid.utid");
            IiOSKey iOSKey = item.iOSCacheKey;

            Assert.AreEqual("uid.utid-login.microsoftonline.com-refreshtoken-clientid--", item.CacheKey);

            Assert.AreEqual("uid.utid-login.microsoftonline.com", iOSKey.iOSAccount);
            Assert.AreEqual("refreshtoken-clientid--", iOSKey.iOSService);
            Assert.AreEqual("refreshtoken-clientid-", iOSKey.iOSGeneric);
            Assert.AreEqual((int)MsalCacheKeys.iOSCredentialAttrType.RefreshToken, iOSKey.iOSType);
        }

        [TestMethod]
        public void MsalFamilyRefreshTokenCacheKey()
        {
            var item = new MsalRefreshTokenCacheItem("login.microsoftonline.com", "CLIENT_ID_NOT_USED", "secret", "rawClientInfo", "1", "uid.utid");
            IiOSKey iOSKey = item.iOSCacheKey;

            Assert.AreEqual("uid.utid-login.microsoftonline.com-refreshtoken-1--", item.CacheKey);

            Assert.AreEqual("uid.utid-login.microsoftonline.com", iOSKey.iOSAccount);
            Assert.AreEqual("refreshtoken-1--", iOSKey.iOSService);
            Assert.AreEqual("refreshtoken-1-", iOSKey.iOSGeneric);
            Assert.AreEqual((int)MsalCacheKeys.iOSCredentialAttrType.RefreshToken, iOSKey.iOSType);
        }

        [TestMethod]
        public void MsalIdTokenCacheKey()
        {
            var item = new MsalIdTokenCacheItem("login.microsoftonline.com", "clientid", "secret", "rawClientInfo", "uid.utid", "contoso.com");
            IiOSKey iOSKey = item.iOSCacheKey;

            Assert.AreEqual("uid.utid-login.microsoftonline.com-idtoken-clientid-contoso.com-", item.CacheKey);

            Assert.AreEqual("uid.utid-login.microsoftonline.com", iOSKey.iOSAccount);
            Assert.AreEqual("idtoken-clientid-contoso.com-", iOSKey.iOSService);
            Assert.AreEqual("idtoken-clientid-contoso.com", iOSKey.iOSGeneric);
            Assert.AreEqual((int)MsalCacheKeys.iOSCredentialAttrType.IdToken, iOSKey.iOSType);
        }

        [TestMethod]
        public void MsalAccountCacheKey()
        {
            var item = new MsalAccountCacheItem(
                "login.microsoftonline.com",
                "contoso.com",
                "uid.utid",
                null,
                "localId");

            var iOSKey = item.iOSCacheKey;

            Assert.AreEqual("uid.utid-login.microsoftonline.com-contoso.com", item.CacheKey);

            Assert.AreEqual("uid.utid-login.microsoftonline.com", iOSKey.iOSAccount);
            Assert.AreEqual("contoso.com", iOSKey.iOSService);
            Assert.AreEqual("localid", iOSKey.iOSGeneric);
            Assert.AreEqual(MsalCacheKeys.iOSAuthorityTypeToAttrType["MSSTS"], iOSKey.iOSType);
        }

        [TestMethod]
        public void MsalAppMetadataCacheKey()
        {
            var item = new MsalAppMetadataCacheItem("clientid", "login.microsoftonline.com", null);
            IiOSKey iOSKey = item.iOSCacheKey;

            Assert.AreEqual("appmetadata-login.microsoftonline.com-clientid", item.CacheKey);

            Assert.AreEqual("appmetadata-clientid", iOSKey.iOSService);
            Assert.AreEqual("login.microsoftonline.com", iOSKey.iOSAccount);
            Assert.AreEqual("1", iOSKey.iOSGeneric);
            Assert.AreEqual((int)MsalCacheKeys.iOSCredentialAttrType.AppMetadata, iOSKey.iOSType);
        }
    }
}
