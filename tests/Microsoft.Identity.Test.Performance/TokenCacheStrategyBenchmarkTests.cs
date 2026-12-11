// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Threading.Tasks;
using Microsoft.Identity.Client;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Microsoft.Identity.Test.Performance
{
    [TestClass]
    public class TokenCacheStrategyBenchmarkTests
    {
        [TestMethod]
        [DataRow(1)]
        [DataRow(10)]
        [DataRow(100)]
        public async Task SetupValidatesHitsMissesRefreshAndPersistenceAsync(int tokensPerPartition)
        {
            // Arrange
            var benchmark = new TokenCacheStrategyBenchmarks { TokensPerPartition = tokensPerPartition };
            try
            {
                // Act: setup verifies request, MSAL-call, and persistence counts after each acquisition.
                await benchmark.SetupAsync().ConfigureAwait(false);

                // Assert
                var result = await benchmark.ExternalWarmHit().ConfigureAwait(false);
                Assert.IsTrue(result.ExpiresOn > System.DateTimeOffset.UtcNow);
            }

            finally
            {
                benchmark.Cleanup();
            }
        }

        [TestMethod]
        public async Task RefillIterationsDoNotBecomeCacheHitsAsync()
        {
            // Arrange
            var benchmark = new TokenCacheStrategyBenchmarks { TokensPerPartition = 10 };
            try
            {
                await benchmark.SetupAsync().ConfigureAwait(false);
                var operations = new (Action Reset, Func<Task<AuthenticationResult>> Acquire)[]
                {
                    (benchmark.ResetCacheMiss, benchmark.JsonCacheMiss),
                    (benchmark.ResetCacheMiss, benchmark.SnapshotCacheMiss),
                    (benchmark.ResetCacheMiss, benchmark.ExternalCacheMiss),
                    (benchmark.ResetExpiredCache, benchmark.JsonExpiredRefresh),
                    (benchmark.ResetExpiredCache, benchmark.SnapshotExpiredRefresh),
                    (benchmark.ResetExpiredCache, benchmark.ExternalExpiredRefresh)
                };
                foreach (var operation in operations)
                {
                    for (int iteration = 0; iteration < 2; iteration++)
                    {
                        operation.Reset();

                        // Act
                        await operation.Acquire().ConfigureAwait(false);

                        // Assert
                        benchmark.VerifyRefillIteration();
                    }
                }
            }
            finally
            {
                benchmark.Cleanup();
            }
        }
    }
}
