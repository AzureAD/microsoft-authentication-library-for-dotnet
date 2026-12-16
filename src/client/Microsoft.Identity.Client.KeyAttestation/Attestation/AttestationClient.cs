// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Azure.Security.KeyGuardAttestation;
using Microsoft.Identity.Client.Core;
using Microsoft.Win32.SafeHandles;

namespace Microsoft.Identity.Client.KeyAttestation.Attestation
{
    internal static class AttestationClient
    {
        internal static async Task<AttestationResult> AttestAsync(
            string endpoint, SafeNCryptKeyHandle keyHandle, string clientId,
            ILoggerAdapter logger, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                string jwt = await KeyGuardClient.AttestKeyAsync(
                    keyHandle, endpoint, clientId: clientId ?? string.Empty,
                    logger: CreateLoggerBridge(logger), cancellationToken: cancellationToken).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(jwt))
                {
                    return new(AttestationStatus.TokenEmpty, null, null, 0, "KeyGuard returned an empty token.");
                }

                JwtClaimExtractor.TryExtractExpirationClaim(jwt, out DateTimeOffset expiresOn);
                return new(AttestationStatus.Success, new AttestationToken(jwt, expiresOn), jwt, 0, null);
            }
            catch (KeyGuardException ex)
            {
                return new(AttestationStatus.NativeError, null, null, ex.StatusCode,
                    AttestationErrors.Describe((AttestationResultErrorCode)ex.StatusCode));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new(AttestationStatus.Exception, null, null, -1, ex.GetType().Name);
            }
        }

        internal static Action<AttestationLogLevel, string, string> CreateLoggerBridge(ILoggerAdapter logger) =>
            (level, operation, message) =>
            {
                // SDK messages can contain request data. Only forward the severity.
                LogLevel mapped = level switch
                {
                    AttestationLogLevel.Error => LogLevel.Error,
                    AttestationLogLevel.Warning => LogLevel.Warning,
                    AttestationLogLevel.Information => LogLevel.Info,
                    _ => LogLevel.Verbose
                };
                try
                {
                    if (logger?.IsLoggingEnabled(mapped) == true)
                    {
                        logger.Log(mapped, string.Empty, $"[KeyGuard] SDK event: {level}.");
                    }
                }
                catch (Exception)
                {
                    // A logging failure must not interrupt attestation.
                }
            };
    }
}
