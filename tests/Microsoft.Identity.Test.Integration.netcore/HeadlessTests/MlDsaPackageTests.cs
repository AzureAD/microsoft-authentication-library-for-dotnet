// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Integration.HeadlessTests
{
    [TestClass]
    [TestCategory("MlDsaIntegration")]
    [DoNotParallelize]
    public class MlDsaPackageTests
    {
        private static readonly string[] s_algorithms = { "ML-DSA-44", "ML-DSA-65", "ML-DSA-87" };
        private static readonly string[] s_targets = OperatingSystem.IsWindows() ?
            new[] { "net10.0", "net8.0", "net462", "net472" } : new[] { "net10.0" };
        public static IEnumerable<object[]> ModernTargets =>
            s_targets.Where(t => !t.StartsWith("net4", StringComparison.Ordinal)).Select(t => new object[] { t });
        public static IEnumerable<object[]> PublishCases =>
            ModernTargets.SelectMany(t => new[]
            {
                new object[] { t[0], false, false },
                new object[] { t[0], true, false },
                new object[] { t[0], true, true }
            });
        public static IEnumerable<object[]> LazyCases => s_targets.SelectMany(t =>
            (t == "net462" ? s_algorithms : new[] { "ML-DSA-44" }).Select(a => new object[] { t, a }));
        public static IEnumerable<object[]> RejectionCases =>
            s_targets.Select(t => new object[] { "native-rejected-token", false, t })
                .Concat(new[] { new object[] { "rejected-token", true, "net10.0" } });
        private static string PackagedNativeAsset(string output)
        {
            string name = OperatingSystem.IsWindows() ? "symcrypt.dll" : "libsymcrypt.so";
            string flattened = Path.Combine(output, name);
            return File.Exists(flattened) ? flattened : Path.Combine(output, "runtimes",
                OperatingSystem.IsWindows() ? "win-x64" : "linux-x64", "native", name);
        }

        private static string s_password;
        private static string s_fixtures;
        public TestContext TestContext { get; set; }

        public static IEnumerable<object[]> SigningCases =>
            s_targets.SelectMany(target => s_algorithms.Select(algorithm => new object[] { target, algorithm }));
        public static IEnumerable<object[]> HostingCases =>
            new[] { "net472" }.SelectMany(target =>
                new[] { "private-bin", "shadow-copy", "forward-slashes", "dotted-absolute", "outside-bin" }
                .SelectMany(mode => s_algorithms.Select(algorithm => new object[] { target, mode, algorithm })));

        [ClassInitialize]
        public static void Initialize(TestContext context)
        {
            s_password = Guid.NewGuid().ToString("N");
            s_fixtures = Path.Combine(Environment.GetEnvironmentVariable("MSAL_MLDSA_FIXTURE_ROOT") ?? MlDsaProcess.Work,
                "fixtures-" + Guid.NewGuid().ToString("N"));
            int exit = MlDsaProcess.Run(OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh", new[] { "-NoProfile", "-NonInteractive", "-File",
                Path.Combine(MlDsaProcess.Repository, "build", "mldsa", "new-mldsa-validation-fixtures.ps1"),
                "-OutputDirectory", s_fixtures, "-OpenSsl", MlDsaProcess.OpenSsl, "-IncludeClassical" }, password: s_password);
            Assert.AreEqual(0, exit, "ML-DSA fixture generation is a required setup step.");
        }

        [ClassCleanup]
        public static void Cleanup()
        {
            if (s_fixtures is not null && Directory.Exists(s_fixtures))
            {
                foreach (string pfx in Directory.GetFiles(s_fixtures, "*.pfx"))
                { File.Delete(pfx); }
            }
            s_password = null;
        }

        [TestInitialize]
        public void AttachProvenance()
        {
            TestContext.AddResultFile(Path.Combine(MlDsaProcess.Work, "results", "package-evidence.json"));
            TestContext.AddResultFile(Path.Combine(MlDsaProcess.Work, "results", "platform.json"));
        }

        [TestMethod]
        [DynamicData(nameof(SigningCases))]
        public void PackagedCertificateSignsAndCrossVerifies(string target, string algorithm)
        {
            string prefix = CaseDirectory();
            int exit = MlDsaProcess.Consumer(MlDsaProcess.ConsumerDirectory, target,
                new[] { Fixture(algorithm), prefix, "36", "loader", target == "net462" ? "native" : "symcrypt" }, s_password);
            using (JsonDocument report = Attach(prefix + ".json"))
            {
                Assert.AreEqual(0, exit, "Packaged WithCertificate/SymCrypt execution failed; see safe report.");
                foreach (string field in new[] { "certificateLoad", "privateKeyAccess", "withCertificate" })
                { Assert.AreEqual("PASS", report.RootElement.GetProperty(field).GetString(), field); }
                Assert.AreEqual(target == "net462" ? "NOT RUN" : "PASS", report.RootElement.GetProperty("symCryptBinding").GetString());
                using (JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(
                    Path.Combine(MlDsaProcess.Work, "results", "package-evidence.json"))))
                {
                    StringAssert.Contains(report.RootElement.GetProperty("msalVersion").GetString(),
                        manifest.RootElement.GetProperty("version").GetString());
                }
            }
            VerifySignatures(prefix, target != "net462");
        }

        [TestMethod]
        [DynamicData(nameof(LazyCases))]
        public void FreshProcessLoadsSymCryptOnlyForSupportedFallback(string target, string algorithm)
        {
            string path = Path.Combine(CaseDirectory(), "lazy.json");
            int exit = MlDsaProcess.Consumer(MlDsaProcess.ConsumerDirectory, target, new[]
            { "binding-regression", "lazy-loading", Fixture(algorithm), path, Fixture("RSA"), Fixture("EC") }, s_password);
            using (JsonDocument report = Attach(path))
            {
                Assert.AreEqual(0, exit, "Fresh-process lazy loading or net462 rejection failed.");
                foreach (string field in new[] { "status", "assemblyLoad", "applicationConstruction", "ES256", algorithm })
                { Assert.AreEqual("PASS", report.RootElement.GetProperty(field).GetString(), field); }
                Assert.IsTrue(report.RootElement.TryGetProperty("PS256", out _) || report.RootElement.TryGetProperty("RS256", out _));
                if (target == "net462")
                {
                    Assert.AreEqual(".NETFramework,Version=v4.6.2", report.RootElement.GetProperty("msalTarget").GetString());
                    Assert.AreEqual("PASS", report.RootElement.GetProperty("net462Rejection").GetString());
                    Assert.AreEqual(0, report.RootElement.GetProperty("providerExportAttempts").GetInt32());
                    Assert.AreEqual(0, report.RootElement.GetProperty("tokenPostsAfterFailure").GetInt32());
                    Assert.AreEqual(JsonValueKind.Null, report.RootElement.GetProperty("loadedNativeAsset").ValueKind);
                }
                else
                {
                    Assert.AreEqual("PASS", report.RootElement.GetProperty("verifiedFallback").GetString());
                    Assert.AreEqual("PASS", report.RootElement.GetProperty("initializationReused").GetString());
                    string expected = PackagedNativeAsset(Path.Combine(MlDsaProcess.ConsumerDirectory, "bin", "Release", target));
                    Assert.AreEqual(Path.GetFullPath(expected), Path.GetFullPath(report.RootElement.GetProperty("loadedNativeAsset").GetString()), true);
                }
            }
        }

        [TestMethod]
        [TestCategory("WindowsOnly")]
        [DynamicData(nameof(HostingCases))]
        public void FrameworkHostLoadsOnlyTrustedPackagedAssets(string target, string mode, string algorithm)
        {
            string root = CaseDirectory();
            string bin = Path.Combine(root, "bin");
            string outside = root + "-outside";
            Directory.CreateDirectory(outside);
            MlDsaProcess.CopyTree(Path.Combine(MlDsaProcess.ConsumerDirectory, "bin", "Release", target), bin);
            string asset = PackagedNativeAsset(bin);
            string hash = MlDsaProcess.Hash(asset);
            File.Copy(asset, Path.Combine(outside, "symcrypt.dll"));
            if (mode == "outside-bin")
            { RemoveSymCrypt(bin); }
            string prefix = Path.Combine(root, "case");
            int exit = MlDsaProcess.Run(Path.Combine(bin, "MlDsaValidation.exe"),
                new[] { "framework-host", root, mode, Fixture(algorithm), prefix, "36", "loader", "symcrypt" },
                outside, s_password);
            using (JsonDocument report = Attach(prefix + ".hosting.json"))
            {
                Assert.AreEqual(0, exit, "Fresh-process Framework hosting failed.");
                Assert.AreEqual("PASS", report.RootElement.GetProperty("status").GetString());
                if (mode != "outside-bin")
                {
                    string loaded = report.RootElement.GetProperty("loadedNativeAsset").GetString();
                    Assert.AreEqual(Path.GetFullPath(asset), Path.GetFullPath(loaded), true);
                    Assert.AreEqual(hash, MlDsaProcess.Hash(loaded));
                }
                else
                { Assert.AreEqual(JsonValueKind.Null, report.RootElement.GetProperty("loadedNativeAsset").ValueKind); }
            }
            using (JsonDocument ignored = Attach(prefix + ".json"))
            { }
            VerifySignatures(prefix, mode != "outside-bin");
        }

        [TestMethod]
        [TestCategory("WindowsOnly")]
        [DataRow("missing")]
        [DataRow("corrupt")]
        [DataRow("wrong-architecture")]
        [DataRow("missing-exports")]
        public void FailedFallbackPreservesNativeAndLoaderCauses(string mode)
        {
            string root = CaseDirectory();
            MlDsaProcess.CopyTree(Path.Combine(MlDsaProcess.ConsumerDirectory, "bin", "Release", "net10.0"), root);
            RemoveSymCrypt(root);
            if (mode != "missing")
            {
                string asset = Path.Combine(root, "symcrypt.dll");
                if (mode == "corrupt")
                { File.WriteAllBytes(asset, new byte[] { 1, 2, 3 }); }
                else if (mode == "missing-exports")
                { File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), asset); }
                else
                {
                    string package = Directory.GetDirectories(Path.Combine(MlDsaProcess.Work, "packages", "microsoft.native.cryptography.symcrypt.symcrypt")).Single();
                    File.Copy(Path.Combine(package, "runtimes", "win-arm64", "native", "symcrypt.dll"), asset);
                }
            }
            string ambient = Path.Combine(root, "ambient");
            Directory.CreateDirectory(ambient);
            File.Copy(Path.Combine(MlDsaProcess.ConsumerDirectory, "bin", "Release", "net10.0",
                "runtimes", "win-x64", "native", "symcrypt.dll"), Path.Combine(ambient, "symcrypt.dll"));
            string reportPath = Path.Combine(root, "error.json");
            int exit = MlDsaProcess.Run("dotnet", new[] { Path.Combine(root, "MlDsaValidation.dll"),
                "binding-regression", mode, Fixture("ML-DSA-44"), reportPath }, workingDirectory: ambient,
                password: s_password, environment: new Dictionary<string, string>
                { ["PATH"] = ambient + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH") });
            Assert.AreEqual(0, exit, "The isolated native-load failure probe must complete and produce its safe report.");
            using (JsonDocument report = Attach(reportPath))
            {
                Assert.AreEqual(0, exit);
                Assert.AreEqual("PASS", report.RootElement.GetProperty("status").GetString());
                string code = mode == "missing" ? "mldsa_symcrypt_asset_missing" :
                    mode == "missing-exports" ? "mldsa_symcrypt_abi" : "mldsa_symcrypt_native_load";
                Assert.AreEqual(code, report.RootElement.GetProperty("fallbackErrorCode").GetString());
                if (mode == "corrupt" || mode == "wrong-architecture")
                { Assert.AreEqual(193, report.RootElement.GetProperty("win32Error").GetInt32()); }
            }
        }

        [TestMethod]
        public void LiveFailureReportRetainsBothCausesWithoutMessages()
        {
            string path = Path.Combine(CaseDirectory(), "errors.json");
            Assert.AreEqual(0, MlDsaProcess.Consumer(MlDsaProcess.ConsumerDirectory, "net10.0",
                new[] { "binding-regression", "error-report", "unused", path }));
            using (JsonDocument report = Attach(path))
            {
                Assert.AreEqual("PASS", report.RootElement.GetProperty("status").GetString());
                Assert.AreEqual(6, report.RootElement.GetProperty("errorChain").GetArrayLength());
                Assert.DoesNotContain("NEVER_REPORT", report.RootElement.GetRawText());
            }
        }

        [TestMethod]
        [DynamicData(nameof(ModernTargets))]
        public void InstalledNetstandardAssetRetainsNativeSigningAndProviderExportPolicy(string target)
        {
            string root = CaseDirectory();
            string output = Path.Combine(root, "consumer");
            using (JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(
                Path.Combine(MlDsaProcess.Work, "results", "package-evidence.json"))))
            {
                string version = manifest.RootElement.GetProperty("version").GetString();
                Assert.AreEqual(0, MlDsaProcess.Run("dotnet", new[]
                {
                    "build", Path.Combine(MlDsaProcess.ConsumerDirectory, "MlDsaValidation.csproj"),
                    "-c", "Release", "-f", target, "-o", output, "-p:TargetFrameworks=" + target,
                    "-p:MsalValidationVersion=" + version, "-p:MsalValidationForceNetstandard=true",
                    "-p:RestorePackagesPath=" + Path.Combine(MlDsaProcess.Work, "packages")
                }));
                Assert.AreEqual(MlDsaProcess.Hash(Path.Combine(MlDsaProcess.Work, "packages", "microsoft.identity.client",
                    version, "lib", "netstandard2.0", "Microsoft.Identity.Client.dll")),
                    MlDsaProcess.Hash(Path.Combine(output, "Microsoft.Identity.Client.dll")));
            }
            foreach (string algorithm in s_algorithms)
            {
                string prefix = Path.Combine(root, algorithm);
                Assert.AreEqual(0, MlDsaProcess.Run("dotnet", new[]
                { Path.Combine(output, "MlDsaValidation.dll"), Fixture(algorithm), prefix, "36", "loader", "symcrypt" }, password: s_password));
                using (JsonDocument report = Attach(prefix + ".json"))
                {
                    Assert.AreEqual(".NETStandard,Version=v2.0", report.RootElement.GetProperty("msalTarget").GetString());
                    Assert.AreEqual("PASS", report.RootElement.GetProperty("withCertificate").GetString());
                    Assert.AreEqual("PASS", report.RootElement.GetProperty("symCryptBinding").GetString());
                }
                VerifySignatures(prefix, true);
            }
            string denial = Path.Combine(root, "export-denied.json");
            Assert.AreEqual(0, MlDsaProcess.Run("dotnet", new[]
            { Path.Combine(output, "MlDsaValidation.dll"), "binding-regression",
                OperatingSystem.IsWindows() ? "export-denied" : "injected-export-denied", Fixture("ML-DSA-44"), denial },
                password: s_password));
            using (JsonDocument report = Attach(denial))
            {
                Assert.AreEqual(".NETStandard,Version=v2.0", report.RootElement.GetProperty("msalTarget").GetString());
                Assert.AreEqual("PASS", report.RootElement.GetProperty("nativeSigning").GetString());
                Assert.AreEqual("PASS", report.RootElement.GetProperty("exportDenial").GetString());
                Assert.AreEqual(1, report.RootElement.GetProperty("providerExportAttempts").GetInt32());
                Assert.AreEqual(!OperatingSystem.IsWindows(), report.RootElement.GetProperty("injectedExportDenial").GetBoolean());
            }
        }

        [TestMethod]
        [DynamicData(nameof(RejectionCases))]
        public void VerifiedAssertionSurvivesTokenEndpointRejection(string mode, bool injected, string target)
        {
            string reportPath = Path.Combine(CaseDirectory(), "report.json");
            int exit = MlDsaProcess.Consumer(MlDsaProcess.ConsumerDirectory, target,
                new[] { "binding-regression", mode, Fixture("ML-DSA-44"), reportPath }, s_password);
            using (JsonDocument report = Attach(reportPath))
            {
                Assert.AreEqual(0, exit);
                Assert.AreEqual("PASS", report.RootElement.GetProperty("status").GetString());
                Assert.AreEqual(injected ? "PASS" : "NOT RUN", report.RootElement.GetProperty("verifiedFallback").GetString());
                Assert.AreEqual("FAIL", report.RootElement.GetProperty("liveEsts").GetString());
                Assert.AreEqual("NOT RUN", report.RootElement.GetProperty("cache").GetString());
                Assert.AreEqual("NOT RUN", report.RootElement.GetProperty("naturalFallback").GetString());
                Assert.AreEqual(injected, report.RootElement.GetProperty("injectedCapabilityFailure").GetBoolean());
                Assert.AreEqual(injected ? "Independent native public-key verification" :
                    target == "net462" ? "Native public-key verification (net462)" : "Independent SymCrypt public-key verification",
                    report.RootElement.GetProperty("verifier").GetString());
                if (!injected)
                { Assert.AreEqual("PASS", report.RootElement.GetProperty("tamperRejection").GetString()); }
            }
        }

        [TestMethod]
        [DataRow("ML-DSA-44")]
        [DataRow("ML-DSA-65")]
        [DataRow("ML-DSA-87")]
        public void NativeSigningDoesNotRequireSymCryptAssets(string algorithm)
        {
            string root = CaseDirectory();
            MlDsaProcess.CopyTree(Path.Combine(MlDsaProcess.ConsumerDirectory, "bin", "Release", "net10.0"), root);
            RemoveSymCrypt(root);
            string prefix = Path.Combine(root, "case");
            int exit = MlDsaProcess.Run("dotnet", new[] { Path.Combine(root, "MlDsaValidation.dll"),
                Fixture(algorithm), prefix, "36", "loader", "native" }, password: s_password);
            using (JsonDocument report = Attach(prefix + ".json"))
            {
                Assert.AreEqual(0, exit);
                Assert.AreEqual("PASS", report.RootElement.GetProperty("withCertificate").GetString());
            }
            VerifySignatures(prefix, false);
        }

        [TestMethod]
        [DynamicData(nameof(PublishCases))]
        public void PublishedConsumerLoadsItsNativeAsset(string target, bool singleFile, bool forceNetstandard)
        {
            string root = CaseDirectory();
            string publish = Path.Combine(root, "publish");
            string extraction = Path.Combine(root, "extracted");
            using (JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(
                Path.Combine(MlDsaProcess.Work, "results", "package-evidence.json"))))
            {
                Assert.AreEqual(0, MlDsaProcess.Run("dotnet", new[]
                {
                    "publish", Path.Combine(MlDsaProcess.ConsumerDirectory, "MlDsaValidation.csproj"),
                    "-c", "Release", "-f", target, "-r", OperatingSystem.IsWindows() ? "win-x64" : "linux-x64", "--self-contained", "false", "-o", publish,
                    "-p:TargetFrameworks=" + target, "-p:MsalValidationVersion=" + manifest.RootElement.GetProperty("version").GetString(),
                    "-p:RestorePackagesPath=" + Path.Combine(MlDsaProcess.Work, "packages"),
                    "-p:PublishSingleFile=" + singleFile, "-p:IncludeNativeLibrariesForSelfExtract=true",
                    "-p:MsalValidationForceNetstandard=" + forceNetstandard
                }), "The real package-only consumer must publish successfully.");
            }
            if (singleFile)
            {
                Assert.IsEmpty(Directory.GetFiles(publish, OperatingSystem.IsWindows() ? "symcrypt.dll" : "libsymcrypt.so", SearchOption.AllDirectories));
                Assert.IsFalse(File.Exists(Path.Combine(publish, "Microsoft.Identity.Client.dll")));
            }
            string prefix = Path.Combine(root, "deployment");
            Assert.AreEqual(0, MlDsaProcess.Run(Path.Combine(publish, OperatingSystem.IsWindows() ? "MlDsaValidation.exe" : "MlDsaValidation"),
                new[] { "deployment", prefix }, environment: new Dictionary<string, string>
                { ["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = extraction }));
            using (JsonDocument report = Attach(prefix + ".json"))
            {
                Assert.AreEqual("PASS", report.RootElement.GetProperty("status").GetString());
                if (forceNetstandard)
                {
                    Assert.AreEqual(".NETStandard,Version=v2.0", report.RootElement.GetProperty("msalTarget").GetString());
                }
                StringAssert.StartsWith(report.RootElement.GetProperty("nativeAsset").GetString(),
                    (singleFile ? extraction : publish) + Path.DirectorySeparatorChar);
            }
            Assert.AreEqual(0, MlDsaProcess.Run(MlDsaProcess.OpenSsl, new[]
            {
                "pkeyutl", "-verify", "-pubin", "-keyform", "DER", "-inkey", prefix + ".public.der",
                "-rawin", "-in", prefix + ".input", "-sigfile", prefix + ".signature"
            }), "Independent verification of the deployed signature failed.");
        }

        [TestMethod]
        [DataRow("4.90.0")]
        [DataRow("99.0.0-other-mldsa-validation")]
        [DataRow("99.0.0+mldsa-validation")]
        public void PackageVersionOverrideCannotShipValidationAssets(string packageVersion)
        {
            string root = CaseDirectory();
            int exit = Pack(root, packageVersion, true);
            Assert.AreNotEqual(0, exit, "NuGet PackageVersion, not the assembly Version, must enforce the nonshipping guard.");
            Assert.IsEmpty(Directory.GetFiles(root, "*.nupkg"));
        }

        [TestMethod]
        public void MsalPackageDelegatesNativeOwnershipToWilson()
        {
            using (JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(
                Path.Combine(MlDsaProcess.Work, "results", "package-evidence.json"))))
            {
                string version = manifest.RootElement.GetProperty("version").GetString();
                string package = Path.Combine(MlDsaProcess.Work, "packages", "microsoft.identity.client", version,
                    "microsoft.identity.client." + version + ".nupkg");
                Assert.AreEqual(manifest.RootElement.GetProperty("sha256").GetString(), MlDsaProcess.Hash(package));
                using (ZipArchive archive = ZipFile.OpenRead(package))
                {
                    Assert.IsFalse(archive.Entries.Any(entry => entry.FullName.StartsWith("runtimes/", StringComparison.Ordinal)));
                    Assert.IsNull(archive.GetEntry("buildTransitive/Microsoft.Identity.Client.targets"));
                    using (var reader = new StreamReader(archive.Entries.Single(entry => entry.FullName.EndsWith(".nuspec", StringComparison.Ordinal)).Open()))
                        StringAssert.Contains(reader.ReadToEnd(), "Microsoft.IdentityModel.SymCrypt");
                }
            }
        }

        [TestMethod]
        public void OrdinaryPackageCannotConsumeUnreleasedValidationDependency()
        {
            string root = CaseDirectory();
            Assert.AreNotEqual(0, Pack(root, "99.0.0-ordinary-package-test", false));
            Assert.IsEmpty(Directory.GetFiles(root, "*.nupkg"));
        }

        private int Pack(string output, string version, bool assets)
        {
            using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(
                Path.Combine(MlDsaProcess.Work, "results", "package-evidence.json")));
            return MlDsaProcess.Run("dotnet", new[]
            {
                "pack", Path.Combine(MlDsaProcess.Repository, "src", "client", "Microsoft.Identity.Client", "Microsoft.Identity.Client.csproj"),
                "-c", "Release", "--no-build", "--no-restore", "-o", output,
                "-p:INCLUDE_MOBILE_AND_LEGACY_TFM=",
                "-p:MicrosoftIdentityClientVersion=99.0.0-mldsa-validation.guard",
                "-p:PackageVersion=" + version,
                "-p:IdentityModelSymCryptVersion=" + manifest.RootElement.GetProperty("wilsonVersion").GetString(),
                "-p:SymCryptNonShippingValidation=" + assets
            }, expectedDiagnostic: assets ?
                "Nonshipping Wilson integration must not produce a production MSAL package." :
                "A local Wilson validation package must not enter a production MSAL package");
        }

        private string CaseDirectory()
        {
            string path = Path.Combine(MlDsaProcess.Work, "cases", Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(path);
            return path;
        }
        private static string Fixture(string algorithm) => Path.Combine(s_fixtures, algorithm + ".pfx");
        private JsonDocument Attach(string path)
        {
            Assert.IsTrue(File.Exists(path), "Required case report was not produced.");
            TestContext.AddResultFile(path);
            return JsonDocument.Parse(File.ReadAllText(path));
        }
        private static void RemoveSymCrypt(string root)
        {
            foreach (string path in Directory.GetFiles(root, OperatingSystem.IsWindows() ? "symcrypt.dll" : "libsymcrypt.so", SearchOption.AllDirectories))
            { File.Delete(path); }
        }
        private void VerifySignatures(string prefix, bool symCrypt)
        {
            Assert.AreEqual(0, MlDsaProcess.Run(MlDsaProcess.OpenSsl,
                new[] { "x509", "-inform", "DER", "-in", prefix + ".cer", "-pubkey", "-noout", "-out", prefix + ".pub.pem" }));
            foreach (string suffix in symCrypt ? new[] { "thumbprint", "x5c", "thumbprint-symcrypt", "x5c-symcrypt" } : new[] { "thumbprint", "x5c" })
            {
                Assert.AreEqual(0, MlDsaProcess.Run(MlDsaProcess.OpenSsl, new[]
                { "pkeyutl", "-verify", "-pubin", "-inkey", prefix + ".pub.pem", "-rawin", "-in", prefix + "-" + suffix + ".input",
                    "-sigfile", prefix + "-" + suffix + ".signature" }), "Independent OpenSSL verification failed.");
            }
            string evidence = prefix + ".verification.json";
            File.WriteAllText(evidence, JsonSerializer.Serialize(new { independentVerification = "PASS", symCrypt }));
            TestContext.AddResultFile(evidence);
        }
    }

    [TestClass]
    [TestCategory("MlDsaIntegration")]
    [TestCategory("MlDsaMemoryOnly")]
    public class MlDsaMemoryPackageTests
    {
        public static IEnumerable<object[]> Targets =>
            (OperatingSystem.IsWindows() ? new[] { "net462", "net472", "net8.0", "net10.0" } : new[] { "net10.0" })
            .Select(target => new object[] { target });

        [TestMethod]
        [DynamicData(nameof(Targets))]
        public void InstalledTokenApiPreservesNativeFirstAndInjectedFallback(string target)
        {
            Assert.AreEqual(0, MlDsaProcess.Consumer(MlDsaProcess.ConsumerDirectory, target, new[] { "memory-only-package" }),
                "The installed public token API must verify native and injected fallback assertions; net462 must reject before export or POST.");
        }

        public static IEnumerable<object[]> FallbackTargets => Targets.Where(row => (string)row[0] != "net462");

        [TestMethod]
        [DynamicData(nameof(FallbackTargets))]
        public void NativeAssetsCanBeExcludedAndReenabledThroughMsalReference(string target)
        {
            // Arrange
            using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(
                Path.Combine(MlDsaProcess.Work, "results", "package-evidence.json")));
            string root = Path.Combine(MlDsaProcess.Work, "cases", Guid.NewGuid().ToString("N"));
            foreach (bool excluded in new[] { true, false })
            {
                string consumer = Path.Combine(root, excluded ? "excluded" : "reenabled");
                Directory.CreateDirectory(consumer);
                foreach (string file in Directory.GetFiles(MlDsaProcess.ConsumerDirectory))
                {
                    File.Copy(file, Path.Combine(consumer, Path.GetFileName(file)));
                }

                // Act
                Assert.AreEqual(0, MlDsaProcess.Run("dotnet", new[]
                {
                    "build", Path.Combine(consumer, "MlDsaValidation.csproj"), "-c", "Release", "-v", "quiet",
                    "-p:TargetFrameworks=" + target, "-p:PlatformTarget=x64",
                    "-p:MsalValidationVersion=" + manifest.RootElement.GetProperty("version").GetString(),
                    "-p:MsalValidationExcludeAssets=" + (excluded ? "native" : string.Empty),
                    "-p:RestorePackagesPath=" + Path.Combine(MlDsaProcess.Work, "packages")
                }, consumer));

                // Assert
                bool hasNative = Directory.GetFiles(Path.Combine(consumer, "bin"), "*", SearchOption.AllDirectories)
                    .Any(path => Path.GetFileName(path) is "symcrypt.dll" or "libsymcrypt.so");
                Assert.AreEqual(!excluded, hasNative, "The MSAL reference must control transitive native asset deployment.");
                Assert.AreEqual(0, MlDsaProcess.Consumer(consumer, target,
                    new[] { excluded ? "memory-only-package-excluded" : "memory-only-package" }),
                    "Native exclusion must preserve platform signing and reject fallback before private export or another POST.");
            }
        }
    }

    internal static class MlDsaProcess
    {
        internal static string Work => Required("MSAL_MLDSA_WORK");
        internal static string Repository => Required("MSAL_MLDSA_REPOSITORY");
        internal static string OpenSsl => Required("MSAL_MLDSA_OPENSSL");
        internal static string ConsumerDirectory => Path.Combine(Work, "consumer");
        internal static string Required(string name)
        {
            string value = Environment.GetEnvironmentVariable(name);
            Assert.IsFalse(string.IsNullOrWhiteSpace(value), name + " is required setup; this case cannot skip.");
            return value;
        }
        internal static int Consumer(string consumer, string target, string[] arguments, string password = null)
        {
            string app = Path.Combine(consumer, "bin", "Release", target, "MlDsaValidation");
            return target.StartsWith("net4", StringComparison.Ordinal) ? Run(app + ".exe", arguments, password: password) :
                Run("dotnet", new[] { app + ".dll" }.Concat(arguments).ToArray(), password: password);
        }
        internal static int Run(string executable, string[] arguments, string workingDirectory = null, string password = null,
            string expectedDiagnostic = null, IDictionary<string, string> environment = null)
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = workingDirectory ?? Work
            };
            foreach (string argument in arguments)
            { start.ArgumentList.Add(argument); }
            if (password is not null)
            { start.Environment["MSAL_MLDSA_TEST_PASSWORD"] = password; }
            if (environment is not null)
            {
                foreach (var variable in environment)
                { start.Environment[variable.Key] = variable.Value; }
            }
            using (var process = Process.Start(start))
            {
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(600000))
                {
                    process.Kill(entireProcessTree: true);
                    Assert.Fail("Isolated validation process exceeded its bounded timeout.");
                }
                Assert.IsTrue(System.Threading.Tasks.Task.WaitAll(new System.Threading.Tasks.Task[] { output, error }, 30000),
                    "The exited validation process did not close its redirected output within the bounded drain timeout.");
                if (expectedDiagnostic is not null)
                {
                    bool expectedDiagnosticFound = (output.Result + error.Result).Contains(expectedDiagnostic, StringComparison.Ordinal);
                    Assert.IsTrue(expectedDiagnosticFound,
                        "The expected package guard diagnostic was not produced.");
                }
                // Reports are deliberately safer than raw subprocess/service output.
                return process.ExitCode;
            }
        }
        internal static string Hash(string path)
        {
            using (var stream = File.OpenRead(path))
            using (SHA256 sha = SHA256.Create())
            { return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", ""); }
        }
        internal static void CopyTree(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (string file in Directory.GetFiles(source))
            { File.Copy(file, Path.Combine(destination, Path.GetFileName(file))); }
            foreach (string directory in Directory.GetDirectories(source))
            { CopyTree(directory, Path.Combine(destination, Path.GetFileName(directory))); }
        }
    }
}
