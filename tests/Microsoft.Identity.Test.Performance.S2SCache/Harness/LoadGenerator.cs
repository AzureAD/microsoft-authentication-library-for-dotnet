// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Identity.Test.Performance.S2SCache.Harness
{
    internal sealed class LoadResult
    {
        public LatencyHistogram All { get; } = new LatencyHistogram();

        public LatencyHistogram[] ByCategory { get; set; }

        public long Errors { get; set; }

        public long WrongTokens { get; set; }

        public string FirstError { get; set; }

        public TimeSpan Elapsed { get; set; }
    }

    /// <summary>
    /// Closed-loop load: each caller issues its next request as soon as the previous one completes. Callers yield before
    /// every request so they interleave on the thread pool instead of completing synchronously in a tight loop.
    /// </summary>
    internal static class LoadGenerator
    {
        public const int WrongToken = -1;

        private static readonly double s_nanosecondsPerTick = 1_000_000_000.0 / Stopwatch.Frequency;

        /// <param name="callers">Number of concurrent callers.</param>
        /// <param name="categories">Number of latency categories the operation can report.</param>
        /// <param name="totalRequests">Stop after this many requests; 0 to run for <paramref name="duration"/>.</param>
        /// <param name="duration">Run duration when <paramref name="totalRequests"/> is 0.</param>
        /// <param name="operation">Receives a run-wide sequence number; returns a category or <see cref="WrongToken"/>.</param>
        public static async Task<LoadResult> ClosedLoopAsync(
            int callers,
            int categories,
            long totalRequests,
            TimeSpan duration,
            Func<long, ValueTask<int>> operation)
        {
            var state = new State { Total = totalRequests };
            var workers = new Task<WorkerResult>[callers];
            using var timer = totalRequests > 0
                ? null
                : new Timer(s => Volatile.Write(ref ((State)s).Stop, true), state, duration, Timeout.InfiniteTimeSpan);

            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < callers; i++)
            {
                workers[i] = Task.Run(() => WorkerAsync(state, categories, operation));
            }

            WorkerResult[] results = await Task.WhenAll(workers).ConfigureAwait(false);
            var load = new LoadResult { Elapsed = Stopwatch.GetElapsedTime(start), ByCategory = new LatencyHistogram[categories] };
            for (int c = 0; c < categories; c++)
            {
                load.ByCategory[c] = new LatencyHistogram();
            }

            foreach (WorkerResult result in results)
            {
                for (int c = 0; c < categories; c++)
                {
                    load.ByCategory[c].Add(result.Histograms[c]);
                    load.All.Add(result.Histograms[c]);
                }

                load.Errors += result.Errors;
                load.WrongTokens += result.WrongTokens;
                load.FirstError ??= result.FirstError;
            }

            return load;
        }

        private static async Task<WorkerResult> WorkerAsync(State state, int categories, Func<long, ValueTask<int>> operation)
        {
            var result = new WorkerResult(categories);
            while (!Volatile.Read(ref state.Stop))
            {
                long sequence = Interlocked.Increment(ref state.Next) - 1;
                if (state.Total > 0 && sequence >= state.Total)
                {
                    break;
                }

                await Task.Yield();
                long started = Stopwatch.GetTimestamp();
                int category;
                try
                {
                    category = await operation(sequence).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    result.Errors++;
                    result.FirstError ??= ex.GetType().Name + ": " + ex.Message;
                    continue;
                }

                long elapsed = (long)((Stopwatch.GetTimestamp() - started) * s_nanosecondsPerTick);
                if (category == WrongToken)
                {
                    result.WrongTokens++;
                    continue;
                }

                result.Histograms[category].Record(elapsed);
            }

            return result;
        }

        private sealed class State
        {
            public long Next;
            public long Total;
            public bool Stop;
        }

        private sealed class WorkerResult
        {
            public WorkerResult(int categories)
            {
                Histograms = new LatencyHistogram[categories];
                for (int i = 0; i < categories; i++)
                {
                    Histograms[i] = new LatencyHistogram();
                }
            }

            public LatencyHistogram[] Histograms { get; }

            public long Errors { get; set; }

            public long WrongTokens { get; set; }

            public string FirstError { get; set; }
        }
    }
}
