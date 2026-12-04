// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Identity.Client.Extensibility
{
    /// <summary>
    /// An attempt-scoped lease binding a public certificate, exact JOSE algorithm and signing operation
    /// to one immutable key version. MSAL owns the assertion; the provider owns key access.
    /// </summary>
    /// <remarks>
    /// Return a fresh lease from every resolution. Ownership of the lease transfers to MSAL, which
    /// disposes it after signing (including failure or cancellation), before sending the HTTP request.
    /// Application-owned providers, keys and certificates must not be disposed by the release callback.
    /// </remarks>
    public sealed class ClientAssertionSigningCredential : IDisposable
    {
        internal const int MaximumCertificateBytes = 65536;
        internal const int MaximumSignatureBytes = 65536;
        private readonly byte[] _certificate;
        private readonly Func<byte[], CancellationToken, Task<byte[]>> _signAsync;
        private Action _release;
        private int _disposed;

        /// <summary>Creates a bound signing lease without exporting or attaching a private key.</summary>
        /// <param name="algorithm">Exact case-sensitive asymmetric JOSE identifier selected by provider policy.</param>
        /// <param name="certificate">Validated leaf X.509 certificate DER, copied defensively. Maximum 64 KiB.</param>
        /// <param name="credentialVersion">Opaque non-sensitive identity for this certificate/key version.</param>
        /// <param name="signAsync">
        /// Signs the supplied complete JWS input, without modifying or retaining it. Returns binary JOSE
        /// signature bytes, not a JWT. Must use the bound key version, honor cancellation where possible,
        /// and not retry using another key or algorithm. Maximum signature size is 64 KiB.
        /// </param>
        /// <param name="release">Optional release of integration-owned attempt resources. Must not throw.</param>
        public ClientAssertionSigningCredential(
            string algorithm,
            byte[] certificate,
            string credentialVersion,
            Func<byte[], CancellationToken, Task<byte[]>> signAsync,
            Action release = null)
        {
            if (string.IsNullOrWhiteSpace(algorithm) || algorithm.Length > 128 ||
                string.Equals(algorithm, "none", StringComparison.OrdinalIgnoreCase) ||
                algorithm.StartsWith("HS", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("An exact asymmetric JOSE algorithm is required.", nameof(algorithm));
            }
            foreach (char character in algorithm)
            {
                if (character < 33 || character > 126)
                {
                    throw new ArgumentException("The JOSE identifier must contain printable ASCII only.", nameof(algorithm));
                }
            }
            if (certificate is null)
            {
                throw new ArgumentNullException(nameof(certificate));
            }
            if (certificate.Length == 0 || certificate.Length > MaximumCertificateBytes)
            {
                throw new ArgumentException("The certificate exceeds the signing profile bounds.", nameof(certificate));
            }
            if (string.IsNullOrWhiteSpace(credentialVersion) || credentialVersion.Length > 1024)
            {
                throw new ArgumentException("A bounded credential version is required.", nameof(credentialVersion));
            }

            Algorithm = algorithm;
            CredentialVersion = credentialVersion;
            _certificate = (byte[])certificate.Clone();
            _signAsync = signAsync ?? throw new ArgumentNullException(nameof(signAsync));
            _release = release;
        }

        /// <summary>Gets the exact case-sensitive JOSE algorithm bound to the signing key.</summary>
        public string Algorithm { get; }

        /// <summary>Gets a defensive copy of the validated leaf certificate DER.</summary>
        public byte[] Certificate => (byte[])_certificate.Clone();

        /// <summary>Gets the opaque version identity. MSAL neither logs it nor partitions bearer tokens by it.</summary>
        public string CredentialVersion { get; }

        internal async Task<byte[]> SignAsync(byte[] input, CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                throw new ObjectDisposedException(nameof(ClientAssertionSigningCredential));
            }
            cancellationToken.ThrowIfCancellationRequested();
            byte[] expected = (byte[])input.Clone();
            byte[] signature = await _signAsync(input, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            for (int index = 0; index < input.Length; index++)
            {
                if (input[index] != expected[index])
                {
                    throw new InvalidOperationException("The provider modified the JWS signing input.");
                }
            }
            if (signature is null || signature.Length == 0 || signature.Length > MaximumSignatureBytes)
            {
                throw new InvalidOperationException("The provider returned an empty or oversized signature.");
            }
            return (byte[])signature.Clone();
        }

        /// <summary>
        /// Releases integration-owned attempt resources once. Never call this while signing is in flight.
        /// MSAL awaits uninterruptible signing calls before releasing the lease.
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Exchange(ref _release, null)?.Invoke();
            }
        }
    }
}
