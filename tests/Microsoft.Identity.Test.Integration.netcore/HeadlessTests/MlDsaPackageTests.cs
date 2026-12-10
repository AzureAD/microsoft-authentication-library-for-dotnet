// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Asn1;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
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
        public static IEnumerable<object[]> SigningCases =>
            s_targets.SelectMany(target => s_algorithms.Select(algorithm => new object[] { target, algorithm }));
        public static IEnumerable<object[]> ClassicalCases =>
            s_targets.SelectMany(target => new[] { "RSA", "EC" }.Select(algorithm => new object[] { target, algorithm }));
        public static IEnumerable<object[]> CompositeCases =>
            s_targets.SelectMany(target => new[] { "ML-DSA-44-ES256", "ML-DSA-65-ES256", "ML-DSA-65-ES384", "ML-DSA-87-ES384" }
                .Select(algorithm => new object[] { target, algorithm }));
        public static IEnumerable<object[]> RetryCases =>
            s_targets.Select(target => new object[] { target });
        public static IEnumerable<object[]> ModernTargets =>
            s_targets.Where(target => !target.StartsWith("net4", StringComparison.Ordinal))
                .Select(target => new object[] { target });
        public static IEnumerable<object[]> PublishCases =>
            ModernTargets.SelectMany(target => new[]
            {
                new object[] { (string)target[0], false, false },
                new object[] { (string)target[0], true, false },
                new object[] { (string)target[0], true, true }
            });

        private static string s_password;
        private static string s_fixtures;
        public TestContext TestContext { get; set; }

        [ClassInitialize]
        public static void Initialize(TestContext context)
        {
            s_password = Guid.NewGuid().ToString("N");
            s_fixtures = Path.Combine(MlDsaProcess.Work, "fixtures-" + Guid.NewGuid().ToString("N"));
            int exit = MlDsaProcess.Run(OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh", new[]
            {
                "-NoProfile", "-NonInteractive", "-File",
                Path.Combine(MlDsaProcess.Repository, "build", "mldsa", "new-mldsa-validation-fixtures.ps1"),
                "-OutputDirectory", s_fixtures, "-OpenSsl", MlDsaProcess.OpenSsl, "-IncludeClassical"
            }, password: s_password);
            Assert.AreEqual(0, exit, "Native ML-DSA fixture generation is required.");
        }

        [ClassCleanup]
        public static void Cleanup()
        {
            if (s_fixtures is not null && Directory.Exists(s_fixtures))
            {
                foreach (string pfx in Directory.GetFiles(s_fixtures, "*.pfx"))
                {
                    File.Delete(pfx);
                }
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
                new[] { Fixture(algorithm), prefix, "36", "loader" }, s_password);
            using (JsonDocument report = Attach(prefix + ".json"))
            {
                Assert.AreEqual(0, exit, "Packaged WithCertificate signing failed; see the safe report.");
                foreach (string field in new[] { "certificateLoad", "privateKeyAccess", "withCertificate" })
                {
                    Assert.AreEqual("PASS", report.RootElement.GetProperty(field).GetString(), field);
                }
                using (JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(
                    Path.Combine(MlDsaProcess.Work, "results", "package-evidence.json"))))
                {
                    StringAssert.Contains(report.RootElement.GetProperty("msalVersion").GetString(),
                        manifest.RootElement.GetProperty("version").GetString());
                }
            }
            VerifySignatures(prefix);
        }

        [TestMethod]
        [DynamicData(nameof(CompositeCases))]
        public void PackagedCompositeAssertionsCrossVerifyBothComponents(string target, string algorithm)
        {
            // Arrange
            string prefix = CaseDirectory();

            // Act
            int exit = MlDsaProcess.Consumer(MlDsaProcess.ConsumerDirectory, target,
                new[] { "composite", algorithm, prefix }, s_password);

            // Assert
            using (JsonDocument report = Attach(prefix + ".json"))
            {
                Assert.AreEqual(0, exit, "Built-in composite signing failed; see safe consumer report.");
                Assert.AreEqual("PASS", report.RootElement.GetProperty("status").GetString());
            }
            foreach (string source in new[] { "generated", "import" })
                foreach (string header in new[] { "thumbprint", "x5c" })
                {
                    VerifyCompositeSignature(prefix, prefix + "-" + source + "-" + header, algorithm);
                }
        }

        private static void VerifyCompositeSignature(string prefix, string assertion, string algorithm)
        {
            // Independent combiner reconstruction, with both primitives verified by OpenSSL,
            // not by BCL CompositeMLDsa or the product signing implementation.
            bool level44 = algorithm == "ML-DSA-44-ES256";
            bool level87 = algorithm == "ML-DSA-87-ES384";
            bool p384 = level87 || algorithm == "ML-DSA-65-ES384";
            int publicSize = level44 ? 1312 : level87 ? 2592 : 1952;
            int signatureSize = level44 ? 2420 : level87 ? 4627 : 3309;
            string label = level44 ? "COMPSIG-MLDSA44-ECDSA-P256-SHA256" :
                level87 ? "COMPSIG-MLDSA87-ECDSA-P384-SHA512" :
                p384 ? "COMPSIG-MLDSA65-ECDSA-P384-SHA512" : "COMPSIG-MLDSA65-ECDSA-P256-SHA512";
            string mlOid = level44 ? "2.16.840.1.101.3.4.3.17" :
                level87 ? "2.16.840.1.101.3.4.3.19" : "2.16.840.1.101.3.4.3.18";
            using (var certificate = X509CertificateLoader.LoadCertificateFromFile(prefix + ".cer"))
            {
                byte[] publicKey = certificate.GetPublicKey();
                File.WriteAllBytes(prefix + ".ml.spki", EncodeSpki(mlOid, null, publicKey.Take(publicSize).ToArray()));
                File.WriteAllBytes(prefix + ".ec.spki", EncodeSpki("1.2.840.10045.2.1",
                    p384 ? "1.3.132.0.34" : "1.2.840.10045.3.1.7", publicKey.Skip(publicSize).ToArray()));
            }
            using (HashAlgorithm hash = level44 ? SHA256.Create() : SHA512.Create())
            {
                byte[] representative = Encoding.ASCII.GetBytes("CompositeAlgorithmSignatures2025" + label)
                    .Concat(new byte[] { 0 }).Concat(hash.ComputeHash(File.ReadAllBytes(assertion + ".input"))).ToArray();
                File.WriteAllBytes(assertion + ".representative", representative);
            }
            byte[] signature = File.ReadAllBytes(assertion + ".signature");
            byte[] mlSignature = signature.Take(signatureSize).ToArray();
            byte[] ecSignature = signature.Skip(signatureSize).ToArray();
            File.WriteAllBytes(assertion + ".ml.sig", mlSignature);
            File.WriteAllBytes(assertion + ".ec.sig", ecSignature);
            string[] mlArgs =
            {
                "pkeyutl", "-verify", "-pubin", "-keyform", "DER", "-inkey", prefix + ".ml.spki",
                "-rawin", "-in", assertion + ".representative", "-sigfile", assertion + ".ml.sig",
                "-pkeyopt", "context-string:" + label
            };
            string[] ecArgs =
            {
                "pkeyutl", "-verify", "-pubin", "-keyform", "DER", "-inkey", prefix + ".ec.spki",
                "-rawin", "-digest", p384 ? "sha384" : "sha256",
                "-in", assertion + ".representative", "-sigfile", assertion + ".ec.sig"
            };
            Assert.AreEqual(0, MlDsaProcess.Run(MlDsaProcess.OpenSsl, mlArgs), "Independent ML-DSA component verification failed.");
            Assert.AreEqual(0, MlDsaProcess.Run(MlDsaProcess.OpenSsl, ecArgs), "Independent ECDSA component verification failed.");
            mlSignature[0] ^= 1;
            File.WriteAllBytes(assertion + ".ml.sig", mlSignature);
            Assert.AreNotEqual(0, MlDsaProcess.Run(MlDsaProcess.OpenSsl, mlArgs), "Corrupted ML-DSA component was accepted.");
            ecSignature[ecSignature.Length - 1] ^= 1;
            File.WriteAllBytes(assertion + ".ec.sig", ecSignature);
            Assert.AreNotEqual(0, MlDsaProcess.Run(MlDsaProcess.OpenSsl, ecArgs), "Corrupted ECDSA component was accepted.");
        }

        private static byte[] EncodeSpki(string oid, string curve, byte[] publicKey)
        {
            var writer = new AsnWriter(AsnEncodingRules.DER);
            using (writer.PushSequence())
            {
                using (writer.PushSequence())
                {
                    writer.WriteObjectIdentifier(oid);
                    if (curve is not null)
                    {
                        writer.WriteObjectIdentifier(curve);
                    }
                }
                writer.WriteBitString(publicKey);
            }
            return writer.Encode();
        }

        [TestMethod]
        [DynamicData(nameof(ClassicalCases))]
        public void PackagedClassicalCertificateSignsAndVerifies(string target, string algorithm)
        {
            // Arrange
            string prefix = CaseDirectory();

            // Act
            int exit = MlDsaProcess.Consumer(MlDsaProcess.ConsumerDirectory, target,
                new[] { Fixture(algorithm), prefix, "36", "loader" }, s_password);

            // Assert
            using (JsonDocument report = Attach(prefix + ".json"))
            {
                Assert.AreEqual(0, exit);
                Assert.AreEqual("PASS", report.RootElement.GetProperty("withCertificate").GetString());
                Assert.AreEqual(algorithm == "RSA" ? "PS256" : "ES256", report.RootElement.GetProperty("algorithm").GetString());
                Assert.AreEqual("PASS", report.RootElement.GetProperty("classicalVerification").GetString());
            }
        }

        [TestMethod]
        [DynamicData(nameof(RetryCases))]
        public void PackagedNativeSigningSurvivesStsRetryThenUsesCache(string target)
        {
            // Arrange
            string prefix = CaseDirectory();

            // Act
            int exit = MlDsaProcess.Consumer(MlDsaProcess.ConsumerDirectory, target,
                new[] { Fixture("ML-DSA-44"), prefix, "36", "loader", "retry" }, s_password);

            // Assert
            using (JsonDocument report = Attach(prefix + ".json"))
            {
                Assert.AreEqual(0, exit);
                Assert.AreEqual(2, report.RootElement.GetProperty("tokenExchanges").GetInt32());
                Assert.AreEqual(1, report.RootElement.GetProperty("signingEvents").GetInt32());
                Assert.AreEqual("PASS", report.RootElement.GetProperty("cache").GetString());
            }
            VerifySignatures(prefix);
        }

        [TestMethod]
        [DynamicData(nameof(ModernTargets))]
        public void InstalledNetstandardAssetSignsAndCrossVerifies(string target)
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
                {
                    Path.Combine(output, "MlDsaValidation.dll"), Fixture(algorithm), prefix, "36", "loader"
                }, password: s_password));
                using (JsonDocument report = Attach(prefix + ".json"))
                {
                    Assert.AreEqual(".NETStandard,Version=v2.0", report.RootElement.GetProperty("msalTarget").GetString());
                    Assert.AreEqual("PASS", report.RootElement.GetProperty("withCertificate").GetString());
                }
                VerifySignatures(prefix);
            }
            foreach (string algorithm in new[] { "ML-DSA-44-ES256", "ML-DSA-65-ES256", "ML-DSA-65-ES384", "ML-DSA-87-ES384" })
            {
                string prefix = Path.Combine(root, algorithm);
                Assert.AreEqual(0, MlDsaProcess.Run("dotnet", new[]
                {
                    Path.Combine(output, "MlDsaValidation.dll"), "composite", algorithm, prefix
                }));
                using (JsonDocument report = Attach(prefix + ".json"))
                {
                    Assert.AreEqual(".NETStandard,Version=v2.0", report.RootElement.GetProperty("msalTarget").GetString());
                    Assert.AreEqual("PASS", report.RootElement.GetProperty("status").GetString());
                }
                foreach (string source in new[] { "generated", "import" })
                    foreach (string header in new[] { "thumbprint", "x5c" })
                    {
                        VerifyCompositeSignature(prefix, prefix + "-" + source + "-" + header, algorithm);
                    }
            }
        }

        [TestMethod]
        [DynamicData(nameof(PublishCases))]
        public void PublishedConsumerSignsWithoutMSALNativeAssets(string target, bool singleFile, bool forceNetstandard)
        {
            string root = Path.Combine(CaseDirectory(), "remove-symcrypt-native-signing");
            string publish = Path.Combine(root, "publish");
            using (JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(
                Path.Combine(MlDsaProcess.Work, "results", "package-evidence.json"))))
            {
                Assert.AreEqual(0, MlDsaProcess.Run("dotnet", new[]
                {
                    "publish", Path.Combine(MlDsaProcess.ConsumerDirectory, "MlDsaValidation.csproj"),
                    "-c", "Release", "-f", target, "-r", OperatingSystem.IsWindows() ? "win-x64" : "linux-x64",
                    "--self-contained", "false", "-o", publish, "-p:TargetFrameworks=" + target,
                    "-p:MsalValidationVersion=" + manifest.RootElement.GetProperty("version").GetString(),
                    "-p:RestorePackagesPath=" + Path.Combine(MlDsaProcess.Work, "packages"),
                    "-p:PublishSingleFile=" + singleFile, "-p:IncludeNativeLibrariesForSelfExtract=true",
                    "-p:MsalValidationForceNetstandard=" + forceNetstandard
                }), "Package-only publish failed.");
            }

            AssertNoSymCryptAssets(publish);
            if (singleFile)
            {
                Assert.IsFalse(File.Exists(Path.Combine(publish, "Microsoft.Identity.Client.dll")));
            }

            string prefix = Path.Combine(root, "published");
            string executable = Path.Combine(publish, OperatingSystem.IsWindows() ? "MlDsaValidation.exe" : "MlDsaValidation");
            string[] arguments = { Fixture("ML-DSA-65"), prefix, "36", "loader" };
            int exit = target.StartsWith("net4", StringComparison.Ordinal) || singleFile
                ? MlDsaProcess.Run(executable, arguments, password: s_password)
                : MlDsaProcess.Run("dotnet", new[] { Path.Combine(publish, "MlDsaValidation.dll") }
                    .Concat(arguments).ToArray(), password: s_password);
            using (JsonDocument report = Attach(prefix + ".json"))
            {
                Assert.AreEqual(0, exit);
                Assert.AreEqual("PASS", report.RootElement.GetProperty("withCertificate").GetString());
                if (forceNetstandard)
                {
                    Assert.AreEqual(".NETStandard,Version=v2.0", report.RootElement.GetProperty("msalTarget").GetString());
                }
            }
            VerifySignatures(prefix);
            string compositePrefix = Path.Combine(root, "composite");
            string[] compositeArguments = { "composite", "ML-DSA-44-ES256", compositePrefix };
            Assert.AreEqual(0, singleFile
                ? MlDsaProcess.Run(executable, compositeArguments)
                : MlDsaProcess.Run("dotnet", new[] { Path.Combine(publish, "MlDsaValidation.dll") }
                    .Concat(compositeArguments).ToArray()));
            using (JsonDocument report = Attach(compositePrefix + ".json"))
            {
                Assert.AreEqual("PASS", report.RootElement.GetProperty("status").GetString());
                if (forceNetstandard)
                {
                    Assert.AreEqual(".NETStandard,Version=v2.0", report.RootElement.GetProperty("msalTarget").GetString());
                }
            }
            foreach (string source in new[] { "generated", "import" })
                foreach (string header in new[] { "thumbprint", "x5c" })
                {
                    VerifyCompositeSignature(compositePrefix, compositePrefix + "-" + source + "-" + header, "ML-DSA-44-ES256");
                }
        }

        [TestMethod]
        public void OrdinaryPackageOmitsNativeCryptoAssetsAndDependencies()
        {
            string output = CaseDirectory();
            Assert.AreEqual(0, Pack(output, "99.0.0-native-package-test"));
            string packagePath = Directory.GetFiles(output, "*.nupkg").Single();
            using (ZipArchive archive = ZipFile.OpenRead(packagePath))
            {
                Assert.IsFalse(archive.Entries.Any(entry =>
                    entry.FullName.StartsWith("runtimes/", StringComparison.Ordinal) ||
                    entry.FullName.IndexOf("SymCrypt", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    entry.FullName.IndexOf("symcrypt", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    entry.FullName == "buildTransitive/Microsoft.Identity.Client.targets"));
                ZipArchiveEntry nuspec = archive.Entries.Single(entry => entry.FullName.EndsWith(".nuspec", StringComparison.Ordinal));
                using (var reader = new StreamReader(nuspec.Open()))
                {
                    XDocument nuspecDocument = XDocument.Parse(reader.ReadToEnd());
                    Assert.IsFalse(nuspecDocument.Descendants().Any(element =>
                        element.Name.LocalName == "dependency" &&
                        element.Attribute("id")?.Value.IndexOf("symcrypt", StringComparison.OrdinalIgnoreCase) >= 0));
                }
            }
        }

        private int Pack(string output, string version)
        {
            return MlDsaProcess.Run("dotnet", new[]
            {
                "pack", Path.Combine(MlDsaProcess.Repository, "src", "client", "Microsoft.Identity.Client", "Microsoft.Identity.Client.csproj"),
                "-c", "Release", "--no-build", "--no-restore", "-o", output,
                "-p:INCLUDE_MOBILE_AND_LEGACY_TFM=", "-p:MicrosoftIdentityClientVersion=" + version,
                "-p:PackageVersion=" + version
            });
        }

        private void VerifySignatures(string prefix)
        {
            Assert.AreEqual(0, MlDsaProcess.Run(MlDsaProcess.OpenSsl, new[]
            {
                "x509", "-inform", "DER", "-in", prefix + ".cer", "-pubkey", "-noout", "-out", prefix + ".pub.pem"
            }));
            foreach (string suffix in new[] { "thumbprint", "x5c" })
            {
                Assert.AreEqual(0, MlDsaProcess.Run(MlDsaProcess.OpenSsl, new[]
                {
                    "pkeyutl", "-verify", "-pubin", "-inkey", prefix + ".pub.pem", "-rawin",
                    "-in", prefix + "-" + suffix + ".input", "-sigfile", prefix + "-" + suffix + ".signature"
                }), "Independent OpenSSL verification failed.");
            }
        }

        private static void AssertNoSymCryptAssets(string root)
        {
            Assert.IsFalse(Directory.GetFiles(root, "*", SearchOption.AllDirectories)
                .Any(path => Path.GetRelativePath(root, path).IndexOf("symcrypt", StringComparison.OrdinalIgnoreCase) >= 0));
        }

        [TestMethod]
        [DataRow("Microsoft.Identity.Client.dll", false)]
        [DataRow("SymCrypt.dll", true)]
        [DataRow("symcrypt/provider.dll", true)]
        public void NativeAssetCheckIgnoresParentButRejectsPublishedAssets(string relativePath, bool rejected)
        {
            // Arrange
            string root = Path.Combine(CaseDirectory(), "remove-symcrypt-native-signing");
            string file = Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            File.WriteAllBytes(file, Array.Empty<byte>());

            // Act / Assert
            if (rejected)
            {
                Assert.ThrowsExactly<AssertFailedException>(() => AssertNoSymCryptAssets(root));
            }
            else
            {
                AssertNoSymCryptAssets(root);
            }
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
            return target.StartsWith("net4", StringComparison.Ordinal)
                ? Run(app + ".exe", arguments, password: password)
                : Run("dotnet", new[] { app + ".dll" }.Concat(arguments).ToArray(), password: password);
        }

        internal static int Run(string executable, string[] arguments, string workingDirectory = null, string password = null,
            IDictionary<string, string> environment = null)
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
            {
                start.ArgumentList.Add(argument);
            }
            if (password is not null)
            {
                start.Environment["MSAL_MLDSA_TEST_PASSWORD"] = password;
            }
            if (environment is not null)
            {
                foreach (var variable in environment)
                {
                    start.Environment[variable.Key] = variable.Value;
                }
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
                System.Threading.Tasks.Task.WaitAll(output, error);
                return process.ExitCode;
            }
        }

        internal static string Hash(string path)
        {
            using (var stream = File.OpenRead(path))
            using (SHA256 sha = SHA256.Create())
            {
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
            }
        }
    }
}
