// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

#if NET10_0_OR_GREATER && !ANDROID && !IOS
using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
#endif

namespace Microsoft.Identity.Client.AppConfig
{
    /// <summary>
    /// Options that control mTLS Proof-of-Possession (PoP) token acquisition. This type is the
    /// extensibility point for PoP-related knobs so future settings can be added without growing
    /// the builder surface.
    /// </summary>
    /// <remarks>
    /// This type is shared by managed identity and confidential client mTLS Proof-of-Possession
    /// scenarios.
    /// </remarks>
    public class PoPOptions
    {
        /// <summary>
        /// Gets or sets the minimum binding strength the host must be able to produce for the
        /// request to succeed. This is a <b>floor assertion</b>, not a downgrade selector: MSAL
        /// always uses the host's maximum binding strength, and the request fails when the host
        /// cannot meet this floor.
        /// </summary>
        /// <value>
        /// The minimum required <see cref="MtlsBindingStrength"/>. The default is
        /// <see cref="MtlsBindingStrength.None"/>, which imposes no floor and behaves identically
        /// to the parameterless mTLS PoP request. When set to a value greater than
        /// <see cref="MtlsBindingStrength.None"/>, the request fails with
        /// <see cref="MsalError.MinStrengthNotMet"/> if the host's maximum binding strength is
        /// lower than this value.
        /// </value>
        public MtlsBindingStrength MinStrength { get; set; } = MtlsBindingStrength.None;

#if NET10_0_OR_GREATER && !ANDROID && !IOS
        /// <summary>Caller-owned signing certificate for a bearer federated assertion. The caller controls renewal.</summary>
        public X509Certificate2 BindingCertificate { get; set; }

        /// <summary>JOSE algorithm for an MSAL-generated binding key: RS256 (default), ES256, ES384,
        /// ES512, or ML-DSA-44/65/87. Issuer and TLS support are independent.</summary>
        public string ManagedKeyAlgorithm { get; set; }

        internal IDisposable BindingKey { get; private set; }
        internal bool HasFicBindingOptions => BindingCertificate != null || BindingKey != null || ManagedKeyAlgorithm != null;

        /// <summary>Wrap a caller-owned RSA key in a renewable client certificate.</summary>
        public static PoPOptions FromKey(RSA key) => new PoPOptions { BindingKey = key ?? throw new ArgumentNullException(nameof(key)) };

        /// <summary>Wrap a caller-owned ECDSA key in a renewable client certificate.</summary>
        public static PoPOptions FromKey(ECDsa key) => new PoPOptions { BindingKey = key ?? throw new ArgumentNullException(nameof(key)) };

#pragma warning disable SYSLIB5006 // Experimental .NET ML-DSA API.
        /// <summary>Wrap a caller-owned ML-DSA key in a renewable client certificate.</summary>
        public static PoPOptions FromKey(MLDsa key) => new PoPOptions { BindingKey = key ?? throw new ArgumentNullException(nameof(key)) };
#pragma warning restore SYSLIB5006
#endif
    }
}
