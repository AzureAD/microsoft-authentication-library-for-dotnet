// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Text;

namespace Microsoft.Identity.Client.KeyAttestation.Attestation
{
    /// <summary>
    /// High-level outcome categories returned by <see cref="AttestationClient.AttestAsync"/>.
    /// </summary>
    internal enum AttestationStatus
    {
        /// <summary>Everything succeeded; <see cref="AttestationResult.Jwt"/> is populated.</summary>
        Success = 0,

        /// <summary>The SDK reported an attestation error code.</summary>
        NativeError = 1,

        /// <summary>The SDK returned an empty token.</summary>
        TokenEmpty = 2,

        /// <summary>The attestation provider was not initialized.</summary>
        NotInitialized = 3,

        /// <summary>Any managed exception thrown while attempting the call.</summary>
        Exception = 4
    }
}
