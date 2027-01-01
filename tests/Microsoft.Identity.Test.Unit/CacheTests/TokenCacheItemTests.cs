// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Identity.Client.Cache;
using Microsoft.Identity.Client.Cache.Items;
using Microsoft.Identity.Client.Cache.Keys;
using Microsoft.Identity.Client.Utils;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit.CacheTests
{
    [TestClass]
    public class TokenCacheItemTests
    {
        [TestMethod]
        [DataRow(false, "files.read")]
        [DataRow(false, "Files.Read")]
        [DataRow(true, "files.read")]
        [DataRow(true, "Files.Read")]
        public void CaseSensitiveKeysPreserveStandardCredentialDescriptors(bool additionalComponents, string scopes)
        {
            // Arrange
            var components = additionalComponents
                ? new SortedList<string, string>(StringComparer.Ordinal) { ["partition"] = "value" }
                : null;
            var now = DateTimeOffset.UtcNow;
            MsalAccessTokenCacheItem CreateItem(string target, bool caseSensitive) => new MsalAccessTokenCacheItem(
                "login.example.test", "client-id", target, "tenant-id", "synthetic-token", now,
                now.AddHours(1), now.AddHours(1), null, "uid.utid", cacheKeyComponents: components,
                scopeCaseSensitive: caseSensitive);
            var item = CreateItem(scopes, true);
            string descriptor = additionalComponents
                ? StorageJsonValues.CredentialTypeAccessTokenExtended
                : StorageJsonValues.CredentialTypeAccessToken;
            string[] extraKeys = additionalComponents
                ? new[] { CoreHelpers.ComputeAccessTokenExtCacheKey(components) }
                : null;
            string expectedKey = MsalCacheKeys.GetCaseSensitiveCredentialKey(
                item.HomeAccountId, item.Environment, descriptor, item.ClientId, item.TenantId, scopes, extraKeys);
            string expectedService = MsalCacheKeys.GetCaseSensitiveiOSServiceKey(
                descriptor, item.ClientId, item.TenantId, scopes, extraKeys);

            // Act
            var variants = new[]
            {
                item,
                MsalAccessTokenCacheItem.FromJsonString(item.ToJsonString()),
                item.CloneForSnapshot(),
                item.WithExpiresOn(now.AddMinutes(-1))
            };

            // Assert
            foreach (var variant in variants)
            {
                Assert.IsTrue(variant.ScopeCaseSensitive);
                Assert.AreEqual(expectedKey, variant.CacheKey);
                Assert.AreEqual(expectedKey, variant.ToLogString(piiEnabled: true));
                Assert.AreEqual(expectedService, variant.iOSCacheKey.iOSService);
                Assert.AreEqual(item.iOSCacheKey.iOSGeneric, variant.iOSCacheKey.iOSGeneric);
                Assert.AreEqual(scopes, variant.ScopeString);
            }
            Assert.IsTrue(variants[3].ExpiresOn < now);
            var lower = CreateItem(scopes.ToLowerInvariant(), true);
            var ordinary = CreateItem(scopes.ToLowerInvariant(), false);
            Assert.AreEqual(ordinary.CacheKey, lower.CacheKey);
            Assert.AreEqual(ordinary.iOSCacheKey.iOSService, lower.iOSCacheKey.iOSService);
            if (!string.Equals(scopes, scopes.ToLowerInvariant(), StringComparison.Ordinal))
            {
                Assert.AreNotEqual(lower.CacheKey, item.CacheKey);
                Assert.AreNotEqual(lower.iOSCacheKey.iOSService, item.iOSCacheKey.iOSService);
                Assert.DoesNotContain(scopes.ToLowerInvariant(), item.ScopeSet);
            }
        }

        [TestMethod]
        public void TestMsalRefreshTokenCacheItemFromJsonStringEmpty()
        {
            var item = MsalRefreshTokenCacheItem.FromJsonString(null);
            Assert.IsNull(item);
        }

        [TestMethod]
        public void TestMsalAccessTokenCacheItemFromJsonStringEmpty()
        {
            var item = MsalAccessTokenCacheItem.FromJsonString(null);
            Assert.IsNull(item);
        }

        [TestMethod]
        public void TestMsalAccountCacheItemFromJsonStringEmpty()
        {
            var item = MsalAccountCacheItem.FromJsonString(null);
            Assert.IsNull(item);
        }

        [TestMethod]
        public void TestMsalIdTokenCacheItemFromJsonStringEmpty()
        {
            var item = MsalIdTokenCacheItem.FromJsonString(null);
            Assert.IsNull(item);
        }

        [TestMethod]
        public void TestMsalAppMetadataCacheItemFromJsonStringEmpty()
        {
            var item = MsalAppMetadataCacheItem.FromJsonString(null);
            Assert.IsNull(item);
        }
    }
}
