// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Microsoft.Identity.Test.Performance.S2SCache.Harness
{
    /// <summary>
    /// Parses <c>--name value</c> pairs and <c>--flag</c> switches.
    /// </summary>
    internal sealed class Options
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyDictionary<string, string> Values => _values;

        public static Options Parse(IReadOnlyList<string> args)
        {
            var options = new Options();
            for (int i = 0; i < args.Count; i++)
            {
                if (!args[i].StartsWith("--", StringComparison.Ordinal))
                {
                    throw new ArgumentException($"Unexpected argument '{args[i]}'.");
                }

                string name = args[i].Substring(2);
                bool hasValue = i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal);
                options._values[name] = hasValue ? args[++i] : "true";
            }

            return options;
        }

        public bool Flag(string name) => _values.TryGetValue(name, out string value) && bool.Parse(value);

        public string Get(string name, string defaultValue) => _values.TryGetValue(name, out string value) ? value : defaultValue;

        public int GetInt(string name, int defaultValue) =>
            _values.TryGetValue(name, out string value) ? int.Parse(value, CultureInfo.InvariantCulture) : defaultValue;

        public double GetDouble(string name, double defaultValue) =>
            _values.TryGetValue(name, out string value) ? double.Parse(value, CultureInfo.InvariantCulture) : defaultValue;

        public int[] GetInts(string name, int[] defaultValue) =>
            _values.TryGetValue(name, out string value)
                ? value.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(v => int.Parse(v, CultureInfo.InvariantCulture)).ToArray()
                : defaultValue;

        public double[] GetDoubles(string name, double[] defaultValue) =>
            _values.TryGetValue(name, out string value)
                ? value.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray()
                : defaultValue;

        public string[] GetList(string name, string[] defaultValue) =>
            _values.TryGetValue(name, out string value) ? value.Split(',', StringSplitOptions.RemoveEmptyEntries) : defaultValue;
    }
}
