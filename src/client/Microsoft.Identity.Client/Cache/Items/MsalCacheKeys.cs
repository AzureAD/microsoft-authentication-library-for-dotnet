// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Microsoft.Identity.Client.Cache.Keys
{
    internal partial class MsalCacheKeys
    {
        public const char CacheKeyDelimiter = '-';

        public static string GetCredentialKey(
            string homeAccountId, 
            string environment, 
            string keyDescriptor, 
            string clientId, 
            string tenantId, 
            string scopes, 
            params string[] additionalKeys /* for extensibility */)
        {
            var stringBuilder = new StringBuilder();

            stringBuilder.Append(homeAccountId ?? "");
            stringBuilder.Append(CacheKeyDelimiter);

            int environmentOffset = stringBuilder.Length;
            bool preserveEnvironmentCase = environment is not null &&
                environment.StartsWith("https://", StringComparison.Ordinal);
            if (!preserveEnvironmentCase)
            {
                stringBuilder.Append(environment);
            }
            stringBuilder.Append(CacheKeyDelimiter);

            stringBuilder.Append(keyDescriptor); // a constant
            stringBuilder.Append(CacheKeyDelimiter);

            stringBuilder.Append(clientId);   // guaranteed not null
            stringBuilder.Append(CacheKeyDelimiter);

            stringBuilder.Append(tenantId ?? "");
            stringBuilder.Append(CacheKeyDelimiter);

            stringBuilder.Append(scopes ?? "");

            foreach (var additionalKey in additionalKeys ?? Enumerable.Empty<string>())
            {
                stringBuilder.Append(CacheKeyDelimiter);
                stringBuilder.Append(additionalKey);
            }

            string key = stringBuilder.ToString().ToLowerInvariant();
            // Insert URI environments after casing the other fields, without slicing the key.
            return preserveEnvironmentCase ? key.Insert(environmentOffset, EscapeUriEnvironment(environment)) : key;
        }

        // URI paths may contain the key delimiter; escape it so the environment segment stays unambiguous.
        private static string EscapeUriEnvironment(string environment)
        {
            if (environment.IndexOf(CacheKeyDelimiter) < 0 && environment.IndexOf('%') < 0)
            {
                return environment;
            }

            return environment.Replace("%", "%25").Replace("-", "%2D");
        }

        public static string GetiOSAccountKey(string homeAccountId, string environment)
        {
            var stringBuilder = new StringBuilder();

            stringBuilder.Append(homeAccountId ?? "");
            stringBuilder.Append(CacheKeyDelimiter);

            stringBuilder.Append(environment);

            return stringBuilder.ToString().ToLowerInvariant();
        }

        public static string GetiOSServiceKey(
            string keyDescriptor, 
            string clientId, 
            string tenantId, 
            string scopes,
            params string[] extraKeyParts)
        {
            var stringBuilder = new StringBuilder();

            stringBuilder.Append(keyDescriptor);
            stringBuilder.Append(CacheKeyDelimiter);

            stringBuilder.Append(clientId);
            stringBuilder.Append(CacheKeyDelimiter);

            stringBuilder.Append(tenantId ?? "");
            stringBuilder.Append(CacheKeyDelimiter);

            stringBuilder.Append(scopes ?? "");

            foreach (var additionalKey in extraKeyParts ?? Enumerable.Empty<string>())
            {
                stringBuilder.Append(CacheKeyDelimiter);
                stringBuilder.Append(additionalKey);
            }

            return stringBuilder.ToString().ToLowerInvariant();
        }

        public static string GetiOSGenericKey(string keyDescriptor, string clientId, string tenantId)
        {
            var stringBuilder = new StringBuilder();

            stringBuilder.Append(keyDescriptor);
            stringBuilder.Append(CacheKeyDelimiter);

            stringBuilder.Append(clientId);
            stringBuilder.Append(CacheKeyDelimiter);

            stringBuilder.Append(tenantId ?? "");

            return stringBuilder.ToString().ToLowerInvariant();
        }

        #region iOS

        internal static readonly Dictionary<string, int> iOSAuthorityTypeToAttrType = new Dictionary<string, int>()
        {
            {CacheAuthorityType.AAD.ToString(), 1001},
            {CacheAuthorityType.MSA.ToString(), 1002},
            {CacheAuthorityType.MSSTS.ToString(), 1003},
            {CacheAuthorityType.OTHER.ToString(), 1004},
        };

        #endregion
    }
}
