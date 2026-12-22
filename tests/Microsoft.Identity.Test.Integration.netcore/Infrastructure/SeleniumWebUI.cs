// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.Extensibility;
using Microsoft.Identity.Client.Platforms.Shared.DefaultOSBrowser;
using Microsoft.Identity.Client.Platforms.Shared.Desktop.OsBrowser;
using Microsoft.Identity.Client.Utils;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenQA.Selenium;

namespace Microsoft.Identity.Test.Integration.Infrastructure
{
    internal class SeleniumWebUI : ICustomWebUi
    {
        private readonly Action<IWebDriver> _seleniumAutomationLogic;
        private readonly TestContext _testContext;
        private readonly ILoggerAdapter _logger;

        private readonly TimeSpan tcpTimeoutAfterSelenium = TimeSpan.FromSeconds(3);

        private const string CloseWindowSuccessHtml = @"<html>
  <head><title>Authentication Complete</title></head>
  <body>
    Authentication complete. You can return to the application. Feel free to close this browser tab.
  </body>
</html>";

        private const string CloseWindowFailureHtml = @"<html>
  <head><title>Authentication Failed</title></head>
  <body>
    Authentication failed. You can return to the application. Feel free to close this browser tab.
</br></br></br></br>
    Error details: error {0} error_description: {1}
  </body>
</html>";

        public SeleniumWebUI(Action<IWebDriver> seleniumAutomationLogic, TestContext testContext, ILoggerAdapter logger = null)
        {
            _seleniumAutomationLogic = seleniumAutomationLogic;
            _testContext = testContext;
            _logger = logger ?? new TraceLogger("[SeleniumWebUi]");
        }

        public async Task<Uri> AcquireAuthorizationCodeAsync(
            Uri authorizationUri,
            Uri redirectUri,
            CancellationToken cancellationToken)
        {
            if (redirectUri.IsDefaultPort)
            {
                throw new InvalidOperationException("Cannot listen to localhost (no port), please call UpdateRedirectUri to get a free localhost:port address");
            }

            Uri result = await SeleniumAcquireAuthAsync(
                authorizationUri,
                redirectUri,
                cancellationToken)
                .ConfigureAwait(true);

            return result;
        }

        public static string FindFreeLocalhostRedirectUri()
        {
            TcpListener l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return "http://localhost:" + port;
        }

        private IWebDriver InitDriverAndGoToUrl(string url)
        {
            IWebDriver driver = null;
            try
            {
                driver = SeleniumExtensions.CreateDefaultWebDriver();
                driver.Navigate().GoToUrl(url);

                return driver;
            }
            catch (Exception exception)
            {
                RecordException(driver, exception);
                driver?.Dispose();
                throw;
            }
        }

        private async Task<Uri> SeleniumAcquireAuthAsync(
            Uri authorizationUri,
            Uri redirectUri,
            CancellationToken externalCancellationToken)
        {
            // Add response_mode=form_post to match production behavior
            var authUriBuilder = new UriBuilder(authorizationUri);
            authUriBuilder.AppendOrReplaceQueryParameter("response_mode", "form_post");
            authorizationUri = authUriBuilder.Uri;
            
            _logger.Info("[SeleniumWebUI] Starting browser authorization with form_post.");
            
            using (var driver = InitDriverAndGoToUrl(authorizationUri.OriginalString))
            {
                var listener = new HttpListenerInterceptor(_logger);
                Uri authCodeUri = null;

                // Run the TCP listener and the selenium automation in parallel
                // but make sure to start the TCP listener first
                CancellationTokenSource innerSource = new CancellationTokenSource();
                var tcpCancellationToken = CancellationTokenSource.CreateLinkedTokenSource(
                    innerSource.Token, 
                    externalCancellationToken);

                Task<AuthorizationResponse> listenForAuthCodeTask = listener.ListenToSingleRequestAndRespondAsync(
                    redirectUri.Port,
                    redirectUri.AbsolutePath,
                    (authResponse) =>
                    {
                        // With form_post, auth code is in POST body, not query params
                        // Reconstruct URI with query params for compatibility with ICustomWebUi interface
                        if (authResponse.IsFormPost)
                        {
                            // Security: Ensure no data in query string when using form_post
                            if (!string.IsNullOrEmpty(authResponse.RequestUri.Query) && 
                                authResponse.RequestUri.Query != "?")
                            {
                                _logger.Error("[SeleniumWebUI] Security violation: Received form_post response with query parameters.");
                                throw new InvalidOperationException(
                                    "Data should only be in POST body.");
                            }

                            // Convert POST data to query params for ICustomWebUi compatibility
                            string postDataString = System.Text.Encoding.UTF8.GetString(authResponse.PostData);
                            var uriBuilder = new UriBuilder(authResponse.RequestUri);
                            uriBuilder.Query = postDataString;
                            authCodeUri = uriBuilder.Uri;
                            
                            _logger.Info($"[SeleniumWebUI] Form_post response received. Converted POST data to URI for ICustomWebUi compatibility.");
                        }
                        else
                        {
                            // SECURITY FAILURE: We requested form_post but received GET with query params
                            // This means the authorization server did not honor response_mode=form_post
                            _logger.Error($"[SeleniumWebUI] SECURITY FAILURE: Requested form_post but received GET response. " +
                                        $"The authorization server did not honor response_mode=form_post. " +
                                        $"Auth code is exposed in URL query parameters.");
                            throw new InvalidOperationException(
                                "Security violation: Requested response_mode=form_post but received GET request with query parameters. " +
                                "The authorization code is exposed in the URL. " +
                                "The authorization server must honor response_mode=form_post for security.");
                        }

                        _logger.Info("Auth code intercepted. Writing message back to browser");
                        return GetMessageToShowInBroswerAfterAuth(authCodeUri);
                    },
                    tcpCancellationToken.Token);

                //_ = Task.Run(async () => await listenForAuthCodeTask.ConfigureAwait(false));                

                var seleniumAutomationTask = Task.Factory.StartNew(() =>
                    {
                        _seleniumAutomationLogic(driver);
                        _logger.Info("Selenium automation finished");
                    });

                Trace.WriteLine($"Before WhenAny: seleniumAutomationTask {seleniumAutomationTask.Status} listenForAuthCodeTask {listenForAuthCodeTask.Status}");

                // There is no guarantee over which task will finish first - TCP listener or Selenium automation
                // as the TCP listener has some post processing to do (extracting the url etc.) 
                await Task.WhenAny(seleniumAutomationTask, listenForAuthCodeTask)
                    .ConfigureAwait(false);

                Trace.WriteLine($"After WhenAny: seleniumAutomationTask {seleniumAutomationTask.Status} listenForAuthCodeTask {listenForAuthCodeTask.Status}");

                // No need to wait to post a nice message in the browser
                if (authCodeUri != null)
                {
                    return authCodeUri;
                }

                if (seleniumAutomationTask.IsFaulted)
                {
                    Trace.WriteLine("The selenium automation failed.");
                    RecordException(driver, seleniumAutomationTask.Exception);
                    throw seleniumAutomationTask.Exception;
                }

                if (listenForAuthCodeTask.IsCanceled)
                {
                    Trace.WriteLine("The TCP listener has timed out (or was canceled).");
                    if (!externalCancellationToken.IsCancellationRequested)
                    {
                        Assert.Fail("The TCP listener is in a canceled state, but cancellation has not been requested!");
                    }

                    throw new OperationCanceledException(externalCancellationToken);
                }

                if (listenForAuthCodeTask.IsFaulted)
                {
                    Trace.WriteLine("The TCP listener failed.");
                    RecordException(driver, listenForAuthCodeTask.Exception);
                    throw listenForAuthCodeTask.Exception;
                }

                _logger.Info($"Selenium finished, but TCP listener is still going. " +
                    $"Selenium status: {seleniumAutomationTask.Status} " +
                    $"TCP listener status: { listenForAuthCodeTask.Status}. ");

                // At this point we need to give the TcpListener some time to complete
                // but not too much as it should be fast
                await Task.WhenAny(Task.Delay(tcpTimeoutAfterSelenium), listenForAuthCodeTask).ConfigureAwait(false);

                if (authCodeUri != null)
                {
                    return authCodeUri;
                }

                innerSource.Cancel();

                if (listenForAuthCodeTask.IsCanceled)
                {
                    throw new OperationCanceledException();

                }

                var exception = new InvalidOperationException(
                    $"Unknown exception: selenium status: {seleniumAutomationTask.Status} TCP listener status: {listenForAuthCodeTask.Status}. " +
                    "Possible cause - the redirect Uri used is not the one configured.");
                RecordException(driver, exception);
                throw exception;
            }
        }

        private void RecordException(IWebDriver driver, Exception ex)
        {
            _testContext.WriteLine(GetExceptionDiagnostics(ex));
            if (driver is not null)
            {
                try
                {
                    if (Uri.TryCreate(driver.Url, UriKind.Absolute, out var location))
                    {
                        _testContext.WriteLine($"Browser location: {location.Scheme}://{location.Host}:{location.Port}; path and query omitted.");
                    }
                }
                catch (WebDriverException)
                {
                    _testContext.WriteLine("Browser location unavailable.");
                }
            }
        }

        internal static string GetExceptionDiagnostics(Exception exception)
        {
            var pending = new List<Exception> { exception };
            var diagnostics = new List<string>();
            for (int index = 0; index < pending.Count && index < 8; index++)
            {
                var failure = pending[index];
                string codes = string.Join(",", Regex.Matches(failure.Message, @"\bAADSTS[0-9]+\b")
                    .Cast<Match>().Select(match => match.Value).Distinct(StringComparer.Ordinal).Take(8));
                diagnostics.Add($"{failure.GetType().Name}; service codes: {(codes.Length == 0 ? "unavailable" : codes)}.");
                foreach (var frame in new StackTrace(failure, false).GetFrames()?.Take(5) ?? Enumerable.Empty<StackFrame>())
                {
                    var method = frame.GetMethod();
                    if (method is not null)
                    {
                        diagnostics.Add($"at {method.DeclaringType?.FullName}.{method.Name}");
                    }
                }
                if (failure is AggregateException aggregate)
                {
                    pending.AddRange(aggregate.InnerExceptions);
                }
                else if (failure.InnerException is not null)
                {
                    pending.Add(failure.InnerException);
                }
            }
            return string.Join(Environment.NewLine, diagnostics);
        }

        private static MessageAndHttpCode GetMessageToShowInBroswerAfterAuth(Uri uri)
        {
            // Parse the uri to understand if an error was returned. This is done just to show the user a nice error message in the browser.
            var authCodeQueryKeyValue = uri.ParseQueryString();
            string errorString = authCodeQueryKeyValue.Get("error");
            if (!string.IsNullOrEmpty(errorString))
            {
                string message = string.Format(
                    CultureInfo.InvariantCulture,
                    CloseWindowFailureHtml,
                    errorString,
                    authCodeQueryKeyValue.Get("error_description"));
                return new MessageAndHttpCode(HttpStatusCode.OK, message);
            }

            return new MessageAndHttpCode(HttpStatusCode.OK, CloseWindowSuccessHtml);
        }
    }
}
