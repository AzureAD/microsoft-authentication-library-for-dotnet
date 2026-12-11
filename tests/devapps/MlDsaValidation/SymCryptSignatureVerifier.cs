// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
#if !NET462
using Microsoft.IdentityModel.SymCrypt;
#endif

internal static class SymCryptSignatureVerifier
{
    internal static bool Verify(X509Certificate2 certificate, byte[] input, byte[] signature)
    {
#if NET462
#pragma warning disable SYSLIB5006
        using (MLDsa key = certificate.GetMLDsaPublicKey())
        {
            return key is not null && key.VerifyData(input, signature);
        }
#pragma warning restore SYSLIB5006
#else
        SymCryptSignatureAlgorithm algorithm = certificate.PublicKey.Oid.Value switch
        {
            "2.16.840.1.101.3.4.3.17" => SymCryptSignatureAlgorithm.MlDsa44,
            "2.16.840.1.101.3.4.3.18" => SymCryptSignatureAlgorithm.MlDsa65,
            "2.16.840.1.101.3.4.3.19" => SymCryptSignatureAlgorithm.MlDsa87,
            _ => throw new CryptographicException("Unsupported ML-DSA public key.")
        };
        using (SymCryptSigningKey key = SymCryptSigningKey.ImportPublicKey(algorithm, certificate.GetPublicKey()))
        {
            return key.VerifyData(input, signature);
        }
#endif
    }
}
