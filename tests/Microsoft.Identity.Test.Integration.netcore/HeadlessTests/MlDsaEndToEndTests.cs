// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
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
                foreach (string target in new[] { "net10.0", "net8.0", "net462", "net472" })
                {
                    yield return new object[] { target, Environment.GetEnvironmentVariable("MSAL_MLDSA_E2E_ALGORITHM") ?? "UNCONFIGURED" };
                }
            }
        }

        [TestMethod]
        [DynamicData(nameof(Cases))]
        public void RegisteredCertificateObtainsRealTokenThenUsesCache(string target, string algorithm)
        {
            // No generated credential, injected provider or synthetic transport belongs in this category.
            string configuration = MlDsaProcess.Required("MSAL_MLDSA_LIVE_CONFIG");
            using (JsonDocument config = JsonDocument.Parse(File.ReadAllText(configuration)))
            {
                Assert.AreEqual(algorithm, config.RootElement.GetProperty("Algorithm").GetString());
            }
            string reportPath = Path.Combine(MlDsaProcess.Work, "results", target + "-live.json");
            int exit = MlDsaProcess.Consumer(MlDsaProcess.ConsumerDirectory, target,
                new[] { "live", configuration, reportPath });
            Assert.IsTrue(File.Exists(reportPath), "The real E2E probe must produce its boundary report.");
            TestContext.AddResultFile(reportPath);
            TestContext.AddResultFile(Path.Combine(MlDsaProcess.Work, "results", "package-evidence.json"));
            TestContext.AddResultFile(Path.Combine(MlDsaProcess.Work, "results", "platform.json"));
            using (JsonDocument report = JsonDocument.Parse(File.ReadAllText(reportPath)))
            {
                Assert.AreEqual(0, exit, "Real E2E failed or was blocked; see the attached safe boundary report.");
                foreach (string field in new[] { "load", "access", "assertionVerification", "liveEsts", "cache" })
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
