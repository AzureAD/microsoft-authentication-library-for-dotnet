// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Diagnostics.Tracing;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.Internal.Logger;
using Microsoft.Identity.Test.Common;
using Microsoft.Identity.Test.Common.Core.Helpers;
using Microsoft.Identity.Test.Common.Core.Mocks;
using Microsoft.IdentityModel.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;

namespace Microsoft.Identity.Test.Unit.PublicApiTests
{
    [TestClass]
    public class LoggerTests : TestBase
    {
        private LogCallback _callback;

        [TestInitialize]
        public void TestInit()
        {
            _callback = Substitute.For<LogCallback>();
        }

        private ILoggerAdapter CreateLogger(LogLevel logLevel = LogLevel.Verbose, bool enablePiiLogging = false, bool legacyLogger = false)
        {
            if (legacyLogger)
            {
                return new CallbackIdentityLoggerAdapter(Guid.Empty, null, null, logLevel, enablePiiLogging, true, _callback);
            }

            return new IdentityLoggerAdapter(new TestIdentityLogger(LoggerHelper.GetEventLogLevel(logLevel)), Guid.Empty, null, null, enablePiiLogging);
        }

        [TestMethod()]
        public void IdentityLoggerConstructorComponentTest()
        {
            ILoggerAdapter logger = new IdentityLoggerAdapter(null, Guid.Empty, "", "", false);
            Assert.AreEqual(string.Empty, logger.ClientName);
            Assert.AreEqual(string.Empty, logger.ClientVersion);
            logger = new IdentityLoggerAdapter(null, Guid.Empty, "comp1", "", false);
            Assert.AreEqual("comp1", logger.ClientName);
            logger = new IdentityLoggerAdapter(null, Guid.Empty, "comp1", "version1", false);
            Assert.AreEqual("comp1", logger.ClientName);
            Assert.AreEqual("version1", logger.ClientVersion);
        }

        [TestMethod()]
        public void LegacyLoggerConstructorComponentTest()
        {
            ILoggerAdapter logger = new CallbackIdentityLoggerAdapter(Guid.Empty, "", "", LogLevel.Always, false, false, null);
            Assert.AreEqual(string.Empty, logger.ClientName);
            Assert.AreEqual(string.Empty, logger.ClientVersion);
            logger = new CallbackIdentityLoggerAdapter(Guid.Empty, "comp1", null, LogLevel.Always, false, false, null);
            Assert.AreEqual("comp1", logger.ClientName);
            logger = new CallbackIdentityLoggerAdapter(Guid.Empty, "comp1", "version1", LogLevel.Always, false, false, null);
            Assert.AreEqual("comp1", logger.ClientName);
            Assert.AreEqual("version1", logger.ClientVersion);
        }

        [TestMethod()]
        [DataRow(LogLevel.Always, true)]
        [DataRow(LogLevel.Error, true)]
        [DataRow(LogLevel.Warning, true)]
        [DataRow(LogLevel.Info, true)]
        [DataRow(LogLevel.Verbose, true)]
        public void CallbackLoggerTest(LogLevel level, bool UseLegaccyLogger)
        {
            ILoggerAdapter logger = CreateLogger(level, false, UseLegaccyLogger);
            var counter = 0;
            var validationCounter = 1;
            var levelToValidate = LogLevel.Always;
            Action incrementCounter = () => {

                if (level > levelToValidate)
                {
                    validationCounter++;
                }

                levelToValidate++;
            };

            _callback.When(x => x(LogLevel.Always, Arg.Any<string>(), false)).Do(_ => counter++);
            logger.Always(TestConstants.TestMessage);
            Assert.AreEqual(validationCounter, counter);
            _callback.Received().Invoke(Arg.Is((LogLevel)validationCounter - 2), Arg.Any<string>(), Arg.Is(false));

            incrementCounter.Invoke();

            _callback.When(x => x(LogLevel.Error, Arg.Any<string>(), false)).Do(_ => counter++);
            logger.Error(TestConstants.TestMessage);
            Assert.AreEqual(validationCounter, counter);
            _callback.Received().Invoke(Arg.Is((LogLevel)validationCounter - 2), Arg.Any<string>(), Arg.Is(false));

            incrementCounter.Invoke();

            _callback.When(x => x(LogLevel.Warning, Arg.Any<string>(), false)).Do(_ => counter++);
            logger.Warning(TestConstants.TestMessage);
            Assert.AreEqual(validationCounter, counter);
            _callback.Received().Invoke(Arg.Is((LogLevel)validationCounter - 2), Arg.Any<string>(), Arg.Is(false));

            incrementCounter.Invoke();

            _callback.When(x => x(LogLevel.Info, Arg.Any<string>(), false)).Do(_ => counter++);
            logger.Info(TestConstants.TestMessage);
            Assert.AreEqual(validationCounter, counter);

            incrementCounter.Invoke();

            _callback.When(x => x(LogLevel.Verbose, Arg.Any<string>(), false)).Do(_ => counter++);
            logger.Verbose(()=>TestConstants.TestMessage);
            Assert.AreEqual(validationCounter, counter);
        }

        [TestMethod()]
        [DataRow(LogLevel.Always, true)]
        [DataRow(LogLevel.Error, true)]
        [DataRow(LogLevel.Warning, true)]
        [DataRow(LogLevel.Info, true)]
        [DataRow(LogLevel.Verbose, true)]
        public void CallbackTestLoggersPii(LogLevel level, bool UseLegaccyLogger)
        {
            ILoggerAdapter logger = CreateLogger(level, true, UseLegaccyLogger);
            var counter = 0;
            var validationCounter = 1;
            var levelToValidate = LogLevel.Always;
            Action incrementCounter = () => {

                if (level > levelToValidate)
                {
                    validationCounter++;
                }

                levelToValidate++;
            };

            _callback.When(x => x(LogLevel.Always, Arg.Any<string>(), true)).Do(_ => counter++);
            logger.AlwaysPii(TestConstants.TestMessage, string.Empty);
            Assert.AreEqual(validationCounter, counter);

            incrementCounter.Invoke();

            _callback.When(x => x(LogLevel.Error, Arg.Any<string>(), true)).Do(_ => counter++);
            logger.ErrorPii(new ArgumentException(TestConstants.TestMessage));
            Assert.AreEqual(validationCounter, counter);

            incrementCounter.Invoke();

            _callback.When(x => x(LogLevel.Warning, Arg.Any<string>(), true)).Do(_ => counter++);
            logger.WarningPii(TestConstants.TestMessage, string.Empty);
            Assert.AreEqual(validationCounter, counter);

            incrementCounter.Invoke();

            _callback.When(x => x(LogLevel.Info, Arg.Any<string>(), true)).Do(_ => counter++);
            logger.InfoPii(TestConstants.TestMessage, string.Empty);
            Assert.AreEqual(validationCounter, counter);

            incrementCounter.Invoke();

            _callback.When(x => x(LogLevel.Verbose, Arg.Any<string>(), true)).Do(_ => counter++);
            logger.VerbosePii(() => TestConstants.TestMessage,()=> string.Empty);
            Assert.AreEqual(validationCounter, counter);
        }

        [TestMethod]
        public void LogApiWithProducerDoesNotConcatenateStrings()
        {
            ILoggerAdapter logger = CreateLogger(LogLevel.Warning, true, false);

            logger.Verbose(() =>
            {
                Assert.Fail("Not expecting this function pointer to execute");
                return "";
            });

            logger.VerbosePii(() =>
            {
                Assert.Fail("Not expecting this function pointer to execute");
                return "";
            },
            () =>
            {
                Assert.Fail("Not expecting this function pointer to execute");
                return "";
            }
            );
            logger.Info(() =>
            {
                Assert.Fail("Not expecting this function pointer to execute");
                return "";
            });

            logger.InfoPii(() =>
            {
                Assert.Fail("Not expecting this function pointer to execute");
                return "";
            },
            () =>
            {
                Assert.Fail("Not expecting this function pointer to execute");
                return "";
            }
            );

            ILoggerAdapter logger2 = CreateLogger(LogLevel.Verbose, true, false);

            bool executed = false;
            logger2.Verbose(() =>
            {
                executed = true;
                return "";
            });

            Assert.IsTrue(executed, "Expected the string generator to execute because the log is set to verbose");

        }

        [TestMethod]
        public void IsEnabled()
        {
            var infoLoggerWithCallback = new CallbackIdentityLoggerAdapter(Guid.Empty, null, null, LogLevel.Info, true, true, _callback);
            Assert.IsTrue(infoLoggerWithCallback.IsLoggingEnabled(LogLevel.Info));
            Assert.IsTrue(infoLoggerWithCallback.IsLoggingEnabled(LogLevel.Always));
            Assert.IsTrue(infoLoggerWithCallback.IsLoggingEnabled(LogLevel.Error));
            Assert.IsTrue(infoLoggerWithCallback.IsLoggingEnabled(LogLevel.Warning));
            Assert.IsFalse(infoLoggerWithCallback.IsLoggingEnabled(LogLevel.Verbose));

            var loggerNoCallback = new CallbackIdentityLoggerAdapter(Guid.Empty, null, null, LogLevel.Warning, true, true, null);
            Assert.IsFalse(loggerNoCallback.IsLoggingEnabled(LogLevel.Info));
            Assert.IsFalse(loggerNoCallback.IsLoggingEnabled(LogLevel.Always));
            Assert.IsFalse(loggerNoCallback.IsLoggingEnabled(LogLevel.Error));
            Assert.IsFalse(loggerNoCallback.IsLoggingEnabled(LogLevel.Warning));
            Assert.IsFalse(loggerNoCallback.IsLoggingEnabled(LogLevel.Verbose));

            var IdentityLogger = CreateLogger(LogLevel.Warning);
            Assert.IsFalse(IdentityLogger.IsLoggingEnabled(LogLevel.Info));
            Assert.IsTrue(IdentityLogger.IsLoggingEnabled(LogLevel.Always));
            Assert.IsTrue(IdentityLogger.IsLoggingEnabled(LogLevel.Error));
            Assert.IsTrue(IdentityLogger.IsLoggingEnabled(LogLevel.Warning));
            Assert.IsFalse(IdentityLogger.IsLoggingEnabled(LogLevel.Verbose));
        }

        [TestMethod]
        [Description("LogCallback is public API. If its signature needs to change, it is a breaking change.")]
        public void PublicApi()
        {
            LogCallback callback = (lvl, msg, isPii) =>
            {
#pragma warning disable CS0183 // let it be for the test 
                Assert.IsTrue(lvl is LogLevel);
                Assert.IsTrue(msg is string);
                Assert.IsTrue(isPii is bool);
#pragma warning restore CS0183 //
            };
        }

        [TestMethod]
        public async Task IdentityLoggerOverridesLegacyLoggerTestAsync()
        {
            using (var httpManager = new MockHttpManager())
            {
                TestIdentityLogger testLogger = new TestIdentityLogger();

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var app = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithClientSecret("secret")
#pragma warning restore CS0618
                    .WithLogging(testLogger, false)
                    .WithLogging((_, _, _) => { Assert.Fail("MSAL should not use the logging callback"); })
                    .WithHttpManager(httpManager)
                    .BuildConcrete();

                httpManager.AddInstanceDiscoveryMockHandler();
                httpManager.AddSuccessTokenResponseMockHandlerForPost();

                var result = await app
                    .AcquireTokenByAuthorizationCode(TestConstants.s_scope, "some-code")
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.IsNotNull(result);
                Assert.Contains("AcquireTokenByAuthorizationCode", testLogger.StringBuilder.ToString());
            }
        }

        [TestMethod]
        [DataRow(false, false)]
        [DataRow(true, false)]
        [DataRow(false, true)]
        [DataRow(true, true)]
        public async Task ExternalMsalLoggerTestAsync(bool piiLogging, bool useCallback)
        {
            using (var httpManager = new MockHttpManager())
            {
                TestIdentityLogger testLogger = new TestIdentityLogger();
                StringBuilder stringBuilder;

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var appBuilder = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithClientSecret("secret")
#pragma warning restore CS0618
                    .WithHttpManager(httpManager);

                if (useCallback)
                {
                    stringBuilder = new StringBuilder();
                    appBuilder.WithLogging(
                         (_, message, _) => { stringBuilder.AppendLine(message); }, LogLevel.Verbose, piiLogging);
                }
                else
                {
                    stringBuilder = testLogger.StringBuilder;
                    appBuilder.WithExperimentalFeatures()
                    .WithLogging(testLogger, piiLogging);
                }

                var app = appBuilder.BuildConcrete();
                app.UserTokenCache.SetBeforeAccess(BeforeCacheAccessWithLogging);
                app.UserTokenCache.SetAfterAccess(AfterCacheAccessWithLogging);

                httpManager.AddInstanceDiscoveryMockHandler();
                httpManager.AddSuccessTokenResponseMockHandlerForPost();

                var result = await app
                    .AcquireTokenByAuthorizationCode(TestConstants.s_scope, "some-code")
                    .ExecuteAsync(CancellationToken.None)
                    .ConfigureAwait(false);

                Assert.IsNotNull(result);

                if (piiLogging)
                {
                    Assert.Contains(TestConstants.PiiSerializeLogMessage, stringBuilder.ToString());
                    Assert.Contains(TestConstants.PiiDeserializeLogMessage, stringBuilder.ToString());
                }
                else
                {
                    Assert.Contains(TestConstants.SerializeLogMessage, stringBuilder.ToString());
                    Assert.Contains(TestConstants.DeserializeLogMessage, stringBuilder.ToString());
                }
            }
        }

        [TestMethod]
        public async Task NullExternalMsalLoggerTestAsync()
        {
#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
            var app = ConfidentialClientApplicationBuilder
                .Create(TestConstants.ClientId)
                .WithClientSecret("secret")
#pragma warning restore CS0618
                .WithExperimentalFeatures()
                .BuildConcrete();

            TokenCacheHelper.PopulateCache(app.UserTokenCacheInternal.Accessor);

            app.UserTokenCache.SetBeforeAccess(BeforeCacheAccessWithLogging);
            app.UserTokenCache.SetAfterAccess(AfterCacheAccessWithLogging);

            var result = await app.GetAccountsAsync().ConfigureAwait(false);

            Assert.IsNotNull(result);

        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public async Task ClaimsChallengeErrorLogged_Test(bool piiLogging)
        {
            using (var httpManager = new MockHttpManager())
            {
                TestIdentityLogger testLogger = new TestIdentityLogger();
                StringBuilder stringBuilder;

#pragma warning disable CS0618 // Intentionally exercise legacy secret authentication.
                var appBuilder = ConfidentialClientApplicationBuilder
                    .Create(TestConstants.ClientId)
                    .WithClientSecret("secret")
#pragma warning restore CS0618
                    .WithHttpManager(httpManager);

                    stringBuilder = testLogger.StringBuilder;
                    appBuilder.WithLogging(testLogger, piiLogging);

                httpManager.AddInstanceDiscoveryMockHandler();
                httpManager.AddMockHandler(
                    new MockHttpMessageHandler
                    {
                        ExpectedMethod = HttpMethod.Post,
                        ResponseMessage = MockHelpers.CreateInvalidGrantTokenResponseMessage(claims: TestConstants.ClaimsChallenge)
                    });

                var app = appBuilder.Build();

                var ex = await Assert.ThrowsAsync<MsalClaimsChallengeException>(async () =>
                {
                    await app.AcquireTokenForClient(TestConstants.s_scope).ExecuteAsync().ConfigureAwait(false);
                }).ConfigureAwait(false);

                Assert.Contains(MsalErrorMessage.ClaimsChallenge, stringBuilder.ToString());
            }
        }

        private void BeforeCacheAccessWithLogging(TokenCacheNotificationArgs args)
        {
            Assert.IsNotNull(args.IdentityLogger);

            LogEntry entry = new LogEntry();

            if (args.PiiLoggingEnabled)
            {
                entry.Message = TestConstants.PiiDeserializeLogMessage;
            }
            else
            {
                entry.Message = TestConstants.DeserializeLogMessage;
            }

            args.IdentityLogger.Log(entry);
        }

        private void AfterCacheAccessWithLogging(TokenCacheNotificationArgs args)
        {
            Assert.IsNotNull(args.IdentityLogger);

            LogEntry entry = new LogEntry();

            if (args.PiiLoggingEnabled)
            {
                entry.Message = TestConstants.PiiSerializeLogMessage;
            }
            else
            {
                entry.Message = TestConstants.SerializeLogMessage;
            }

            args.IdentityLogger.Log(entry);
        }

        private const string TaggedOpaqueToken = "AQABCQEAAAAdDD7nRXZvU3RzQXJ0aWZhY3RzDQAAAAAAwEvgQ_kqa0hyAA";

        private static string GetPiiLoggedOutput(Action<ILoggerAdapter> logAction)
        {
            var testLogger = new TestIdentityLogger();
            ILoggerAdapter logger = new IdentityLoggerAdapter(testLogger, Guid.Empty, null, null, enablePiiLogging: true);
            logAction(logger);
            return testLogger.StringBuilder.ToString();
        }

        [TestMethod]
        [Description("Exception messages that carry an ESTS-tagged opaque token must be scrubbed before logging.")]
        public void ErrorPii_Exception_WithTaggedToken_IsScrubbed()
        {
            // Arrange
            var exception = new MsalServiceException("some_error", "server rejected the request")
            {
                ResponseBody = "{\"error\":\"invalid_grant\",\"opaque\":\"" + TaggedOpaqueToken + "\"}"
            };

            // Act
            string output = GetPiiLoggedOutput(logger => logger.ErrorPii(exception));

            // Assert
            Assert.Contains(TokenScrubber.Placeholder, output);
            Assert.DoesNotContain("RXZvU3RzQXJ0aWZhY3Rz", output);
            Assert.DoesNotContain(TaggedOpaqueToken, output);
        }

        [TestMethod]
        [Description("Info-level exception logging must also scrub ESTS-tagged opaque tokens.")]
        public void InfoPii_Exception_WithTaggedToken_IsScrubbed()
        {
            // Arrange
            var exception = new MsalServiceException("some_error", "server rejected the request")
            {
                ResponseBody = "{\"opaque\":\"" + TaggedOpaqueToken + "\"}"
            };

            // Act
            string output = GetPiiLoggedOutput(logger => logger.InfoPii(exception));

            // Assert
            Assert.Contains(TokenScrubber.Placeholder, output);
            Assert.DoesNotContain("RXZvU3RzQXJ0aWZhY3Rz", output);
        }

        [TestMethod]
        [Description("Warning-level exception logging must also scrub ESTS-tagged opaque tokens.")]
        public void WarningPii_Exception_WithTaggedToken_IsScrubbed()
        {
            // Arrange
            var exception = new MsalServiceException("some_error", "server rejected the request")
            {
                ResponseBody = "{\"opaque\":\"" + TaggedOpaqueToken + "\"}"
            };

            // Act
            string output = GetPiiLoggedOutput(logger => logger.WarningPii(exception));

            // Assert
            Assert.Contains(TokenScrubber.Placeholder, output);
            Assert.DoesNotContain("RXZvU3RzQXJ0aWZhY3Rz", output);
        }

        [TestMethod]
        [Description("Tactical scope: ordinary (non-exception, non-ESTS) log messages are NOT scrubbed.")]
        public void InfoPii_PlainMessage_WithTaggedToken_IsNotScrubbed()
        {
            // Arrange
            string message = "diagnostic value " + TaggedOpaqueToken;

            // Act
            string output = GetPiiLoggedOutput(logger => logger.InfoPii(message, string.Empty));

            // Assert
            Assert.Contains(TaggedOpaqueToken, output);
            Assert.DoesNotContain(TokenScrubber.Placeholder, output);
        }
      
    }
}
