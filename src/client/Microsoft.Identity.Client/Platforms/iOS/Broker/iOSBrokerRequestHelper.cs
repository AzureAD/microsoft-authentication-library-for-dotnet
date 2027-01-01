// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Generic;
using Microsoft.Identity.Client.Internal.Broker;

namespace Microsoft.Identity.Client.Platforms.iOS
{
    internal static class iOSBrokerRequestHelper
    {
        internal static void AddAccountAndPromptParameters(
            IDictionary<string, string> brokerRequest,
            IAccount account,
            string loginHint,
            Prompt prompt)
        {
            brokerRequest.Add(BrokerParameter.Username, account?.Username ?? string.Empty);
            // The iOS broker skips account selection when a login hint is present, even with
            // prompt=select_account. Omit the hint for explicit or default account selection.
            if (prompt != Prompt.NotSpecified &&
                prompt != Prompt.SelectAccount &&
                !string.IsNullOrWhiteSpace(loginHint))
            {
                brokerRequest.Add(BrokerParameter.LoginHint, loginHint);
            }

            if (prompt == Prompt.NoPrompt || prompt == Prompt.NotSpecified)
            {
                brokerRequest.Add(BrokerParameter.Prompt, Prompt.SelectAccount.PromptValue);
            }
            else
            {
                brokerRequest.Add(BrokerParameter.Prompt, prompt.PromptValue);
            }
        }
    }
}
