// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Security.Cryptography;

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
        /// Gets or sets the minimum binding strength the managed identity host must be able to
        /// produce. This is a <b>floor assertion</b>, not a downgrade selector: MSAL
        /// always uses the host's maximum binding strength, and the request fails when the host
        /// cannot meet this floor.
        /// </summary>
        /// <value>
        /// The minimum required <see cref="MtlsBindingStrength"/>. The default is
        /// <see cref="MtlsBindingStrength.None"/>, which imposes no floor and behaves identically
        /// to the parameterless mTLS PoP request. When set to a value greater than
        /// <see cref="MtlsBindingStrength.None"/>, the request fails with
        /// <see cref="MsalError.MinStrengthNotMet"/> if the host's maximum binding strength is
        /// lower than this value. Bearer federated assertions support only <see cref="MtlsBindingStrength.None"/>.
        /// </value>
        public MtlsBindingStrength MinStrength { get; set; } = MtlsBindingStrength.None;

        /// <summary>
        /// The caller-supplied binding key, or <see langword="null"/> to let MSAL manage the key
        /// when exchanging a bearer federated assertion.
        /// </summary>
        public MtlsPopKey BindingKey { get; private set; }

        /// <summary>
        /// Use a caller-owned signing key for a bearer federated assertion. MSAL selects the proof
        /// algorithm from the key and creates and renews the binding certificate.
        /// </summary>
        /// <param name="key">
        /// An <see cref="RSA"/> or <see cref="ECDsa"/> private key. Reuse the same key instance
        /// for cache hits and supply a new instance when rotating the key. MSAL does not dispose it.
        /// </param>
        public static PoPOptions FromKey(AsymmetricAlgorithm key) => new PoPOptions { BindingKey = new MtlsPopKey(key) };
    }
}
