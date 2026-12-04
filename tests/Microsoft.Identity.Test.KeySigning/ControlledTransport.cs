// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;

namespace Microsoft.Identity.Test.KeySigning
{
    internal sealed class ControlledTransport : HttpMessageHandler, IMsalHttpClientFactory
    {
        internal const string Tenant = "11111111-1111-1111-1111-111111111111";
        internal const string ClientId = "22222222-2222-2222-2222-222222222222";
        internal const string Authority = "https://login.microsoftonline.com/" + Tenant;
        internal const string Endpoint = Authority + "/oauth2/v2.0/token";
        internal static readonly string[] Scopes = { "https://resource.invalid/.default" };
        private readonly HttpClient _client;
        private int _requests;

        internal ControlledTransport()
        {
            _client = new HttpClient(this, disposeHandler: false);
        }

        internal ConcurrentQueue<string> Assertions { get; } = new ConcurrentQueue<string>();
        internal ConcurrentQueue<string> Bodies { get; } = new ConcurrentQueue<string>();
        internal Func<int, HttpResponseMessage> Response { get; set; }
        public HttpClient GetHttpClient() => _client;

        internal ConfidentialClientApplicationBuilder Builder()
        {
            return ConfidentialClientApplicationBuilder.Create(ClientId)
                .WithAuthority(Authority)
                .WithInstanceDiscovery(false)
                .WithHttpClientFactory(this);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.RequestUri.AbsolutePath.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, "{\"authorization_endpoint\":\"" + Authority +
                    "/oauth2/v2.0/authorize\",\"token_endpoint\":\"" + Endpoint + "\",\"issuer\":\"" + Authority + "/v2.0\"}");
            }
            if (!string.Equals(request.RequestUri.AbsoluteUri, Endpoint, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The controlled transport rejected an unexpected endpoint.");
            }
            string body = await request.Content.ReadAsStringAsync().ConfigureAwait(false);
            Dictionary<string, string> form = ParseForm(body);
            if (form.TryGetValue("client_assertion", out string assertion))
            { Assertions.Enqueue(assertion); }
            Bodies.Enqueue(body);
            return Response?.Invoke(Interlocked.Increment(ref _requests)) ??
                Json(HttpStatusCode.OK, "{\"access_token\":\"synthetic-local-test-token\",\"token_type\":\"Bearer\",\"expires_in\":3600}");
        }

        internal static Dictionary<string, string> ParseForm(string body)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string pair in body.Split('&'))
            {
                string[] parts = pair.Split(new[] { '=' }, 2);
                result.Add(Uri.UnescapeDataString(parts[0].Replace("+", " ")),
                    parts.Length == 2 ? Uri.UnescapeDataString(parts[1].Replace("+", " ")) : string.Empty);
            }
            return result;
        }

        internal static HttpResponseMessage Json(HttpStatusCode status, string body)
        {
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            { _client.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
