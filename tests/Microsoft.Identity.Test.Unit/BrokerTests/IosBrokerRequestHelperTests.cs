// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Generic;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Internal.Broker;
using Microsoft.Identity.Client.Platforms.iOS;
using Microsoft.Identity.Test.Common;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;

namespace Microsoft.Identity.Test.Unit.BrokerTests
{
    [TestClass]
    [TestCategory(TestCategories.Broker)]
    public class IosBrokerRequestHelperTests
    {
        public static IEnumerable<object[]> GetPromptCases()
        {
            yield return new object[] { Prompt.NotSpecified, "select_account", false };
            yield return new object[] { Prompt.SelectAccount, "select_account", false };
            yield return new object[] { Prompt.NoPrompt, "select_account", true };
            yield return new object[] { Prompt.ForceLogin, "login", true };
            yield return new object[] { Prompt.Consent, "consent", true };
            yield return new object[] { Prompt.Create, "create", true };
        }

        [TestMethod]
        [DynamicData(nameof(GetPromptCases))]
        public void AddAccountAndPromptParameters_LoginHintOnly_HonorsPrompt(
            Prompt prompt, string expectedPrompt, bool expectLoginHint)
        {
            // Arrange
            var payload = new Dictionary<string, string>();
            const string LoginHint = "hint@example.com";

            // Act
            iOSBrokerRequestHelper.AddAccountAndPromptParameters(payload, null, LoginHint, prompt);

            // Assert
            Assert.AreEqual(string.Empty, payload[BrokerParameter.Username]);
            Assert.AreEqual(expectedPrompt, payload[BrokerParameter.Prompt]);
            Assert.AreEqual(expectLoginHint, payload.ContainsKey(BrokerParameter.LoginHint));
            if (expectLoginHint)
            {
                Assert.AreEqual(LoginHint, payload[BrokerParameter.LoginHint]);
            }
        }

        [TestMethod]
        [DynamicData(nameof(GetPromptCases))]
        public void AddAccountAndPromptParameters_WithAccount_PreservesUsername(
            Prompt prompt, string expectedPrompt, bool expectLoginHint)
        {
            // Arrange
            var payload = new Dictionary<string, string>();
            var account = Substitute.For<IAccount>();
            account.Username.Returns("account@example.com");
            const string LoginHint = "different@example.com";

            // Act
            iOSBrokerRequestHelper.AddAccountAndPromptParameters(payload, account, LoginHint, prompt);

            // Assert
            Assert.AreEqual(account.Username, payload[BrokerParameter.Username]);
            Assert.AreEqual(expectedPrompt, payload[BrokerParameter.Prompt]);
            Assert.AreEqual(expectLoginHint, payload.ContainsKey(BrokerParameter.LoginHint));
            if (expectLoginHint)
            {
                Assert.AreEqual(LoginHint, payload[BrokerParameter.LoginHint]);
            }
        }

        [TestMethod]
        [DataRow(null)]
        [DataRow("")]
        [DataRow("   ")]
        public void AddAccountAndPromptParameters_BlankLoginHint_IsOmitted(string loginHint)
        {
            // Arrange
            var payload = new Dictionary<string, string>();

            // Act
            iOSBrokerRequestHelper.AddAccountAndPromptParameters(payload, null, loginHint, Prompt.NoPrompt);

            // Assert
            Assert.IsFalse(payload.ContainsKey(BrokerParameter.LoginHint));
            Assert.AreEqual("select_account", payload[BrokerParameter.Prompt]);
        }
    }
}
