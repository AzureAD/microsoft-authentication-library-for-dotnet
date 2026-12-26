// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Microsoft.Identity.Client.Extensions.Msal
{
    internal static class CacheDirectory
    {
        internal static void Create(string path)
        {
            if (SharedUtilities.IsWindowsPlatform())
            {
                Directory.CreateDirectory(path);
                return;
            }

            // Request 0700 at creation for every missing component, never chmod an existing directory.
            var missing = new System.Collections.Generic.Stack<string>();
            for (var directory = new DirectoryInfo(path); directory is not null && !directory.Exists; directory = directory.Parent)
            {
                missing.Push(directory.FullName);
            }

            while (missing.Count > 0)
            {
                string directory = missing.Pop();
                if (Mkdir(directory, 0x1C0) != 0)
                {
                    int error = Marshal.GetLastWin32Error();
                    const int AlreadyExists = 17;
                    if (error != AlreadyExists || !Directory.Exists(directory))
                    {
                        throw new IOException($"Could not create cache directory (errno {error}).");
                    }
                }
            }
        }

        [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
        private static extern int Mkdir(string path, int mode);
    }
}
