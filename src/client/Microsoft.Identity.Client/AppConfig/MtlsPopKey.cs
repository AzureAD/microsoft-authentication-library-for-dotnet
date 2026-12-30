// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Security.Cryptography;

namespace Microsoft.Identity.Client.AppConfig
{
    /// <summary>
    /// A caller-owned key used to bind an access token to an MSAL-generated mTLS certificate.
    /// </summary>
    public sealed class MtlsPopKey
    {
        internal MtlsPopKey(AsymmetricAlgorithm key)
        {
            if (key is null)
            {
                throw new ArgumentNullException(nameof(key));
            }

            if (key is not RSA && key is not ECDsa)
            {
                throw new NotSupportedException("An RSA or ECDSA signing key is required for mTLS token binding.");
            }

            AsymmetricKey = key;
        }

        /// <summary>The RSA or ECDSA key supplied to <see cref="PoPOptions.FromKey"/>.</summary>
        public AsymmetricAlgorithm AsymmetricKey { get; }
    }
}
