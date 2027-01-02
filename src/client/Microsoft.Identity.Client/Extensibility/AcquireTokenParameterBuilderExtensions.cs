// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Identity.Client.Advanced  
{
    /// <summary>
    /// </summary>
    public static class AcquireTokenParameterBuilderExtensions
    {
        /// <summary>
        /// Adds additional Http Headers to the token request.
        /// </summary>
        /// <param name="builder">Parameter builder for a acquiring tokens.</param>
        /// <param name="extraHttpHeaders">additional Http Headers to add to the token request.</param>
        /// <returns></returns>
        [EditorBrowsable(EditorBrowsableState.Never)]
        [Obsolete("This method has been moved to the Microsoft.Identity.Client.Extensibility namespace", false)]
        public static T WithExtraHttpHeaders<T>(
            this AbstractAcquireTokenParameterBuilder<T> builder, 
            IDictionary<string, string> extraHttpHeaders)
            where T : AbstractAcquireTokenParameterBuilder<T>
        {
            return Microsoft.Identity.Client.Extensibility.AcquireTokenParameterBuilderExtensions.WithExtraHttpHeaders(builder, extraHttpHeaders);
        }
    }
}

// Extensibility (new surface for WithExtraHttpHeaders)
namespace Microsoft.Identity.Client.Extensibility
{
    /// <summary>
    /// Extensibility helpers for acquire token parameter builders.
    /// </summary>
    public static class AcquireTokenParameterBuilderExtensions
    {
        /// <summary>Adds additional HTTP headers to the token request.</summary>
        /// <param name="builder">Parameter builder for acquiring tokens.</param>
        /// <param name="extraHttpHeaders">Additional HTTP headers to add to the token request.</param>
        public static T WithExtraHttpHeaders<T>(
            this AbstractAcquireTokenParameterBuilder<T> builder,
            IDictionary<string, string> extraHttpHeaders)
            where T : AbstractAcquireTokenParameterBuilder<T>
        {
            builder.CommonParameters.ExtraHttpHeaders = extraHttpHeaders;
            return (T)builder;
        }

        /// <summary>
        /// Adds a key-value pair to the token cache key without sending it as a query parameter.
        /// Use this to partition cached access tokens (e.g., isolating short-lived sessions from regular
        /// sessions for the same user). Both <c>AcquireTokenByAuthorizationCode</c> and
        /// <c>AcquireTokenSilent</c> must use the same partition key to match cached entries.
        /// This overload does not opt in to refresh-token partitioning.
        /// </summary>
        /// <param name="builder">The builder to chain .With methods.</param>
        /// <param name="key">The partition key name.</param>
        /// <param name="value">The partition key value.</param>
        /// <returns>The builder to chain .With methods.</returns>
        public static T WithCachePartitionKey<T>(
            this BaseAbstractAcquireTokenParameterBuilder<T> builder,
            string key,
            string value)
            where T : BaseAbstractAcquireTokenParameterBuilder<T>
        {
            return builder.WithCachePartitionKey(key, value, partitionRefreshToken: false);
        }

        /// <summary>
        /// Adds a key-value pair to the token cache key without sending it as a query parameter.
        /// Use this to partition cached tokens (e.g., isolating short-lived sessions from regular
        /// sessions for the same user). Both <c>AcquireTokenByAuthorizationCode</c> and
        /// <c>AcquireTokenSilent</c> must use the same partition key to match cached entries.
        /// </summary>
        /// <param name="builder">The builder to chain .With methods.</param>
        /// <param name="key">The partition key name.</param>
        /// <param name="value">The partition key value.</param>
        /// <param name="partitionRefreshToken">
        /// When <see langword="true"/>, the refresh token is also stored and looked up using
        /// this partition key. Other keys participate in refresh-token partitioning only when
        /// explicitly enabled. Passing <see langword="false"/> does not enable refresh-token
        /// partitioning for this key or undo an earlier opt-in for the same key.
        /// </param>
        /// <returns>The builder to chain .With methods.</returns>
        /// <remarks>
        /// Without an explicit refresh-token partition key, only unpartitioned refresh tokens
        /// match, even if the access-token keys match a stored refresh-token partition.
        /// To reuse a partitioned refresh token, also set <paramref name="partitionRefreshToken"/>
        /// to <see langword="true"/> on the silent request for the corresponding key.
        /// Existing cached refresh tokens retain their partition components when refreshed.
        /// Partitioned refresh tokens are not written to the legacy ADAL cache, and requests
        /// that enable refresh-token partitioning do not fall back to ADAL on a cache miss.
        /// Family refresh tokens remain unpartitioned.
        /// </remarks>
        public static T WithCachePartitionKey<T>(
            this BaseAbstractAcquireTokenParameterBuilder<T> builder,
            string key,
            string value,
            bool partitionRefreshToken)
            where T : BaseAbstractAcquireTokenParameterBuilder<T>
        {
            if (key is null)
            {
                throw new ArgumentNullException(nameof(key));
            }

            if (key.Length == 0)
            {
                throw new ArgumentException("Value cannot be empty.", nameof(key));
            }

            if (value is null)
            {
                throw new ArgumentNullException(nameof(value));
            }

            if (builder.CommonParameters.SyncCacheKeyComponents?.ContainsKey(key) == true)
            {
                if (builder.CommonParameters.CacheKeyComponents?.ContainsKey(key) == true)
                {
                    throw new ArgumentException("Cannot override a key shared by synchronous body parameters and other cache key components.", nameof(key));
                }

                // Move only this explicit override to the shared cache-key collection; keep the request body intact.
                builder.CommonParameters.SyncCacheKeyComponents.Remove(key);
            }

            builder.CommonParameters.CacheKeyComponents ??= new SortedList<string, Func<CancellationToken, Task<string>>>();
            string capturedValue = value;
            builder.CommonParameters.CacheKeyComponents[key] = (CancellationToken _) => Task.FromResult(capturedValue);
            if (partitionRefreshToken)
            {
                builder.CommonParameters.RefreshTokenCacheKeyNames ??= new HashSet<string>(StringComparer.Ordinal);
                builder.CommonParameters.RefreshTokenCacheKeyNames.Add(key);
            }
            builder.CommonParameters.PartitionRefreshToken |= partitionRefreshToken;
            return (T)builder;
        }

        /// <summary>
        /// Controls whether MSAL sends the reserved <c>offline_access</c> scope while continuing to
        /// send <c>openid</c> and <c>profile</c>. Only applicable to authorization code redemption flows.
        /// </summary>
        /// <param name="builder">The builder to chain .With methods.</param>
        /// <param name="offlineAccessScope">
        /// Set to <see langword="false"/> to omit <c>offline_access</c>. Set to <see langword="true"/>
        /// to preserve the default MSAL behavior of sending all reserved scopes.
        /// </param>
        /// <returns>The builder to chain .With methods.</returns>
        public static AcquireTokenByAuthorizationCodeParameterBuilder WithReservedScopes(
            this AcquireTokenByAuthorizationCodeParameterBuilder builder,
            bool offlineAccessScope)
        {
            builder.CommonParameters.SendOfflineAccessScope = offlineAccessScope;
            return builder;
        }
    }
}
