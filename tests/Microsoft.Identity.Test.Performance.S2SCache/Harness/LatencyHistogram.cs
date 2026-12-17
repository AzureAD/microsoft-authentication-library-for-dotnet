// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Numerics;

namespace Microsoft.Identity.Test.Performance.S2SCache.Harness
{
    /// <summary>
    /// Log-linear latency histogram in nanoseconds: exact below 128 ns, then 64 sub-buckets per power of two (~1.6% precision).
    /// Not thread-safe; each worker records into its own instance and instances are merged at the end.
    /// </summary>
    internal sealed class LatencyHistogram
    {
        private const int Linear = 128;
        private const int SubBuckets = 64;
        private const int SubBucketBits = 6;
        private const int BucketCount = Linear + (SubBuckets * 57);

        private readonly long[] _counts = new long[BucketCount];
        private long _max;
        private double _sum;

        public long Count { get; private set; }

        public double MaxNanoseconds => _max;

        public double MeanNanoseconds => Count == 0 ? 0 : _sum / Count;

        public void Record(long nanoseconds)
        {
            if (nanoseconds < 0)
            {
                nanoseconds = 0;
            }

            _counts[Index(nanoseconds)]++;
            Count++;
            _sum += nanoseconds;
            if (nanoseconds > _max)
            {
                _max = nanoseconds;
            }
        }

        public void Add(LatencyHistogram other)
        {
            for (int i = 0; i < BucketCount; i++)
            {
                _counts[i] += other._counts[i];
            }

            Count += other.Count;
            _sum += other._sum;
            _max = Math.Max(_max, other._max);
        }

        public double PercentileNanoseconds(double percentile)
        {
            if (Count == 0)
            {
                return 0;
            }

            long target = Math.Max(1, (long)Math.Ceiling(percentile / 100.0 * Count));
            long seen = 0;
            for (int i = 0; i < BucketCount; i++)
            {
                seen += _counts[i];
                if (seen >= target)
                {
                    return Math.Min(UpperBound(i), _max);
                }
            }

            return _max;
        }

        private static int Index(long value)
        {
            if (value < Linear)
            {
                return (int)value;
            }

            int msb = 63 - BitOperations.LeadingZeroCount((ulong)value);
            int shift = msb - SubBucketBits;
            long top = value >> shift;
            return Linear + ((shift - 1) * SubBuckets) + (int)(top - SubBuckets);
        }

        private static long UpperBound(int index)
        {
            if (index < Linear)
            {
                return index;
            }

            int shift = ((index - Linear) / SubBuckets) + 1;
            long top = ((index - Linear) % SubBuckets) + SubBuckets;
            return ((top + 1) << shift) - 1;
        }
    }
}
