// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Microsoft.Identity.Test.Performance.S2SCache.Harness
{
    internal static class BenchConstants
    {
        public const string AuthorityHost = "https://login.microsoftonline.com/";
        public const string FakeClientId = "00000000-0000-4000-8000-0000000000c1";

        // Single-tenant ("non-tenantized") requests use this tenant through the application authority.
        public const string HomeTenant = "00000000-0000-4000-8000-0000000000a1";

        // Placeholder only; the fake token endpoint never validates client credentials. A secret keeps client-assertion
        // signing off the miss path so results reflect cache cost.
        public const string FakeClientSecret = "fake-client-secret";

        public const int DefaultExpiresInSeconds = 86_399;

        public const int CacheSizeLimit = 20_000;
    }

    internal static class Audiences
    {
        public static readonly string[] Names = { "svc-a", "svc-b", "svc-c" };

        public static readonly string[] Resources = Names.Select(n => "api://" + n).ToArray();

        public static readonly string[][] Scopes = Resources.Select(r => new[] { r + "/.default" }).ToArray();

        private static readonly Dictionary<string, int> s_byScope = Enumerable.Range(0, Names.Length)
            .ToDictionary(i => Scopes[i][0], i => i, StringComparer.Ordinal);

        public static int FromScope(string scope) => scope != null && s_byScope.TryGetValue(scope, out int index) ? index : -1;
    }

    internal static class Tenants
    {
        // Deterministic, unique tenant ids. Each block is a disjoint namespace so phases never share tenants.
        public static string Synthetic(int block, int index) =>
            string.Create(CultureInfo.InvariantCulture, $"{index:x8}-{block & 0xFFFF:x4}-4000-8000-00000000be0c");

        public static string[] Range(int block, int count)
        {
            var tenants = new string[count];
            for (int i = 0; i < count; i++)
            {
                tenants[i] = Synthetic(block, i);
            }

            return tenants;
        }
    }
}
