// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Internal.Broker;
using Microsoft.Identity.Client.Platforms.iOS;
using Microsoft.Identity.Client.Utils;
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
            // Prompt loses its value when MSTest serializes data rows; resolve it inside the test.
            yield return new object[] { nameof(Prompt.NotSpecified), "select_account", false };
            yield return new object[] { nameof(Prompt.SelectAccount), "select_account", false };
            yield return new object[] { nameof(Prompt.NoPrompt), "select_account", true };
            yield return new object[] { nameof(Prompt.ForceLogin), "login", true };
            yield return new object[] { nameof(Prompt.Consent), "consent", true };
            yield return new object[] { nameof(Prompt.Create), "create", true };
        }

        [TestMethod]
        [DynamicData(nameof(GetPromptCases))]
        public void AddAccountAndPromptParameters_LoginHintOnly_HonorsPrompt(
            string promptName, string expectedPrompt, bool expectLoginHint)
        {
            // Arrange
            Prompt prompt = ResolvePrompt(promptName);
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
            string promptName, string expectedPrompt, bool expectLoginHint)
        {
            // Arrange
            Prompt prompt = ResolvePrompt(promptName);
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

        [TestMethod]
        public void AddAccountAndPromptParameters_NoPrompt_SerializesLoginHint()
        {
            // Arrange
            var payload = new Dictionary<string, string>();
            const string LoginHint = "user+tag@example.com";

            // Act
            iOSBrokerRequestHelper.AddAccountAndPromptParameters(payload, null, LoginHint, Prompt.NoPrompt);
            string query = payload.ToQueryParameter();
            var queryParameters = CoreHelpers.ParseKeyValueList(
                query, '&', urlDecode: true, lowercaseKeys: false, requestContext: null);

            // Assert
            Assert.AreEqual(LoginHint, queryParameters["login_hint"]);
        }

        private static Prompt ResolvePrompt(string promptName)
        {
            return promptName switch
            {
                nameof(Prompt.NotSpecified) => Prompt.NotSpecified,
                nameof(Prompt.SelectAccount) => Prompt.SelectAccount,
                nameof(Prompt.NoPrompt) => Prompt.NoPrompt,
                nameof(Prompt.ForceLogin) => Prompt.ForceLogin,
                nameof(Prompt.Consent) => Prompt.Consent,
                nameof(Prompt.Create) => Prompt.Create,
                _ => throw new ArgumentOutOfRangeException(nameof(promptName))
            };
        }
    }
}
