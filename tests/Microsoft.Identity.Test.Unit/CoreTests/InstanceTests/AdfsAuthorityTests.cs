// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using Microsoft.Identity.Client;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Unit.CoreTests.InstanceTests
{
    [TestClass]
    public class AdfsAuthorityTests
    {
        [TestMethod]
        [DataRow("https://someAdfs.com/a dfs/")]
        [DataRow("http://someAdfs.com/adfs/")]
        public void MalformedAuthority_ThrowsException(string malformedAuthority)
        {
            Assert.Throws<ArgumentException>(() =>
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithAdfsAuthority(malformedAuthority)
                    .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                    .Build());

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var app = ConfidentialClientApplicationBuilder
                .Create(TestConstants.ClientId)
                .WithClientSecret(TestConstants.ClientSecret)
#pragma warning restore CS0618
                .Build();

#pragma warning disable CS0618 // Test obsolete request-level authority override behavior
            Assert.Throws<ArgumentException>(() =>
                app.AcquireTokenByAuthorizationCode(TestConstants.s_scope, "code")
                   .WithAdfsAuthority(malformedAuthority));
#pragma warning restore CS0618
        }
    }
}
