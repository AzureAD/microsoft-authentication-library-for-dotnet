// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Security.Cryptography;
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.KeyAttestation.Attestation;
using Microsoft.Identity.Client.PlatformsCommon.Shared;
using Microsoft.Identity.Client.Utils;
using Microsoft.Identity.Test.Common;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit
{
    [TestClass]
    [DeploymentItem("Resources/testCert.crtfile")]
    public class CryptographyTests : TestBase
    {
        [TestMethod]
        [DataRow("relative.dll")]
        [DataRow(@"C:relative.dll")]
        [DataRow(@"\relative.dll")]
        public void NativeLoaderRejectsNonAbsolutePaths(string path)
        {
            Assert.ThrowsExactly<ArgumentException>(() => WindowsNativeLibrary.Load(path, 0x900));
            Assert.ThrowsExactly<ArgumentException>(() => WindowsDllLoader.Load(path));
        }

        [TestMethod]
        [TestCategory("WindowsOnly")]
        [DataRow(false)]
        [DataRow(true)]
        public void SharedNativeLoaderRetainsCallerOwnedModuleLifetime(bool attestation)
        {
            string directory = Path.Combine(Path.GetTempPath(), "msal-native-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "test-version.dll");
            IntPtr first = IntPtr.Zero;
            IntPtr second = IntPtr.Zero;
            try
            {
                File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), path);
                first = attestation ? WindowsDllLoader.Load(path) : WindowsNativeLibrary.Load(path, 0x900);
                second = attestation ? WindowsDllLoader.Load(path) : WindowsNativeLibrary.Load(path, 0x900);
                Assert.AreEqual(first, second);
                var getSize = Marshal.GetDelegateForFunctionPointer<GetVersionSize>(GetProcAddress(second, "GetFileVersionInfoSizeW"));
                WindowsDllLoader.Free(first);
                first = IntPtr.Zero;
                Assert.IsGreaterThan(0u, getSize(Path.Combine(Environment.SystemDirectory, "kernel32.dll"), out _));
                WindowsNativeLibrary.Free(second);
                second = IntPtr.Zero;
                Assert.AreEqual(IntPtr.Zero, GetModuleHandle(path));
            }
            finally
            {
                WindowsNativeLibrary.Free(first);
                WindowsNativeLibrary.Free(second);
                if (File.Exists(path)) { File.Delete(path); }
                Directory.Delete(directory);
            }
        }

        [TestMethod]
        [TestCategory("WindowsOnly")]
        public void AttestationLoaderPreservesSafeWin32Failure()
        {
            string path = Path.Combine(Path.GetTempPath(), "NEVER_REPORT_" + Guid.NewGuid().ToString("N") + ".dll");
            var failure = Assert.ThrowsExactly<MsalClientException>(() => WindowsDllLoader.Load(path));
            Assert.AreEqual("attestationmodule_load_failure", failure.ErrorCode);
            Assert.IsInstanceOfType<Win32Exception>(failure.InnerException);
            Assert.AreEqual(126, ((Win32Exception)failure.InnerException).NativeErrorCode);
            Assert.DoesNotContain("NEVER_REPORT", failure.Message);
        }

        [TestMethod]
        [DataRow(193, "wrong architecture")]
        [DataRow(216, "wrong architecture")]
        [DataRow(126, "dependencies is missing")]
        [DataRow(5, "Win32 error 0x5")]
        public void AttestationDiagnosticsClassifyWrappedWin32Failures(int error, string expected)
        {
            string diagnostic = NativeDiagnostics.DescribeLoadFailure(
                new MsalClientException("attestationmodule_load_failure", "NEVER_REPORT",
                    new Win32Exception(error, "NEVER_REPORT")));
            StringAssert.Contains(diagnostic, expected);
            Assert.DoesNotContain("NEVER_REPORT", diagnostic);
            Assert.DoesNotContain("NEVER_REPORT", NativeDiagnostics.DescribeLoadFailure(new Exception("NEVER_REPORT")));
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi, CharSet = CharSet.Unicode)]
        private delegate uint GetVersionSize(string path, out uint ignored);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);

        [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string path);

        [TestMethod]
        [TestCategory("CryptographyTests")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Internal.Analyzers", "IA5352:DoNotMisuseCryptographicApi", Justification = "Suppressing RoslynAnalyzers: Rule: IA5352 - Do Not Misuse Cryptographic APIs in test only code")]
        public void SignWithRsa()
        {
            var serviceBundle = TestCommon.CreateDefaultServiceBundle();
            // Tests the cryptography libraries used by MSAL to sign with certificates
            string resource = ResourceHelper.GetTestResourceRelativePath("testCert.crtfile");
            var cert = X509CertificateLoader.LoadPkcs12FromFile(resource, TestConstants.TestPlaceholderCredential);
            var crypto = serviceBundle.PlatformProxy.CryptographyManager;
            byte[] result = crypto.SignWithRsa("TEST", cert, RSASignaturePadding.Pkcs1);
            string value = Base64UrlHelpers.Encode(result);
            Assert.IsNotNull(value);
            Assert.AreEqual("MrknKHbOAVu2iuLHMFSk2SK773H1ysxaAjAPcTXYSfH4P2fUfvzP6aIb9MkBknjoE_aBYtTnQ7jOAvyQETvogdeSH7pRDPhCk2aX_8VIQw0bjo_zBZj5yJYVWQDLIu8XvbuzIGEvVaXKz4jJ1nYM6toun4tM74rEHvwa0ferafmqHWOd5puPhlKH1VVK2RPuNOoKNLWBprVBaAQVJVFOdRcd3iR0INBHykxtOsG0pgo0Q2uQBlKP7KQb7Ox8i_sw-M21BuUzdIdGs_oeUYh0B8s-eIGf34JmHRWMwWCnRWzZgY9YuIjRoaWNqlWYb8ASjKOxzvk99x8eFEYKOjgAcA", value);
        }

        [TestMethod]
        [TestCategory("CryptographyTests")]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Internal.Analyzers", "IA5352:DoNotMisuseCryptographicApi", Justification = "Suppressing RoslynAnalyzers: Rule: IA5352 - Do Not Misuse Cryptographic APIs in test only code")]
        public void SignWithNonRsaCertificate_ThrowsException()
        {
            var serviceBundle = TestCommon.CreateDefaultServiceBundle();

            X509Certificate2 cert = CertHelper.GetOrCreateTestCert(KnownTestCertType.ECD);

            var crypto = serviceBundle.PlatformProxy.CryptographyManager;

            MsalClientException ex = AssertException.Throws<MsalClientException>(() =>
            {
                crypto.SignWithRsa("TEST", cert, RSASignaturePadding.Pkcs1);
            });

            Assert.AreEqual(MsalError.CertificateNotRsa, ex.ErrorCode);
            Assert.AreEqual(ex.Message, MsalErrorMessage.CertMustBeRsa(cert.PublicKey.Oid.FriendlyName));
        }
    }
}
