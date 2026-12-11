// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
#if !NET462 && !ANDROID && !IOS
using Microsoft.IdentityModel.SymCrypt;
#endif

namespace Microsoft.Identity.Client.PlatformsCommon.Shared
{
#pragma warning disable SYSLIB5006 // Keep the BCL backport's experimental APIs internal.
    // Provider export and error translation stay in MSAL; native key operations belong to Wilson.
    internal static class SymCryptMlDsa
    {
        internal static byte[] Sign(MLDsa key, byte[] certificatePublicKey, byte[] data)
        {
#if NET462
            throw new NotSupportedException("SymCrypt fallback is not supported by the net462 MSAL target.");
#elif ANDROID || IOS
            throw new NotSupportedException("SymCrypt fallback is not supported by this MSAL target.");
#else
            string stage = "export";
            try
            {
#if !NETSTANDARD2_0
                if (key is MLDsaCng cng)
                {
                    using (CngKey providerKey = cng.GetKey())
                    {
                        if ((providerKey.ExportPolicy & (CngExportPolicies.AllowExport | CngExportPolicies.AllowPlaintextExport)) == 0)
                        {
                            throw new CryptographicException("The ML-DSA provider cannot sign and its private key is not exportable.");
                        }
                    }
                }
#endif
                stage = "key_import";
                SymCryptSignatureAlgorithm algorithm = key.Algorithm.Name switch
                {
                    "ML-DSA-44" => SymCryptSignatureAlgorithm.MlDsa44,
                    "ML-DSA-65" => SymCryptSignatureAlgorithm.MlDsa65,
                    "ML-DSA-87" => SymCryptSignatureAlgorithm.MlDsa87,
                    _ => throw new ArgumentException("Unsupported ML-DSA parameter set.", nameof(key))
                };

                // Check native availability with public material before asking the provider for private bytes.
                using (SymCryptSigningKey probe = SymCryptSigningKey.ImportPublicKey(algorithm, certificatePublicKey))
                {
                }

                SymCryptSigningKey imported;
                byte[] privateKey = new byte[key.Algorithm.PrivateKeySizeInBytes];
                GCHandle pin = GCHandle.Alloc(privateKey, GCHandleType.Pinned);
                try
                {
                    stage = "export";
                    key.ExportMLDsaPrivateKey(privateKey.AsSpan());
                    stage = "key_import";
                    imported = SymCryptSigningKey.ImportPrivateKey(algorithm, privateKey);
                }
                finally
                {
#if NET8_0_OR_GREATER
                    CryptographicOperations.ZeroMemory(privateKey);
#else
                    Array.Clear(privateKey, 0, privateKey.Length);
#endif
                    pin.Free();
                }

                using (imported)
                {
                    if (!imported.ExportPublicKey().SequenceEqual(certificatePublicKey))
                    {
                        throw new CryptographicException("The imported ML-DSA private key does not match the certificate's public key.");
                    }
                    stage = "signing";
                    return imported.SignData(data);
                }
            }
            catch (SymCryptException exception)
            {
                throw MapFailure(exception);
            }
            catch (Exception exception) when (exception is not MsalClientException)
            {
                string code = "mldsa_symcrypt_" + stage;
                throw new MsalClientException(code, DescribeFailure(code), exception);
            }
#endif
        }

#if !NET462 && !ANDROID && !IOS
        internal static MsalClientException MapFailure(SymCryptException exception)
        {
            string code = exception.Stage switch
            {
                SymCryptFailureStage.Platform => "mldsa_symcrypt_platform",
                SymCryptFailureStage.Architecture => "mldsa_symcrypt_architecture",
                SymCryptFailureStage.AssetMissing => "mldsa_symcrypt_asset_missing",
                SymCryptFailureStage.NativeLoad => "mldsa_symcrypt_native_load",
                SymCryptFailureStage.Abi => "mldsa_symcrypt_abi",
                SymCryptFailureStage.KeyImport or SymCryptFailureStage.PublicKeyExport => "mldsa_symcrypt_key_import",
                SymCryptFailureStage.Signing => "mldsa_symcrypt_signing",
                _ => "mldsa_symcrypt_unknown"
            };
            return new MsalClientException(code, DescribeFailure(code), exception);
        }
#endif

        internal static uint NativeError(Exception failure)
        {
#if !NET462 && !ANDROID && !IOS
            return (failure?.InnerException as SymCryptException)?.NativeErrorCode ?? 0;
#else
            return 0;
#endif
        }

        internal static int OsError(Exception failure)
        {
#if !NET462 && !ANDROID && !IOS
            return (failure?.InnerException as SymCryptException)?.OsErrorCode ??
                (failure?.InnerException as System.ComponentModel.Win32Exception)?.NativeErrorCode ?? 0;
#else
            return 0;
#endif
        }

        internal static int CauseHResult(Exception failure)
        {
#if !NET462 && !ANDROID && !IOS
            if (failure?.InnerException is SymCryptException typed)
                return typed.InnerException?.HResult ?? typed.HResult;
#endif
            return failure?.InnerException?.HResult ?? failure?.HResult ?? 0;
        }

        internal static string DescribeFailure(string errorCode) => errorCode switch
        {
            "mldsa_symcrypt_platform" => "SymCrypt does not support this operating system; packaged assets target Windows and glibc Linux.",
            "mldsa_symcrypt_architecture" => "SymCrypt has no packaged asset for this process architecture.",
            "mldsa_symcrypt_asset_missing" => "The packaged SymCrypt native asset is missing. Check the application's native asset deployment.",
            "mldsa_symcrypt_native_load" => "The SymCrypt native library could not load. Check its architecture and native dependencies.",
            "mldsa_symcrypt_abi" => "SymCrypt exports or ABI are incompatible with the required 103.13 contract.",
            "mldsa_symcrypt_export" => "The certificate provider denied or does not support private-key export for SymCrypt fallback. Use a provider capable of native ML-DSA signing; do not weaken key protection.",
            "mldsa_symcrypt_key_import" => "SymCrypt could not import a signing key matching the certificate. Check the credential association and compatible native package.",
            "mldsa_symcrypt_signing" => "SymCrypt failed while signing the ML-DSA assertion. Check the native error code and supported package version.",
            _ => "SymCrypt fallback failed unexpectedly."
        };

        internal static string SafeFailureCode(Exception failure)
        {
            if (failure is null) return "none";
            if (failure is NotSupportedException) return "unsupported_target";
            string code = (failure as MsalClientException)?.ErrorCode;
            return code switch
            {
                "mldsa_symcrypt_platform" or "mldsa_symcrypt_architecture" or "mldsa_symcrypt_asset_missing" or
                "mldsa_symcrypt_native_load" or "mldsa_symcrypt_abi" or "mldsa_symcrypt_export" or
                "mldsa_symcrypt_key_import" or "mldsa_symcrypt_signing" => code,
                _ => "unknown"
            };
        }

        internal static string DescribeFailure(Exception failure)
        {
            if (failure is NotSupportedException)
                return "SymCrypt fallback is not supported by this MSAL target.";
            string description = DescribeFailure((failure as MsalClientException)?.ErrorCode);
            if (NativeError(failure) != 0)
                description += " Native error: 0x" + NativeError(failure).ToString("X8", CultureInfo.InvariantCulture) + ".";
            if (OsError(failure) != 0)
                description += " Win32 error: " + OsError(failure).ToString(CultureInfo.InvariantCulture) + ".";
            return description;
        }
    }
#pragma warning restore SYSLIB5006
}
