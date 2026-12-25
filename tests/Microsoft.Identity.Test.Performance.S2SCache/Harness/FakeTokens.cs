// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Buffers.Text;
using System.Globalization;
using System.Text;

namespace Microsoft.Identity.Test.Performance.S2SCache.Harness
{
    /// <summary>
    /// JWT-shaped app tokens. The signature segment encodes tenant and audience so callers can cheaply verify that
    /// they received the token for the tenant and audience they asked for.
    /// </summary>
    internal static class FakeTokens
    {
        private static readonly string s_header =
            Base64Url.EncodeToString(Encoding.UTF8.GetBytes("{\"alg\":\"RS256\",\"typ\":\"JWT\",\"kid\":\"benchmark\"}"));

        public static string Signature(string tenant, int audience) =>
            string.Concat(tenant.Replace("-", "", StringComparison.Ordinal), ((char)('a' + audience)).ToString());

        public static string Create(string tenant, int audience, string appId, DateTimeOffset now, int expiresInSeconds)
        {
            long iat = now.ToUnixTimeSeconds();
            string payload = string.Create(
                CultureInfo.InvariantCulture,
                $"{{\"aud\":\"{Audiences.Resources[audience]}\",\"iss\":\"https://sts.windows.net/{tenant}/\",\"iat\":{iat},\"nbf\":{iat},\"exp\":{iat + expiresInSeconds},\"appid\":\"{appId}\",\"idtyp\":\"app\",\"tid\":\"{tenant}\",\"jti\":\"{Guid.NewGuid():N}\"}}");

            return string.Concat(s_header, ".", Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payload)), ".", Signature(tenant, audience));
        }

        public static bool Matches(string token, string expectedSignature) =>
            token != null && token.EndsWith(expectedSignature, StringComparison.Ordinal);
    }
}
