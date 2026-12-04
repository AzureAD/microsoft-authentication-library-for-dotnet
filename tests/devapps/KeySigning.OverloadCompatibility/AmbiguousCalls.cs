// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Security.Cryptography.X509Certificates;
using Microsoft.Identity.Client;

internal static class AmbiguousCalls
{
    internal static void Compile(ConfidentialClientApplicationBuilder builder, X509Certificate2 certificate)
    {
        builder.WithCertificate(certificate, default);
    }
}
