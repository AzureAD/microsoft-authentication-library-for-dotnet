using System;
using Microsoft.Identity.Test.Integration.Infrastructure;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Integration.SeleniumTests
{
    [TestClass]
    public class SeleniumWebUITests
    {
        [TestMethod]
        public void FailureDiagnosticsExcludeCredentialMaterial()
        {
            // Arrange
            var exception = new InvalidOperationException(
                "AADSTS50076: https://login.example/authorize?code=private-code&access_token=private-token; password=private-password; user@example.test");

            // Act
            string diagnostics = SeleniumWebUI.GetExceptionDiagnostics(exception);

            // Assert
            Assert.AreEqual("InvalidOperationException; service codes: AADSTS50076.", diagnostics);
        }

        [TestMethod]
        public void FailureDiagnosticsIncludeSafeStackLocations()
        {
            // Arrange / Act
            string diagnostics;
            try
            {
                throw new InvalidOperationException("private-token");
            }
            catch (InvalidOperationException exception)
            {
                diagnostics = SeleniumWebUI.GetExceptionDiagnostics(exception);
            }

            // Assert
            Assert.Contains(nameof(FailureDiagnosticsIncludeSafeStackLocations), diagnostics);
            Assert.DoesNotContain("private-token", diagnostics);
        }

        [TestMethod]
        public void FailureDiagnosticsIncludeNestedErrorTypesAndCodes()
        {
            // Arrange
            var exception = new AggregateException(
                new InvalidOperationException("private assertion", new ArgumentException("AADSTS65001: private username")));

            // Act
            string diagnostics = SeleniumWebUI.GetExceptionDiagnostics(exception);

            // Assert
            Assert.IsTrue(diagnostics.Contains("AggregateException; service codes: unavailable.", StringComparison.Ordinal));
            Assert.IsTrue(diagnostics.Contains("InvalidOperationException; service codes: unavailable.", StringComparison.Ordinal));
            Assert.IsTrue(diagnostics.Contains("ArgumentException; service codes: AADSTS65001.", StringComparison.Ordinal));
            Assert.IsFalse(diagnostics.Contains("private", StringComparison.Ordinal));
        }
    }
}