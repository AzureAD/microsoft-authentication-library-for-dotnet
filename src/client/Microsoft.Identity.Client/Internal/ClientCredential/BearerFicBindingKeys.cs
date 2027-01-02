// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.ManagedIdentity.KeyProviders;
using Microsoft.Identity.Client.PlatformsCommon.Shared;

namespace Microsoft.Identity.Client.Internal.ClientCredential
{
    /// <summary>
    /// Resource binding keys for a bearer federated assertion. Each key is wrapped in a self-signed
    /// certificate that is presented at the resource; the token endpoint never sees it over TLS.
    /// </summary>
    internal sealed class BearerFicBindingKeys
    {
#if NET8_0_OR_GREATER || NET472
        private readonly ConditionalWeakTable<AsymmetricAlgorithm, X509Certificate2> _wrapped = new();
        private readonly ManagedBindingKey _managed;

        internal BearerFicBindingKeys() : this(ManagedBindingKey.Process)
        {
        }

        // Internal for tests, which need isolated managed-key state.
        internal BearerFicBindingKeys(ManagedBindingKey managed)
        {
            _managed = managed;
        }

        // Certificates live seven days and renew when less than two days remain. This is the only place
        // that ties certificate and token lifetimes together: two days exceeds the longest access token
        // lifetime, so the certificate for any cached token (same key id) outlives the token. Rotations
        // are therefore at least five days apart, and a retired certificate expires before the next rotation.
        private static readonly TimeSpan s_certificateLifetime = TimeSpan.FromDays(7);
        private static readonly TimeSpan s_renewalWindow = TimeSpan.FromDays(2);

        // NotBefore is backdated so a resource whose clock runs behind still accepts a new certificate.
        // NotAfter, and therefore renewal, is unaffected.
        private static readonly TimeSpan s_clockSkewAllowance = TimeSpan.FromMinutes(5);

        internal X509Certificate2 Resolve(MtlsPopKey bindingKey, DateTimeOffset now, ILoggerAdapter logger = null)
        {
            DateTime renewBy = now.UtcDateTime.Add(s_renewalWindow);
            if (bindingKey is null)
            {
                return _managed.Resolve(now, renewBy, logger);
            }

            // Serialize minting per credential. Old certificates can still be in use by returned results.
            lock (_wrapped)
            {
                // Different MtlsPopKey wrappers can refer to the same caller-owned key.
                AsymmetricAlgorithm key = bindingKey.Key;
                bool found = _wrapped.TryGetValue(key, out var certificate);
                if (!found || certificate.NotAfter.ToUniversalTime() <= renewBy)
                {
                    X509Certificate2 previous = certificate;
                    certificate = Wrap(key, now);
                    ThrowIfEphemeralWindowsKey(certificate);
                    _wrapped.Remove(key);
                    _wrapped.Add(key, certificate);
                    LogNewCertificate(logger, "caller-owned", previous, certificate);
                }

                return certificate;
            }
        }

        // Tokens bound to the previous certificate are no longer served from the cache: the key id,
        // and therefore the cache partition, changes.
        private static void LogNewCertificate(ILoggerAdapter logger, string keyOwner, X509Certificate2 previous, X509Certificate2 current)
        {
            logger?.Info(() => previous is null
                ? $"[BearerFicBindingKeys] Created binding certificate for the {keyOwner} key. " +
                  $"Expires on {current.NotAfter.ToUniversalTime():O}; renews {s_renewalWindow.TotalDays} days before expiry."
                : $"[BearerFicBindingKeys] Renewed binding certificate for the {keyOwner} key because the previous one expires on " +
                  $"{previous.NotAfter.ToUniversalTime():O}, within the {s_renewalWindow.TotalDays}-day renewal window. " +
                  $"Cached tokens bound to the previous certificate will not be used. New certificate expires on {current.NotAfter.ToUniversalTime():O}.");
        }

        /// <summary>
        /// The MSAL-managed binding key. Like the managed identity key provider, one key is shared by the
        /// whole process, so creating and releasing applications does not create (and leak) persisted keys.
        /// At most two persisted keys exist: the current one and the one retired at the last rotation.
        /// </summary>
        internal sealed class ManagedBindingKey
        {
            internal static readonly ManagedBindingKey Process = new();

            private readonly object _lock = new();
            private X509Certificate2 _certificate;
            private RSA _key;
            private RSA _retiredKey;

            internal X509Certificate2 Resolve(DateTimeOffset now, DateTime renewBy, ILoggerAdapter logger = null)
            {
                lock (_lock)
                {
                    if (_certificate is null || _certificate.NotAfter.ToUniversalTime() <= renewBy)
                    {
                        X509Certificate2 previous = _certificate;
                        Rotate(now);
                        LogNewCertificate(logger, "MSAL-managed", previous, _certificate);
                    }

                    return _certificate;
                }
            }

            private void Rotate(DateTimeOffset now)
            {
                // Same key creation as managed identity mTLS: a persisted CNG key on Windows, because
                // Schannel cannot use ephemeral keys for TLS client authentication.
                RSA key = InMemoryManagedIdentityKeyProvider.CreateRsaKeyPair();
                X509Certificate2 certificate;
                try
                {
                    certificate = Wrap(key, now);
                }
                catch
                {
                    DeletePersistedKey(key);
                    throw;
                }

                // Rotations are at least five days apart (see s_renewalWindow), so the key retired at the
                // previous rotation has expired and no cached token or result can still use it.
                DeletePersistedKey(_retiredKey);
                _retiredKey = _key;
                _key = key;
                _certificate = certificate;
            }
        }

        private static void DeletePersistedKey(RSA key)
        {
            if (key is null)
            {
                return;
            }

            try
            {
                if (DesktopOsHelper.IsWindows() && key is RSACng cng && !cng.Key.IsEphemeral)
                {
                    cng.Key.Delete();
                }
            }
            catch (CryptographicException)
            {
                // Best effort: a leftover key file does not affect correctness.
            }
            finally
            {
                key.Dispose();
            }
        }

        private static void ThrowIfEphemeralWindowsKey(X509Certificate2 certificate)
        {
            if (!DesktopOsHelper.IsWindows())
            {
                return;
            }

            using AsymmetricAlgorithm privateKey = (AsymmetricAlgorithm)certificate.GetRSAPrivateKey() ?? certificate.GetECDsaPrivateKey();
            bool ephemeral = privateKey switch
            {
                RSACng rsa => rsa.Key.IsEphemeral,
                ECDsaCng ec => ec.Key.IsEphemeral,
                _ => false
            };

            if (ephemeral)
            {
                throw new MsalClientException(MsalError.InvalidCredentialMaterial, MsalErrorMessage.MtlsPopEphemeralWindowsKey);
            }
        }

        private static X509Certificate2 Wrap(AsymmetricAlgorithm key, DateTimeOffset now)
        {
            const string Subject = "CN=MSAL workload binding";
            var request = key switch
            {
                RSA rsa => new CertificateRequest(Subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1),
                ECDsa ec => new CertificateRequest(Subject, ec, ec.KeySize switch
                {
                    384 => HashAlgorithmName.SHA384,
                    521 => HashAlgorithmName.SHA512,
                    _ => HashAlgorithmName.SHA256
                }),
                _ => throw new NotSupportedException("Unsupported binding key.")
            };

            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.2") }, false));
            return request.CreateSelfSigned(now - s_clockSkewAllowance, now.Add(s_certificateLifetime));
        }
#else
        internal X509Certificate2 Resolve(MtlsPopKey bindingKey, DateTimeOffset now, ILoggerAdapter logger = null) =>
            throw new PlatformNotSupportedException("Creating mTLS binding certificates requires the .NET Framework 4.7.2 or .NET 8+");
#endif
    }
}
