// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using Microsoft.Identity.Client.AuthScheme.PoP;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.Internal;
using Microsoft.Identity.Client.Utils;

namespace Microsoft.Identity.Client.ApiConfig.Executors
{
    internal abstract class AbstractExecutor
    {
        protected AbstractExecutor(IServiceBundle serviceBundle)
        {
            ServiceBundle = serviceBundle;
        }

        public IServiceBundle ServiceBundle { get; }

        protected RequestContext CreateRequestContextAndLogVersionInfo(
            Guid correlationId,
            X509Certificate2 mtlsCertificate,
            CancellationToken userCancellationToken = default,
            MtlsPopAuthenticationOperation independentMtlsPopBinding = null)
        {
            var requestContext = new RequestContext(ServiceBundle, correlationId, mtlsCertificate, userCancellationToken, independentMtlsPopBinding);

            requestContext.Logger.InfoOrVerbose(
                () => string.Format(
                    CultureInfo.InvariantCulture,
                    "MSAL {0} with assembly version '{1}'. CorrelationId({2})",
                    ServiceBundle.PlatformProxy.GetProductName(),
                    MsalIdHelper.GetMsalVersion(),
                    requestContext.CorrelationId));

            return requestContext;
        }
    }
}
