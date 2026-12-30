// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensions.Msal;
using Microsoft.Identity.Client.Utils;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Microsoft.Identity.Test.Unit.CacheExtension
{
#if NET8_0_OR_GREATER
    [TestClass]
    public class UnixPlaintextCacheTests
    {
        [TestMethod]
        public void WriteData_NonWritableDirectoryThrowsAndPreservesExistingCache()
        {
            // Arrange
            if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            {
                Assert.Inconclusive("Requires Unix directory permissions.");
            }

            var directory = Directory.CreateTempSubdirectory();
            var originalMode = File.GetUnixFileMode(directory.FullName);
            try
            {
                var properties = new StorageCreationPropertiesBuilder("cache", directory.FullName)
                    .WithUnprotectedFile()
                    .Build();
                var storage = Storage.Create(properties);
                byte[] initial = Encoding.UTF8.GetBytes("initial");
                storage.WriteData(initial);
                File.SetUnixFileMode(directory.FullName, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                try
                {
                    File.Create(Path.Combine(directory.FullName, "probe")).Dispose();
                    Assert.Inconclusive("The current user can bypass directory permissions.");
                }
                catch (UnauthorizedAccessException)
                {
                    // The directory prevents replacement but the existing cache is still writable.
                }

                // Act
                Assert.ThrowsExactly<IOException>(() => storage.WriteData(Encoding.UTF8.GetBytes("replacement")));

                // Assert
                CollectionAssert.AreEqual(initial, File.ReadAllBytes(properties.CacheFilePath));
                Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(properties.CacheFilePath));
            }
            finally
            {
                File.SetUnixFileMode(directory.FullName, originalMode);
                directory.Delete(recursive: true);
            }
        }

        [TestMethod]
        public async Task SaveUnencryptedTokenCache_NotifiesLegacyLinuxWatcherAsync()
        {
            // Arrange
            if (!OperatingSystem.IsLinux())
            {
                Assert.Inconclusive("Requires Linux file notifications.");
            }

            var directory = Directory.CreateTempSubdirectory();
            try
            {
                var properties = new StorageCreationPropertiesBuilder("cache", directory.FullName)
                    .WithLinuxUnprotectedFile()
                    .Build();
                var helper = await MsalCacheHelper.CreateAsync(properties).ConfigureAwait(false);
                helper.SaveUnencryptedTokenCache(Encoding.UTF8.GetBytes("initial"));
                byte[] replacement = Encoding.UTF8.GetBytes("replacement");
                var observed = new TaskCompletionSource<WatcherChangeTypes>(TaskCreationOptions.RunContinuationsAsynchronously);
                using var watcher = new FileSystemWatcher(directory.FullName, properties.CacheFileName);
                watcher.Changed += (_, args) => observed.TrySetResult(args.ChangeType);
                watcher.Deleted += (_, args) => observed.TrySetResult(args.ChangeType);
                watcher.EnableRaisingEvents = true;

                // Act
                helper.SaveUnencryptedTokenCache(replacement);

                // Assert
                var change = await observed.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                Assert.AreEqual(WatcherChangeTypes.Changed, change);
                CollectionAssert.AreEqual(replacement, helper.LoadUnencryptedTokenCache());
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public async Task SaveUnencryptedTokenCache_RestrictsNewAndExistingFilesAsync(bool linuxOnly)
        {
            // Arrange
            if (!OperatingSystem.IsLinux() && (linuxOnly || !OperatingSystem.IsMacOS()))
            {
                Assert.Inconclusive("Requires a supported Unix plaintext cache.");
            }

            const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var directory = Directory.CreateTempSubdirectory();
            try
            {
                var builder = new StorageCreationPropertiesBuilder("cache", directory.FullName);
                var properties = (linuxOnly ? builder.WithLinuxUnprotectedFile() : builder.WithUnprotectedFile()).Build();
                var helper = await MsalCacheHelper.CreateAsync(properties).ConfigureAwait(false);
                helper.VerifyPersistence();
                Assert.IsFalse(File.Exists(properties.CacheFilePath));

                // Act
                byte[] initial = Encoding.UTF8.GetBytes("initial synthetic data");
                helper.SaveUnencryptedTokenCache(initial);

                // Assert
                Assert.AreEqual(ownerOnly, File.GetUnixFileMode(properties.CacheFilePath));
                CollectionAssert.AreEqual(initial, helper.LoadUnencryptedTokenCache());

                // Act
                File.SetUnixFileMode(properties.CacheFilePath, ownerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                byte[] replacement = Encoding.UTF8.GetBytes("replacement");
                helper.SaveUnencryptedTokenCache(replacement);

                // Assert
                Assert.AreEqual(ownerOnly, File.GetUnixFileMode(properties.CacheFilePath));
                CollectionAssert.AreEqual(replacement, helper.LoadUnencryptedTokenCache());
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }
    }
#endif

    [TestClass]
    public class ImportExportTest 
    {
        public static readonly string CacheFilePath = Path.Combine(
            Path.GetTempPath(),
            Path.GetTempFileName());
        private readonly TraceSource _logger = new TraceSource("TestSource");
        public const string ClientId = "1d18b3b0-251b-4714-a02a-9956cec86c2d";

        private MsalCacheHelper _cacheHelper;

        [TestInitialize]
        public void TestInitialize()
        {
            var storageBuilder = new StorageCreationPropertiesBuilder(
                Path.GetFileName(CacheFilePath),
                Path.GetDirectoryName(CacheFilePath));
            storageBuilder = storageBuilder.WithMacKeyChain(
                serviceName: "Microsoft.Developer.IdentityService.Test",
                accountName: "MSALCacheTest");

            // unit tests run on Linux boxes without LibSecret 
            storageBuilder.WithLinuxUnprotectedFile();

            // 1. Use MSAL to create an instance of the Public Client Application
            var app = PublicClientApplicationBuilder.Create(ClientId)
                .Build();

            // 3. Create the high level MsalCacheHelper based on properties and a logger
            _cacheHelper = MsalCacheHelper.CreateAsync(
                    storageBuilder.Build(),
                    new TraceSource("MSAL.CacheExtension.Test"))
                .GetAwaiter().GetResult();
            
            // 4. Let the cache helper handle MSAL's cache
            _cacheHelper.RegisterCache(app.UserTokenCache);
        }

        [TestMethod]
        public void ImportExport()
        {
            var storageBuilder = new StorageCreationPropertiesBuilder(
                Path.GetFileName(CacheFilePath),
                Path.GetDirectoryName(CacheFilePath));

            storageBuilder = storageBuilder.WithMacKeyChain(
                serviceName: "Microsoft.Developer.IdentityService.Test",
                accountName: "MSALCacheTest");

            // unit tests run on Linux boxes without LibSecret 
            storageBuilder.WithLinuxUnprotectedFile();

            // 1. Use MSAL to create an instance of the Public Client Application
            var app = PublicClientApplicationBuilder.Create(ClientId)
                .Build();

            // 3. Create the high level MsalCacheHelper based on properties and a logger
            _cacheHelper = MsalCacheHelper.CreateAsync(
                    storageBuilder.Build(),
                    new TraceSource("MSAL.CacheExtension.Test"))
                .GetAwaiter().GetResult();

            // 4. Let the cache helper handle MSAL's cache
            _cacheHelper.RegisterCache(app.UserTokenCache);

            // Act
            string dataString = "Hello World";
            byte[] dataBytes = Encoding.UTF8.GetBytes(dataString);
            var result = _cacheHelper.LoadUnencryptedTokenCache();
            Assert.IsEmpty(result);

            _cacheHelper.SaveUnencryptedTokenCache(dataBytes);
            byte[] actualData = _cacheHelper.LoadUnencryptedTokenCache();

            Assert.AreEqual(dataString, Encoding.UTF8.GetString(actualData));
        }
    }
}
