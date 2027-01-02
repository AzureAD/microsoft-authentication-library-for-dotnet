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
        /// <summary>
        /// Use a caller-owned signing key. MSAL determines the proof algorithm from the key and
        /// creates and renews the binding certificate without taking ownership of the key.
        /// </summary>
        /// <param name="key">
        /// An <see cref="RSA"/> or <see cref="ECDsa"/> private key. Reuse the same key instance
        /// for cache hits and supply a new instance when rotating the key.
        /// </param>
        /// <remarks>
        /// <para>
        /// RSA keys produce RS256 proofs. ECDSA keys produce ES256, ES384 or ES512 proofs based on the
        /// curve size; at the time of writing, some Microsoft Entra ID deployments reject ECDSA proofs
        /// (AADSTS90023), so prefer RSA keys.
        /// </para>
        /// <para>
        /// On Windows, Schannel can only use a persisted CNG key for TLS client authentication.
        /// Ephemeral keys such as those returned by <c>RSA.Create()</c> or <c>ECDsa.Create()</c> are
        /// rejected with <see cref="MsalError.InvalidCredentialMaterial"/>. Create the key with
        /// <c>CngKey.Create</c> and a key name, then wrap it in <c>RSACng</c> or <c>ECDsaCng</c>.
        /// The caller owns the key's lifetime, including deleting it.
        /// </para>
        /// </remarks>
        /// <exception cref="ArgumentNullException">The key is null.</exception>
        /// <exception cref="NotSupportedException">The key is neither RSA nor ECDSA.</exception>
        public MtlsPopKey(AsymmetricAlgorithm key)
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

        /// <summary>The RSA or ECDSA signing key supplied by the caller.</summary>
        public AsymmetricAlgorithm AsymmetricKey { get; }
    }
}
