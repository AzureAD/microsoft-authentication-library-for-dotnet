// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Identity.Client.Internal;

namespace Microsoft.Identity.Client.PlatformsCommon.Shared
{
#pragma warning disable SYSLIB5006 // CompositeMLDsa is experimental in the BCL, but is not exposed by MSAL.
    internal static class CompositeMlDsaCertificateSigner
    {
        internal static byte[] SignCertificate(string message, X509Certificate2 certificate, string algorithm)
        {
            if (certificate is null)
            {
                throw new ArgumentNullException(nameof(certificate));
            }

            try
            {
                // Windows can lend us a raw NCrypt handle owned by the certificate context.
                // GC.KeepAlive alone cannot prevent the caller from disposing that context mid-signature.
                using (var lease = DesktopOsHelper.IsWindows() ? new X509Certificate2(certificate) : null)
                {
                    X509Certificate2 signingCertificate = lease ?? certificate;
                    ClientAssertionSigningProfile profile = ClientAssertionSigningProfile.Resolve(signingCertificate, false);
                    if (!profile.IsComposite || !string.Equals(profile.Algorithm, algorithm, StringComparison.Ordinal))
                    {
                        throw new MsalException(MsalError.InternalError,
                            "MSAL selected an inconsistent signing algorithm for the composite client assertion.");
                    }
                    if (!signingCertificate.HasPrivateKey)
                    {
                        throw new MsalClientException(MsalError.CertWithoutPrivateKey,
                            "The composite certificate must have an associated private key.");
                    }

                    // Sign the full JWS input with an empty context. The native provider owns the combiner.
                    byte[] data = Encoding.UTF8.GetBytes(message);
                    byte[] signature;
                    if (lease is not null)
                    {
                        signature = WindowsCompositeCertificateSigner.Sign(lease, data);
                    }
                    else
                    {
                        using (CompositeMLDsa key = certificate.GetCompositeMLDsaPrivateKey())
                        {
                            if (key is null)
                            {
                                throw new MsalClientException(MsalError.CertWithoutPrivateKey,
                                    "The composite certificate private key is not accessible.");
                            }
                            signature = key.SignData(data);
                        }
                    }

                    // A certificate's native key association can be changed independently of its public key.
                    // Verify both components before any assertion is sent, without exporting private material.
                    using (CompositeMLDsa verifier = signingCertificate.GetCompositeMLDsaPublicKey())
                    {
                        if (verifier is null || !verifier.VerifyData(data, signature))
                        {
                            throw new MsalClientException(MsalError.InvalidClientAssertion,
                                "The composite private key signature does not match the certificate public key.");
                        }
                    }
                    return signature;
                }
            }
            catch (ObjectDisposedException ex)
            {
                throw new MsalClientException(MsalError.InvalidClientAssertion,
                    "Keep the certificate alive while MSAL requests can use it.", ex);
            }
            catch (NotSupportedException ex)
            {
                throw new MsalClientException(MsalError.PlatformNotSupported,
                    "The runtime/provider does not support composite certificate signing. Windows requires a composite-capable CNG provider.", ex);
            }
            catch (CryptographicException ex)
            {
                throw new MsalClientException(MsalError.CryptographicError, MsalErrorMessage.CryptographicError, ex);
            }
        }
    }
#pragma warning restore SYSLIB5006
}
