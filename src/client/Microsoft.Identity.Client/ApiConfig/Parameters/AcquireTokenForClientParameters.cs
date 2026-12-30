// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text;
using Microsoft.Identity.Client.AppConfig;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.Internal.ClientCredential;

namespace Microsoft.Identity.Client.ApiConfig.Parameters
{
    internal class AcquireTokenForClientParameters : AbstractAcquireTokenConfidentialClientParameters, IAcquireTokenParameters
    {
        public bool ForceRefresh { get; set; }

        // No value means ordinary acquisition. A bearer FIC with no supplied key uses MSAL's key.
        internal (FicBindingCertificates Certificates, MtlsPopKey Key)? BearerFic { get; set; }

        /// <summary>
        /// The SHA-256 hash of the access token that should be refreshed.
        /// If set, token refresh will occur only if a matching token is found in cache.
        /// </summary>
        public string AccessTokenHashToRefresh { get; set; }

        /// <inheritdoc/>
        public void LogParameters(ILoggerAdapter logger)
        {
            if (logger.IsInfoOrVerboseEnabled())
            {
                var builder = new StringBuilder();
                builder.AppendLine("=== AcquireTokenForClientParameters ===");
                builder.AppendLine("SendX5C: " + SendX5C);
                builder.AppendLine("ForceRefresh: " + ForceRefresh);
                builder.AppendLine($"AccessTokenHashToRefresh: {!string.IsNullOrEmpty(AccessTokenHashToRefresh)}");
                logger.InfoOrVerbose(builder.ToString());
            }
        }
    }
}
