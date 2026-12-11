// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Integration.HeadlessTests
{
    [TestClass]
    [TestCategory("MlDsaE2E")]
    [DoNotParallelize]
    public class MlDsaEndToEndTests
    {
        public TestContext TestContext { get; set; }
        public static IEnumerable<object[]> Cases
        {
            get
            {
                string path = Environment.GetEnvironmentVariable("MSAL_MLDSA_LIVE_CONFIG");
                if (string.IsNullOrEmpty(path))
                {
                    yield return new object[] { "net10.0", "UNCONFIGURED", "UNCONFIGURED" };
                    yield break;
                }
                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
                JsonElement[] credentials = document.RootElement.ValueKind == JsonValueKind.Array
                    ? document.RootElement.EnumerateArray().ToArray() : new[] { document.RootElement };
                var identifiers = new HashSet<string>(StringComparer.Ordinal);
                foreach (JsonElement credential in credentials)
                {
                    string id = credential.GetProperty("CredentialId").GetString();
                    if (id is null || !Regex.IsMatch(id, @"\A[A-Za-z0-9_.-]{1,128}\z") || !identifiers.Add(id))
                    { throw new ArgumentException("Live credentials require unique, filename-safe identifiers."); }
                }
                if (credentials.Length == 0) { throw new ArgumentException("At least one live credential is required."); }
                foreach (string target in new[] { "net10.0", "net8.0", "net462", "net472" })
                {
                    foreach (JsonElement credential in credentials)
                    {
                        yield return new object[] { target, credential.GetProperty("Algorithm").GetString(),
                            credential.GetProperty("CredentialId").GetString() };
                    }
                }
            }
        }

        [TestMethod]
        [DynamicData(nameof(Cases))]
        public void RegisteredCertificateObtainsRealTokenThenUsesCache(string target, string algorithm, string credentialId)
        {
            // This adapter propagates per-row IgnoreMessage to later enabled P-256 rows.
            if (algorithm == "ES384" || algorithm == "ML-DSA-87")
            {
                Assert.Inconclusive("Live case explicitly disabled pending ESTS algorithm acceptance and reliable test-slice routing. Native signing regression coverage remains enabled.");
            }
            // No generated credential, injected provider or synthetic transport belongs in this category.
            string configuration = MlDsaProcess.Required("MSAL_MLDSA_LIVE_CONFIG");
            string reportPath = Path.Combine(MlDsaProcess.Work, "results", target + "-" + credentialId + "-live.json");
            int exit = MlDsaProcess.Consumer(MlDsaProcess.ConsumerDirectory, target,
                new[] { "live", configuration, reportPath, credentialId });
            Assert.IsTrue(File.Exists(reportPath), "The real E2E probe must produce its boundary report.");
            TestContext.AddResultFile(reportPath);
            TestContext.AddResultFile(Path.Combine(MlDsaProcess.Work, "results", "package-evidence.json"));
            TestContext.AddResultFile(Path.Combine(MlDsaProcess.Work, "results", "platform.json"));
            using (JsonDocument report = JsonDocument.Parse(File.ReadAllText(reportPath)))
            {
                Assert.AreEqual(0, exit, "Real E2E failed or was blocked; see the attached safe boundary report.");
                Assert.AreEqual(algorithm, report.RootElement.GetProperty("algorithm").GetString());
                foreach (string field in new[] { "load", "access", "assertionVerification", "liveEsts", "cache", "resultCertificate" })
                {
                    Assert.AreEqual("PASS", report.RootElement.GetProperty(field).GetString(), field);
                }
                Assert.IsGreaterThanOrEqualTo(1, report.RootElement.GetProperty("tokenExchanges").GetInt32());
                Assert.AreEqual("Native", report.RootElement.GetProperty("backend").GetString());
                Assert.AreEqual("PASS", report.RootElement.GetProperty("nativeSigning").GetString());
            }
        }
    }
}
