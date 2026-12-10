// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Android.Content;
using Foundation;
using Microsoft.Identity.Client.Cache;
using Microsoft.Identity.Client.Cache.Items;
using Microsoft.Identity.Client.Cache.Keys;
using Microsoft.Identity.Client.Platforms.Android;
using Microsoft.Identity.Client.Platforms.iOS;
using Microsoft.Identity.Test.Common.Core.Mocks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using Security;
using MsalClientException = Microsoft.Identity.Client.MsalClientException;
using IosMsalError = Microsoft.Identity.Client.Platforms.iOS.MsalError;

namespace Microsoft.Identity.Test.Unit.CacheTests
{
    [TestClass]
    [DoNotParallelize]
    public class NativeCacheConcurrencyTests
    {
        private const string GateService = "MsalLegacyKeyMigrationGate";
        private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

        [TestCleanup]
        public void Cleanup() => SecKeyChain.Reset();

        [TestMethod]
        [DataRow(false, "accessToken", false)]
        [DataRow(false, "refreshToken", false)]
        [DataRow(false, "idToken", false)]
        [DataRow(false, "accessToken", true)]
        [DataRow(false, "refreshToken", true)]
        [DataRow(false, "idToken", true)]
        [DataRow(true, "accessToken", false)]
        [DataRow(true, "refreshToken", false)]
        [DataRow(true, "idToken", false)]
        [DataRow(true, "accessToken", true)]
        [DataRow(true, "refreshToken", true)]
        [DataRow(true, "idToken", true)]
        public async Task LegacyCleanup_PreservesConcurrentLowercaseSave(bool ios, string type, bool withClientInfo)
        {
            // Arrange
            var store = CreateStore(ios, type);
            var first = store.CreateAccessor();
            var second = store.CreateAccessor();
            var oldUpper = CreateItem(type, "HighClient", "old", withClientInfo);
            var newUpper = CreateItem(type, "HighClient", "upper", withClientInfo);
            var lower = CreateItem(type, "highclient", "lower", withClientInfo);
            store.SeedLegacy(oldUpper);

            // Act
            await RunInterleavedAsync(store, store.Key(oldUpper, legacy: true),
                () => Save(first, newUpper), () => Save(second, lower)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("upper", Secret(store.Read(newUpper)));
            Assert.AreEqual("lower", Secret(store.Read(lower)));
        }

        [TestMethod]
        [DataRow(false, "accessToken", false)]
        [DataRow(false, "refreshToken", false)]
        [DataRow(false, "idToken", false)]
        [DataRow(false, "accessToken", true)]
        [DataRow(false, "refreshToken", true)]
        [DataRow(false, "idToken", true)]
        [DataRow(true, "accessToken", false)]
        [DataRow(true, "refreshToken", false)]
        [DataRow(true, "idToken", false)]
        [DataRow(true, "accessToken", true)]
        [DataRow(true, "refreshToken", true)]
        [DataRow(true, "idToken", true)]
        public async Task LegacyDeletion_PreservesConcurrentLowercaseSave(bool ios, string type, bool withClientInfo)
        {
            // Arrange
            var store = CreateStore(ios, type);
            var first = store.CreateAccessor();
            var second = store.CreateAccessor();
            var upper = CreateItem(type, "HighClient", "old", withClientInfo);
            var lower = CreateItem(type, "highclient", "lower", withClientInfo);
            store.SeedLegacy(upper);

            // Act
            await RunInterleavedAsync(store, store.Key(upper, legacy: true),
                () => Delete(first, upper), () => Save(second, lower)).ConfigureAwait(false);

            // Assert
            Assert.IsNull(store.Read(upper));
            Assert.AreEqual("lower", Secret(store.Read(lower)));
        }

        [TestMethod]
        [DataRow(false, "accessToken")]
        [DataRow(false, "refreshToken")]
        [DataRow(false, "idToken")]
        [DataRow(true, "accessToken")]
        [DataRow(true, "refreshToken")]
        [DataRow(true, "idToken")]
        public void DeletingEnumeratedLegacyItem_PreservesCaseDistinctCredential(bool ios, string type)
        {
            // Arrange
            var store = CreateStore(ios, type);
            var reader = store.CreateAccessor();
            var writer = store.CreateAccessor();
            var upper = CreateItem(type, "HighClient", "upper", withClientInfo: true);
            var lower = CreateItem(type, "highclient", "lower", withClientInfo: true);
            store.SeedLegacy(upper);
            MsalCredentialCacheItemBase enumeratedLegacyItem = type switch
            {
                "accessToken" => reader.GetAllAccessTokens().Single(),
                "refreshToken" => reader.GetAllRefreshTokens().Single(),
                "idToken" => reader.GetAllIdTokens().Single(),
                _ => throw new ArgumentOutOfRangeException(nameof(type))
            };

            // Act
            Save(writer, lower);
            Delete(reader, enumeratedLegacyItem);

            // Assert
            Assert.IsNull(store.Read(upper));
            Assert.AreEqual("lower", Secret(store.Read(lower)));
        }

        [TestMethod]
        [DataRow(false, "accessToken")]
        [DataRow(false, "refreshToken")]
        [DataRow(true, "accessToken")]
        [DataRow(true, "refreshToken")]
        public void DeletingLegacyEntraCredential_DoesNotDeserializeMissingExactCaseEntry(bool ios, string type)
        {
            // Arrange
            var store = CreateStore(ios, type);
            var accessor = store.CreateAccessor();
            var credential = CreateItem(type, "ABCDEF12-1234-1234-1234-ABCDEF123456", "token", withClientInfo: true);
            store.SeedLegacy(credential);
            MsalCredentialCacheItemBase enumeratedCredential = type switch
            {
                "accessToken" => accessor.GetAllAccessTokens().Single(),
                "refreshToken" => accessor.GetAllRefreshTokens().Single(),
                _ => throw new ArgumentOutOfRangeException(nameof(type))
            };
            Assert.IsNull(store.Read(credential));

            // Act
            Delete(accessor, enumeratedCredential);

            // Assert
            Assert.IsNull(store.Read(enumeratedCredential));
        }

        [TestMethod]
        public void IosExclusiveScope_BlocksOtherAccessorsAndReleasesKeychainGate()
        {
            // Arrange
            var store = CreateStore(true, "accessToken");
            var first = store.CreateAccessor();
            var second = store.CreateAccessor();
            var account = new MsalAccountCacheItem(
                "login.microsoftonline.com", null, null, "uid.utid", "user@contoso.com", null, null, null, null, null, null);
            bool secondSaved = false;
            Task other = null;

            // Act
            ((INativeCacheExclusiveScope)first).RunExclusive(() =>
            {
                other = Task.Run(() =>
                {
                    second.SaveAccount(account);
                    secondSaved = true;
                });
                Assert.IsFalse(other.Wait(TimeSpan.FromMilliseconds(200)));
                Assert.IsFalse(secondSaved);
            });

            // Assert
            Assert.IsTrue(other.Wait(s_timeout));
            Assert.IsTrue(secondSaved);
            Assert.HasCount(1, second.GetAllAccounts());
            var gate = new SecRecord(SecKind.GenericPassword) { Service = GateService };
            SecKeyChain.QueryAsRecord(gate, out SecStatusCode status);
            Assert.AreEqual(SecStatusCode.ItemNotFound, status);
        }

        [TestMethod]
        public void IosLegacyMigration_ReclaimsExpiredKeychainGate()
        {
            // Arrange
            var store = CreateStore(true, "accessToken");
            var accessor = store.CreateAccessor();
            var item = CreateItem("accessToken", "highclient", "new", withClientInfo: true);
            SecKeyChain.Add(new SecRecord(SecKind.GenericPassword)
            {
                Account = GateService,
                Service = GateService,
                Generic = GateService,
                CreatorType = 0x4D47,
                ValueData = NSData.FromString("1", NSStringEncoding.UTF8)
            });

            // Act
            Save(accessor, item);

            // Assert
            Assert.AreEqual("new", Secret(store.Read(item)));
        }

        [TestMethod]
        public void IosPreservationFailure_ThrowsMsalClientExceptionWithStatus()
        {
            // Arrange
            var store = CreateStore(true, "accessToken");
            var accessor = store.CreateAccessor();
            var upper = CreateItem("accessToken", "HighClient", "old", withClientInfo: true);
            var lower = CreateItem("accessToken", "highclient", "new", withClientInfo: true);
            store.SeedLegacy(upper);
            SecKeyChain.AddStatusOverride = record => record.Service == GateService ? SecStatusCode.Success : SecStatusCode.Failure;

            // Act
            var exception = Assert.ThrowsExactly<MsalClientException>(() => Save(accessor, lower));

            // Assert
            Assert.AreEqual(IosMsalError.CannotAccessPublisherKeyChain, exception.ErrorCode);
            StringAssert.Contains(exception.Message, $"OSStatus: {(int)SecStatusCode.Failure}");
            Assert.AreEqual("old", Secret(store.Read(lower)));
        }

        [TestMethod]
        public void IosFailedLegacyReplacementWrite_RemovesPreservedDuplicate()
        {
            // Arrange
            var store = CreateStore(true, "accessToken");
            var accessor = store.CreateAccessor();
            var upper = CreateItem("accessToken", "HighClient", "old", withClientInfo: true);
            var lower = CreateItem("accessToken", "highclient", "new", withClientInfo: true);
            store.SeedLegacy(upper);
            SecKeyChain.UpdateStatusOverride = _ => SecStatusCode.Failure;

            // Act
            Save(accessor, lower);
            var cached = accessor.GetAllAccessTokens();

            // Assert
            Assert.HasCount(1, cached);
            Assert.AreEqual("HighClient", cached.Single().ClientId);
            Assert.AreEqual("old", cached.Single().Secret);
            Assert.IsNull(store.Read(upper));
            Assert.AreEqual("old", Secret(store.Read(lower)));
        }

        [TestMethod]
        public void IosRollbackFailure_ThrowsMsalClientExceptionWithNumericStatus()
        {
            // Arrange
            var store = CreateStore(true, "accessToken");
            var accessor = store.CreateAccessor();
            var upper = CreateItem("accessToken", "HighClient", "old", withClientInfo: true);
            var lower = CreateItem("accessToken", "highclient", "new", withClientInfo: true);
            store.SeedLegacy(upper);
            SecKeyChain.UpdateStatusOverride = _ => SecStatusCode.Failure;
            SecKeyChain.RemoveStatusOverride = _ => SecStatusCode.Failure;

            // Act
            var exception = Assert.ThrowsExactly<MsalClientException>(() => Save(accessor, lower));

            // Assert
            Assert.AreEqual(IosMsalError.CannotAccessPublisherKeyChain, exception.ErrorCode);
            StringAssert.Contains(exception.Message, $"OSStatus: {(int)SecStatusCode.Failure}");
        }

        [TestMethod]
        [DataRow("accessToken")]
        [DataRow("refreshToken")]
        [DataRow("idToken")]
        public void IosLegacyRemovalFailure_RollsBackMigratedCredential(string type)
        {
            // Arrange
            var store = CreateStore(true, type);
            var accessor = store.CreateAccessor();
            var oldUpper = CreateItem(type, "HighClient", "old", withClientInfo: true);
            var newUpper = CreateItem(type, "HighClient", "new", withClientInfo: true);
            store.SeedLegacy(oldUpper);
            string legacyKey = store.Key(oldUpper, legacy: true);
            SecKeyChain.RemoveStatusOverride = record =>
                string.Equals(record.Service, legacyKey, StringComparison.Ordinal) ? SecStatusCode.Failure : SecStatusCode.Success;

            // Act
            var exception = Assert.ThrowsExactly<MsalClientException>(() => Save(accessor, newUpper));

            // Assert
            Assert.AreEqual(IosMsalError.CannotAccessPublisherKeyChain, exception.ErrorCode);
            StringAssert.Contains(exception.Message, $"OSStatus: {(int)SecStatusCode.Failure}");
            Assert.IsNull(store.Read(newUpper));
            SecKeyChain.RemoveStatusOverride = null;
            var legacy = SecKeyChain.QueryAsRecord(new SecRecord(SecKind.GenericPassword)
            {
                Service = legacyKey,
                AccessGroup = "TEST.com.microsoft.adalcache"
            }, out _);
            Assert.AreEqual("old", Secret(legacy?.ValueData.ToString(NSStringEncoding.UTF8)));
        }

        [TestMethod]
        [DataRow("HighClient", false)]
        [DataRow("highclient", true)]
        public void AndroidCaseSensitiveRefreshTokenSave_RemovesMatchingLegacyFamilyEntry(
            string legacyClientId, bool legacyPreserved)
        {
            // Arrange
            var store = CreateStore(false, "refreshToken");
            var accessor = store.CreateAccessor();
            var family = new MsalRefreshTokenCacheItem(
                "localhost", legacyClientId, "old", MockHelpers.CreateClientInfo(), "1", "Member");
            store.SeedLegacy(family);

            // Act
            Save(accessor, CreateItem("refreshToken", "HighClient", "new", withClientInfo: true));

            // Assert
            var refreshTokens = accessor.GetAllRefreshTokens();
            Assert.HasCount(legacyPreserved ? 2 : 1, refreshTokens);
            Assert.AreEqual("new", refreshTokens.Single(token => token.ClientId == "HighClient").Secret);
            Assert.AreEqual(legacyPreserved, refreshTokens.Any(token => token.Secret == "old"));
        }

        [TestMethod]
        [DataRow("accessToken", false)]
        [DataRow("refreshToken", false)]
        [DataRow("idToken", false)]
        [DataRow("accessToken", true)]
        [DataRow("refreshToken", true)]
        [DataRow("idToken", true)]
        public async Task AndroidPreservation_DoesNotOverwriteConcurrentExactCaseSave(string type, bool withClientInfo)
        {
            // Arrange
            var store = CreateStore(false, type);
            var first = store.CreateAccessor();
            var second = store.CreateAccessor();
            var oldUpper = CreateItem(type, "HighClient", "old", withClientInfo);
            var newUpper = CreateItem(type, "HighClient", "upper", withClientInfo);
            var lower = CreateItem(type, "highclient", "lower", withClientInfo);
            store.SeedLegacy(oldUpper);

            // Act
            await RunInterleavedAsync(store, store.Key(oldUpper),
                () => Save(first, lower), () => Save(second, newUpper)).ConfigureAwait(false);

            // Assert
            Assert.AreEqual("upper", Secret(store.Read(newUpper)));
            Assert.AreEqual("lower", Secret(store.Read(lower)));
        }

        [TestMethod]
        [DataRow(false, false)]
        [DataRow(false, true)]
        [DataRow(true, false)]
        [DataRow(true, true)]
        public async Task Clear_DoesNotRaceWithInFlightPreservation(bool ios, bool withClientInfo)
        {
            // Arrange
            var store = CreateStore(ios, "refreshToken");
            var first = store.CreateAccessor();
            var second = store.CreateAccessor();
            var upper = CreateItem("refreshToken", "HighClient", "old", withClientInfo);
            var lower = CreateItem("refreshToken", "highclient", "lower", withClientInfo);
            store.SeedLegacy(upper);

            // Act
            await RunInterleavedAsync(store, store.Key(upper, legacy: true),
                () => Save(first, lower), () => second.Clear()).ConfigureAwait(false);

            // Assert
            Assert.IsNull(store.Read(upper));
            Assert.IsNull(store.Read(lower));
        }

        [TestMethod]
        public async Task IosAccessTokenSnapshot_WaitsForInFlightLegacyPreservation()
        {
            // Arrange
            var store = CreateStore(true, "accessToken");
            var writer = store.CreateAccessor();
            var reader = store.CreateAccessor();
            var upper = CreateItem("accessToken", "HighClient", "old", true);
            var lower = CreateItem("accessToken", "highclient", "lower", true);
            store.SeedLegacy(upper);
            List<MsalAccessTokenCacheItem> snapshot = null;
            SecKeyChain.AfterAdd = record => store.AfterRead?.Invoke(record.Service);

            // Act
            try
            {
                await RunInterleavedAsync(store, store.Key(upper),
                    () => Save(writer, lower), () => snapshot = reader.GetAllAccessTokens()).ConfigureAwait(false);
            }
            finally
            {
                SecKeyChain.AfterAdd = null;
            }

            // Assert
            Assert.HasCount(2, snapshot);
            Assert.AreEqual("old", snapshot.Single(item => item.ClientId == "HighClient").Secret);
            Assert.AreEqual("lower", snapshot.Single(item => item.ClientId == "highclient").Secret);
        }

        [TestMethod]
        [DataRow(false, DisplayName = "Android")]
        [DataRow(true, DisplayName = "iOS")]
        public async Task IdTokenLookup_ReturnsCachedTokenDuringLegacyMigration(bool ios)
        {
            // Arrange
            var store = CreateStore(ios, "idToken");
            var reader = store.CreateAccessor();
            var writer = store.CreateAccessor();
            var accessToken = (MsalAccessTokenCacheItem)CreateItem("accessToken", "HighClient", "access", true);
            var idToken = accessToken.GetIdTokenItem();
            idToken.Secret = "old";
            store.SeedLegacy(idToken);
            MsalIdTokenCacheItem result = null;

            // Act
            await RunInterleavedAsync(store, store.Key(idToken),
                () => result = reader.GetIdToken(accessToken), () => writer.SaveIdToken(idToken)).ConfigureAwait(false);

            // Assert
            Assert.IsNotNull(result);
            Assert.AreEqual(idToken.Secret, result.Secret);
            Assert.AreEqual(idToken.ClientId, result.ClientId);
            Assert.AreEqual(idToken.Secret, Secret(store.Read(idToken)));
        }

        private static async Task RunInterleavedAsync(CacheStore store, string pauseKey, Action first, Action second)
        {
            using var paused = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            using var secondStarted = new ManualResetEventSlim();
            int armed = 1;
            store.AfterRead = key =>
            {
                if (key == pauseKey && Interlocked.Exchange(ref armed, 0) == 1)
                {
                    paused.Set();
                    if (!resume.Wait(s_timeout))
                    {
                        throw new TimeoutException("Timed out releasing the paused native-cache operation.");
                    }
                }
            };
            var firstWorker = StartWorker(first);
            (Thread Thread, Task Task)? secondWorker = null;
            try
            {
                Assert.IsTrue(paused.Wait(s_timeout), "The first accessor did not reach the contested read.");
                secondWorker = StartWorker(() =>
                {
                    secondStarted.Set();
                    second();
                });
                Assert.IsTrue(secondStarted.Wait(s_timeout), "The competing accessor did not start.");
                var worker = secondWorker.Value;
                // The competitor either completes (the old race) or blocks on the shared mutation gate.
                // No sleep or elapsed-time assertion decides which operation wins.
                Assert.IsTrue(SpinWait.SpinUntil(() => worker.Task.IsCompleted ||
                    (worker.Thread.ThreadState & ThreadState.WaitSleepJoin) != 0, s_timeout),
                    "The competing accessor neither completed nor blocked.");
            }
            finally
            {
                resume.Set();
                Assert.IsTrue(firstWorker.Thread.Join(s_timeout), "The first accessor did not finish.");
                if (secondWorker.HasValue)
                {
                    Assert.IsTrue(secondWorker.Value.Thread.Join(s_timeout), "The competing accessor did not finish.");
                }
                store.AfterRead = null;
            }
            await firstWorker.Task.ConfigureAwait(false);
            await secondWorker.Value.Task.ConfigureAwait(false);
        }

        private static (Thread Thread, Task Task) StartWorker(Action action)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    action();
                    completion.SetResult(true);
                }
                catch (Exception exception)
                {
                    completion.SetException(exception);
                }
            }) { IsBackground = true };
            thread.Start();
            return (thread, completion.Task);
        }

        private static MsalCredentialCacheItemBase CreateItem(string type, string clientId, string secret, bool withClientInfo)
        {
            string clientInfo = withClientInfo ? MockHelpers.CreateClientInfo() : null;
            var date = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
            return type switch
            {
                "accessToken" => new MsalAccessTokenCacheItem("localhost", clientId, "scope", "tenant", secret,
                    date, date.AddHours(1), date.AddHours(1), clientInfo, "Member", isClientIdCaseSensitive: true),
                "refreshToken" => new MsalRefreshTokenCacheItem("localhost", clientId, secret, clientInfo, null, "Member",
                    isClientIdCaseSensitive: true),
                "idToken" => new MsalIdTokenCacheItem("localhost", clientId, secret, clientInfo, "Member", "tenant",
                    isClientIdCaseSensitive: true),
                _ => throw new ArgumentOutOfRangeException(nameof(type))
            };
        }

        private static (string Android, IiOSKey Ios) Keys(MsalCredentialCacheItemBase item) => item switch
        {
            MsalAccessTokenCacheItem token => (token.CacheKey, token.iOSCacheKey),
            MsalRefreshTokenCacheItem token => (token.CacheKey, token.iOSCacheKey),
            MsalIdTokenCacheItem token => (token.CacheKey, token.iOSCacheKey),
            _ => throw new ArgumentOutOfRangeException(nameof(item))
        };

        private static void Save(ITokenCacheAccessor accessor, MsalCredentialCacheItemBase item)
        {
            switch (item)
            {
                case MsalAccessTokenCacheItem token: accessor.SaveAccessToken(token); break;
                case MsalRefreshTokenCacheItem token: accessor.SaveRefreshToken(token); break;
                case MsalIdTokenCacheItem token: accessor.SaveIdToken(token); break;
                default: throw new ArgumentOutOfRangeException(nameof(item));
            }
        }

        private static void Delete(ITokenCacheAccessor accessor, MsalCredentialCacheItemBase item)
        {
            switch (item)
            {
                case MsalAccessTokenCacheItem token: accessor.DeleteAccessToken(token); break;
                case MsalRefreshTokenCacheItem token: accessor.DeleteRefreshToken(token); break;
                case MsalIdTokenCacheItem token: accessor.DeleteIdToken(token); break;
                default: throw new ArgumentOutOfRangeException(nameof(item));
            }
        }

        private static string Secret(string payload) =>
            payload is null ? null : JsonNode.Parse(payload)["secret"].GetValue<string>();

        private static CacheStore CreateStore(bool ios, string type) =>
            ios ? (CacheStore)new IosStore() : new AndroidStore(type);

        private abstract class CacheStore
        {
            internal Action<string> AfterRead { get; set; }
            internal abstract ITokenCacheAccessor CreateAccessor();
            internal abstract string Key(MsalCredentialCacheItemBase item, bool legacy = false);
            internal abstract void SeedLegacy(MsalCredentialCacheItemBase item);
            internal abstract string Read(MsalCredentialCacheItemBase item);
        }

        private sealed class AndroidStore : CacheStore
        {
            private readonly Dictionary<string, Dictionary<string, object>> _stores = new Dictionary<string, Dictionary<string, object>>();
            private readonly object _lock = new object();
            private readonly string _type;

            internal AndroidStore(string type) => _type = type;

            internal override ITokenCacheAccessor CreateAccessor() => new AndroidTokenCacheAccessor(name =>
            {
                if (!_stores.TryGetValue(name, out var values))
                {
                    values = new Dictionary<string, object>(StringComparer.Ordinal);
                    _stores.Add(name, values);
                }
                var preferences = Substitute.For<ISharedPreferences>();
                preferences.All.Returns(_ => { lock (_lock) { return new Dictionary<string, object>(values); } });
                preferences.GetString(Arg.Any<string>(), Arg.Any<string>()).Returns(call =>
                {
                    string key = call.ArgAt<string>(0);
                    string payload;
                    lock (_lock)
                    {
                        payload = values.TryGetValue(key, out var value) ? (string)value : call.ArgAt<string>(1);
                    }
                    AfterRead?.Invoke(key);
                    return payload;
                });
                preferences.Edit().Returns(_ =>
                {
                    var changes = new Dictionary<string, object>();
                    bool clear = false;
                    var editor = Substitute.For<ISharedPreferencesEditor>();
                    editor.PutString(Arg.Any<string>(), Arg.Any<string>()).Returns(call =>
                    {
                        changes[call.ArgAt<string>(0)] = call.ArgAt<string>(1);
                        return editor;
                    });
                    editor.Remove(Arg.Any<string>()).Returns(call => { changes[call.Arg<string>()] = null; return editor; });
                    editor.Clear().Returns(_ => { clear = true; return editor; });
                    editor.When(call => call.Apply()).Do(_ =>
                    {
                        lock (_lock)
                        {
                            if (clear) { values.Clear(); }
                            foreach (var change in changes)
                            {
                                if (change.Value is null) { values.Remove(change.Key); }
                                else { values[change.Key] = change.Value; }
                            }
                        }
                    });
                    return editor;
                });
                return preferences;
            }, null);

            internal override string Key(MsalCredentialCacheItemBase item, bool legacy = false)
            {
                item.IsAndroidCacheItem = true;
                string key = Keys(item).Android;
                if (legacy) { key = key.ToLowerInvariant(); }
                return item.IsAndroidSubject ? item.HomeAccountId.Length + ":" + item.HomeAccountId + ":" + key : key;
            }

            private Dictionary<string, object> Store(MsalCredentialCacheItemBase item) =>
                _stores["com.microsoft.identity.client." + _type + (item.IsAndroidSubject ? ".subject.v1" : "")];

            internal override void SeedLegacy(MsalCredentialCacheItemBase item)
            {
                string key = Key(item, legacy: true);
                var json = item.ToJObject();
                json.Remove(StorageJsonKeys.ClientIdCaseSensitive);
                Store(item)[key] = json.ToString();
            }

            internal override string Read(MsalCredentialCacheItemBase item)
            {
                string key = Key(item);
                return Store(item).TryGetValue(key, out var value) ? (string)value : null;
            }
        }

        private sealed class IosStore : CacheStore
        {
            internal IosStore()
            {
                SecKeyChain.Reset();
                SecKeyChain.AfterQuery = record => AfterRead?.Invoke(record.Service);
            }

            internal override ITokenCacheAccessor CreateAccessor() => new iOSTokenCacheAccessor();
            internal override string Key(MsalCredentialCacheItemBase item, bool legacy = false) =>
                legacy ? Keys(item).Ios.iOSService.ToLowerInvariant() : Keys(item).Ios.iOSService;

            private static SecRecord Query(MsalCredentialCacheItemBase item) => new SecRecord(SecKind.GenericPassword)
            {
                Account = Keys(item).Ios.iOSAccount,
                Service = Keys(item).Ios.iOSService,
                CreatorType = Keys(item).Ios.iOSType,
                AccessGroup = "TEST.com.microsoft.adalcache"
            };

            internal override void SeedLegacy(MsalCredentialCacheItemBase item)
            {
                var record = Query(item);
                record.Service = Key(item, legacy: true);
                var json = item.ToJObject();
                json.Remove(StorageJsonKeys.ClientIdCaseSensitive);
                record.ValueData = NSData.FromString(json.ToString(), NSStringEncoding.UTF8);
                Assert.AreEqual(SecStatusCode.Success, SecKeyChain.Add(record));
            }

            internal override string Read(MsalCredentialCacheItemBase item) =>
                SecKeyChain.QueryAsRecord(Query(item), out _)?.ValueData.ToString(NSStringEncoding.UTF8);
        }
    }
}
