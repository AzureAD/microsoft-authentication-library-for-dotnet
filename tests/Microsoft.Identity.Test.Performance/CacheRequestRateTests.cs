using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Microsoft.Identity.Test.Performance
{
    internal static class CacheRequestRateTests
    {
        internal static async Task RunAsync(string[] args)
        {
            if (args.Length < 2)
            {
                throw new ArgumentException("Supply a report directory after --cache-request-rate.");
            }
            bool smoke = args.Contains("--smoke", StringComparer.Ordinal);
            string directory = Path.GetFullPath(args[1]);
            Directory.CreateDirectory(directory);
            int seconds = smoke ? 1 : 30;
            int warmupSeconds = smoke ? 1 : 5;
            int[] sizes = smoke ? new[] { 10 } : new[] { 10, 100, 1000, 10000 };
            int[] rates = smoke ? new[] { 100 } : new[] { 100, 1000 };
#if IDJAG_SCOPE_POLICY
            string[] scenarios = { "Ordinary", "OrdinaryMixed", "IdJagMixed" };
#else
            string[] scenarios = { "Ordinary" };
#endif
            var results = new List<object>();
            foreach (int size in sizes)
            {
                foreach (int rate in rates)
                {
                    foreach (string scenario in scenarios)
                    {
                        var cache = new TokenCacheLookupStorageBenchmarks { CacheSize = (1, size), Scenario = scenario };
                        try
                        {
                            await cache.SetupAsync().ConfigureAwait(false);
                            await MeasureAsync(cache, rate, warmupSeconds).ConfigureAwait(false);
                            var measurement = await MeasureAsync(cache, rate, seconds).ConfigureAwait(false);
                            var result = new
                            {
                                Operation = "LookupHitAsync",
                                Scenario = scenario,
                                CacheSizePerKind = size,
                                TotalAccessTokenEntries = size * (scenario == "Ordinary" ? 1 : 2),
                                RequestedRequestsPerSecond = rate,
                                DurationSeconds = seconds,
                                WarmupSeconds = warmupSeconds,
                                WorkerCount = measurement.WorkerCount,
                                PacingTickMilliseconds = 5,
                                RequestedCount = measurement.ExecutionTicks.Length,
                                CompletedCount = measurement.CompletedCount,
                                ErrorCount = measurement.ErrorCount,
                                CompletedWithinWindow = measurement.CompletedWithinWindow,
                                AchievedRequestsPerSecond = measurement.CompletedCount / Math.Max(seconds, measurement.ElapsedSeconds),
                                TargetMet = measurement.ErrorCount == 0 && measurement.CompletedWithinWindow >= rate * seconds * 0.98,
                                ExecutionMicroseconds = Describe(measurement.ExecutionTicks),
                                SchedulingDelayMicroseconds = Describe(measurement.SchedulingTicks),
                                QueueDelayMicroseconds = Describe(measurement.QueueTicks),
                                ScheduledToCompletionMicroseconds = Describe(measurement.EndToEndTicks),
                                PercentileDefinition = "nearest-rank over individual completed request samples",
                                Runtime = RuntimeInformation.FrameworkDescription,
                                OperatingSystem = RuntimeInformation.OSDescription,
                                Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                                ProcessorCount = Environment.ProcessorCount,
                                StopwatchFrequency = Stopwatch.Frequency
                            };
                            results.Add(result);
                            string name = $"{scenario}-size-{size}-rate-{rate}";
                            await File.WriteAllTextAsync(Path.Combine(directory, name + ".json"), JsonSerializer.Serialize(new
                            {
                                Result = result,
                                measurement.ExecutionTicks,
                                measurement.SchedulingTicks,
                                measurement.QueueTicks,
                                measurement.EndToEndTicks
                            })).ConfigureAwait(false);
                            Console.WriteLine(JsonSerializer.Serialize(result));
                            if (measurement.ErrorCount != 0 || measurement.CompletedCount != rate * seconds)
                            {
                                throw new InvalidOperationException("The rate test did not complete every scheduled cache hit successfully.");
                            }
                        }
                        finally
                        {
                            cache.Cleanup();
                        }
                    }
                }
            }
            await File.WriteAllTextAsync(Path.Combine(directory, "summary.json"),
                JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true })).ConfigureAwait(false);
        }

        private static async Task<Measurement> MeasureAsync(TokenCacheLookupStorageBenchmarks cache, int rate, int seconds)
        {
            int count = checked(rate * seconds);
            int workerCount = Math.Min(8, Math.Max(1, Environment.ProcessorCount));
            var result = new Measurement(count, workerCount);
            var channel = Channel.CreateUnbounded<Arrival>(new UnboundedChannelOptions
            {
                SingleWriter = true,
                SingleReader = workerCount == 1,
                AllowSynchronousContinuations = false
            });
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(seconds + 60));
            long start = Stopwatch.GetTimestamp();
            long windowEnd = start + seconds * Stopwatch.Frequency;
            var workers = new Task[workerCount];
            for (int worker = 0; worker < workerCount; worker++)
            {
                var operation = cache.CreateLookupOperation();
                workers[worker] = Task.Run(async () =>
                {
                    while (await channel.Reader.WaitToReadAsync(timeout.Token).ConfigureAwait(false))
                    {
                        while (channel.Reader.TryRead(out var arrival))
                        {
                            long began = Stopwatch.GetTimestamp();
                            bool success;
                            try
                            {
                                success = await operation().ConfigureAwait(false);
                            }
                            catch
                            {
                                success = false;
                            }
                            long completed = Stopwatch.GetTimestamp();
                            result.ExecutionTicks[arrival.Sequence] = completed - began;
                            result.SchedulingTicks[arrival.Sequence] = arrival.Enqueued - arrival.Scheduled;
                            result.QueueTicks[arrival.Sequence] = began - arrival.Enqueued;
                            result.EndToEndTicks[arrival.Sequence] = completed - arrival.Scheduled;
                            if (!success)
                            {
                                Interlocked.Increment(ref result.ErrorCount);
                            }
                            if (completed <= windowEnd)
                            {
                                Interlocked.Increment(ref result.CompletedWithinWindow);
                            }
                            Interlocked.Increment(ref result.CompletedCount);
                        }
                    }
                }, timeout.Token);
            }
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(5));
            int sequence = 0;
            while (sequence < count)
            {
                long now = Stopwatch.GetTimestamp();
                int due = (int)Math.Min(count, (now - start) * rate / Stopwatch.Frequency + 1);
                while (sequence < due)
                {
                    long scheduled = start + (long)sequence * Stopwatch.Frequency / rate;
                    if (!channel.Writer.TryWrite(new Arrival(sequence, scheduled, Stopwatch.GetTimestamp())))
                    {
                        throw new InvalidOperationException("Unable to enqueue a scheduled request.");
                    }
                    sequence++;
                }
                if (sequence < count)
                {
                    await timer.WaitForNextTickAsync(timeout.Token).ConfigureAwait(false);
                }
            }
            channel.Writer.Complete();
            await Task.WhenAll(workers).WaitAsync(timeout.Token).ConfigureAwait(false);
            result.ElapsedSeconds = (Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency;
            return result;
        }

        private static object Describe(long[] ticks)
        {
            var ordered = (long[])ticks.Clone();
            Array.Sort(ordered);
            double scale = 1000000.0 / Stopwatch.Frequency;
            return new
            {
                P50 = ordered[(int)Math.Ceiling(ordered.Length * 0.50) - 1] * scale,
                P90 = ordered[(int)Math.Ceiling(ordered.Length * 0.90) - 1] * scale,
                P99 = ordered[(int)Math.Ceiling(ordered.Length * 0.99) - 1] * scale,
                Maximum = ordered[ordered.Length - 1] * scale,
                Mean = ordered.Average() * scale
            };
        }

        private readonly struct Arrival
        {
            internal Arrival(int sequence, long scheduled, long enqueued)
            {
                Sequence = sequence;
                Scheduled = scheduled;
                Enqueued = enqueued;
            }
            internal int Sequence { get; }
            internal long Scheduled { get; }
            internal long Enqueued { get; }
        }

        private sealed class Measurement
        {
            internal Measurement(int count, int workers)
            {
                ExecutionTicks = new long[count];
                SchedulingTicks = new long[count];
                QueueTicks = new long[count];
                EndToEndTicks = new long[count];
                WorkerCount = workers;
            }
            internal long[] ExecutionTicks { get; }
            internal long[] SchedulingTicks { get; }
            internal long[] QueueTicks { get; }
            internal long[] EndToEndTicks { get; }
            internal int WorkerCount { get; }
            internal int CompletedCount;
            internal int ErrorCount;
            internal int CompletedWithinWindow;
            internal double ElapsedSeconds;
        }

#if !BENCHMARK_DOTNET
        public static Task Main(string[] args) => RunAsync(args);
#endif
    }
}