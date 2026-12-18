// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Identity.Client.Internal.Requests;

namespace Microsoft.Identity.Client.Cache.AppTokens
{
    /// <summary>
    /// Exact-match identity of an app token: one access token per key. Request scopes are assumed to equal response scopes,
    /// so there is no scope-superset lookup, and the authority host is used as-is (no alias lookup).
    /// </summary>
    internal readonly struct AppTokenKey : IEquatable<AppTokenKey>
    {
        private static readonly StringComparer s_ignoreCase = StringComparer.OrdinalIgnoreCase;
        private static readonly StringComparer s_ordinal = StringComparer.Ordinal;

        private readonly int _hashCode;

        internal AppTokenKey(
            string clientId,
            string host,
            string tenant,
            string scopes,
            string tokenType,
            string keyId,
            string components)
        {
            ClientId = clientId ?? string.Empty;
            Host = host ?? string.Empty;
            Tenant = tenant ?? string.Empty;
            Scopes = scopes ?? string.Empty;
            TokenType = tokenType ?? string.Empty;
            KeyId = keyId ?? string.Empty;
            Components = components ?? string.Empty;

            unchecked
            {
                int hash = s_ordinal.GetHashCode(ClientId);
                hash = (hash * 31) + s_ignoreCase.GetHashCode(Host);
                hash = (hash * 31) + s_ignoreCase.GetHashCode(Tenant);
                hash = (hash * 31) + s_ignoreCase.GetHashCode(Scopes);
                hash = (hash * 31) + s_ignoreCase.GetHashCode(TokenType);
                hash = (hash * 31) + s_ordinal.GetHashCode(KeyId);
                hash = (hash * 31) + s_ordinal.GetHashCode(Components);
                _hashCode = hash;
            }
        }

        internal string ClientId { get; }
        internal string Host { get; }
        internal string Tenant { get; }
        internal string Scopes { get; }
        internal string TokenType { get; }
        internal string KeyId { get; }
        internal string Components { get; }

        internal static AppTokenKey FromRequest(AuthenticationRequestParameters requestParameters)
        {
            return new AppTokenKey(
                requestParameters.AppConfig.ClientId,
                requestParameters.AuthorityInfo.Host,
                requestParameters.Authority.TenantId,
                GetScopeKey(requestParameters.Scope),
                requestParameters.AuthenticationScheme.AccessTokenType,
                requestParameters.AuthenticationScheme.KeyId,
                GetComponentsKey(requestParameters.CacheKeyComponents));
        }

        /// <summary>
        /// Canonical, lower-case form of the key, used to derive the distributed store key.
        /// </summary>
        internal string ToCanonicalString()
        {
            return new StringBuilder()
                .Append(ClientId).Append('|')
                .Append(Host.ToLowerInvariant()).Append('|')
                .Append(Tenant.ToLowerInvariant()).Append('|')
                .Append(Scopes.ToLowerInvariant()).Append('|')
                .Append(TokenType.ToLowerInvariant()).Append('|')
                .Append(KeyId).Append('|')
                .Append(Components)
                .ToString();
        }

        public bool Equals(AppTokenKey other)
        {
            return _hashCode == other._hashCode &&
                s_ordinal.Equals(ClientId, other.ClientId) &&
                s_ignoreCase.Equals(Host, other.Host) &&
                s_ignoreCase.Equals(Tenant, other.Tenant) &&
                s_ignoreCase.Equals(Scopes, other.Scopes) &&
                s_ignoreCase.Equals(TokenType, other.TokenType) &&
                s_ordinal.Equals(KeyId, other.KeyId) &&
                s_ordinal.Equals(Components, other.Components);
        }

        public override bool Equals(object obj) => obj is AppTokenKey other && Equals(other);

        public override int GetHashCode() => _hashCode;

        private static string GetScopeKey(HashSet<string> scopes)
        {
            if (scopes.Count == 1)
            {
                foreach (string scope in scopes)
                {
                    return scope;
                }
            }

            return string.Join(" ", scopes.OrderBy(s => s, s_ignoreCase));
        }

        private static string GetComponentsKey(SortedList<string, string> components)
        {
            if (components is null || components.Count == 0)
            {
                return null;
            }

            var builder = new StringBuilder();
            foreach (KeyValuePair<string, string> component in components)
            {
                builder.Append(component.Key).Append('=').Append(component.Value).Append(';');
            }

            return builder.ToString();
        }
    }
}
