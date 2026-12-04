// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Extensibility;

namespace KeySigning.ExternalProvider
{
    /// <summary>
    /// Independently compiled ES256 provider referencing only the packed MSAL core, not KeySigning.
    /// Application owns the immutable key and certificate and keeps them alive through all requests.
    /// </summary>
    public static class ExternalEcdsaProvider
    {
        /// <summary>Creates a real, serialized P-256 signer using the frozen core contract.</summary>
        public static Func<AssertionRequestOptions, Task<ClientAssertionSigningCredential>> Create(
            X509Certificate2 certificate, ECDsa key)
        {
            if (certificate is null)
            { throw new ArgumentNullException(nameof(certificate)); }
            if (key is null)
            { throw new ArgumentNullException(nameof(key)); }
            byte[] der = certificate.RawData;
            using (ECDsa publicKey = certificate.GetECDsaPublicKey())
            {
                var parameters = new AsnReader(certificate.PublicKey.EncodedParameters.RawData, AsnEncodingRules.DER);
                string oid = parameters.ReadObjectIdentifier();
                parameters.ThrowIfNotEmpty();
                byte[] challenge = new byte[32];
                using (RandomNumberGenerator random = RandomNumberGenerator.Create())
                { random.GetBytes(challenge); }
                if (publicKey is null || !string.Equals(oid, "1.2.840.10045.3.1.7", StringComparison.Ordinal) ||
                    !publicKey.VerifyData(challenge, key.SignData(challenge, HashAlgorithmName.SHA256), HashAlgorithmName.SHA256))
                {
                    throw new CryptographicException("An ES256 certificate and matching P-256 key are required.");
                }
            }
            var gate = new SemaphoreSlim(1, 1);
            return async request =>
            {
                await gate.WaitAsync(request.CancellationToken).ConfigureAwait(false);
                try
                {
                    return new ClientAssertionSigningCredential("ES256", der, "independent-ec-version-1", (input, token) =>
                    {
                        token.ThrowIfCancellationRequested();
                        byte[] signature = key.SignData(input, HashAlgorithmName.SHA256);
                        token.ThrowIfCancellationRequested();
                        if (signature.Length != 64)
                        { throw new CryptographicException("A JOSE P-256 signature is required."); }
                        return Task.FromResult(signature);
                    }, () => gate.Release());
                }
                catch
                {
                    gate.Release();
                    throw;
                }
            };
        }
    }
}
