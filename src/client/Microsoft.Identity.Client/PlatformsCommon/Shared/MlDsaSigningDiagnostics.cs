// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Threading;

namespace Microsoft.Identity.Client.PlatformsCommon.Shared
{
    internal static class MlDsaSigningDiagnostics
    {
        private static readonly AsyncLocal<Action<string, int>> s_observer = new AsyncLocal<Action<string, int>>();

        internal static Action<string, int> Observer
        {
            get => s_observer.Value;
            set => s_observer.Value = value;
        }

        internal static void Notify(string stage, int error = 0)
        {
            try
            {
                // Test diagnostics carry no credential data and must never change signing or fallback behavior.
                s_observer.Value?.Invoke(stage, error);
            }
            catch (Exception)
            {
            }
        }
    }
}
