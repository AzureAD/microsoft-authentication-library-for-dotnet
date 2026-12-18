// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;

namespace Microsoft.Identity.Client
{
    /// <summary>
    /// Options for the app token store, an experimental cache for tokens acquired with
    /// <see cref="IConfidentialClientApplication.AcquireTokenForClient(System.Collections.Generic.IEnumerable{string})"/>.
    /// </summary>
    /// <remarks>
    /// <para>The store keeps one access token per exact request (client ID, authority host, tenant, scopes, token type and
    /// binding key, and cache key components). It is bounded by an estimated size, needs no locks on cache hits, sends at
    /// most one token request per key at a time, and refreshes tokens proactively without serialization.</para>
    /// <para>When the store is enabled, <c>AcquireTokenForClient</c> does not use <see cref="IConfidentialClientApplication.AppTokenCache"/>.
    /// Requests fail with <see cref="MsalError.AppTokenStoreIncompatibleConfiguration"/> if app token cache serialization
    /// callbacks are registered. To share tokens between application instances, set <see cref="DistributedStore"/>.</para>
    /// <para>This is an experimental feature; enable it with <c>WithExperimentalFeatures()</c>.</para>
    /// </remarks>
    public sealed class AppTokenStoreOptions
    {
        private long _sizeLimitInBytes = 10 * 1024 * 1024;

        /// <summary>
        /// Approximate upper bound of the memory used by cached tokens. Defaults to 10 MiB.
        /// When the estimated size exceeds the limit, the least recently used tokens are evicted from memory.
        /// Evicting a token from memory never removes it from the <see cref="DistributedStore"/>.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
        public long SizeLimitInBytes
        {
            get => _sizeLimitInBytes;
            set
            {
                if (value <= 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(value), "The size limit must be positive.");
                }

                _sizeLimitInBytes = value;
            }
        }

        /// <summary>
        /// Optional distributed store (L2) shared by application instances. MSAL reads it before any token request,
        /// including proactive refreshes, and writes each new token to it. Defaults to <c>null</c> (memory only).
        /// </summary>
        public IAppTokenDistributedStore DistributedStore { get; set; }
    }
}
