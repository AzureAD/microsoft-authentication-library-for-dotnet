// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Microsoft.Identity.Client.Extensions.Msal.Accessors
{
    internal static class FileWithPermissions
    {
        #region Unix specific

        [DllImport("libc", EntryPoint = "mkstemp", SetLastError = true)]
        private static extern int PosixMkstemp([In, Out] byte[] template);

        [DllImport("libc", EntryPoint = "fchmod", SetLastError = true)]
        private static extern int PosixFchmod(SafeFileHandle handle, int mode);

        [DllImport("libc", EntryPoint = "rename", SetLastError = true)]
        private static extern int PosixRename(string source, string destination);

        [DllImport("libc", EntryPoint = "futimens", SetLastError = true)]
        private static extern int PosixFutimens(SafeFileHandle handle, IntPtr times);

        #endregion

        /// <summary>
        /// Creates a new file with "600" permissions (i.e. read / write only by the owner) and writes some data to it.
        /// On Windows, file security is more complex, but an equivalent is achieved.
        /// </summary>
        /// <remarks>
        /// This logic will not work on Mono, see https://github.com/NuGet/NuGet.Client/commit/d62db666c710bf95121fe8f5c6a6cbe01985456f
        /// </remarks>
        /// <exception cref="PlatformNotSupportedException"></exception>
        public static void WriteToNewFileWithOwnerRWPermissions(string path, byte[] data, TraceSourceLogger logger)
        {

            if (SharedUtilities.IsWindowsPlatform())
            {
                WriteToNewFileWithOwnerRWPermissionsWindows(path, data);
            }
            else if (SharedUtilities.IsMacPlatform() || SharedUtilities.IsLinuxPlatform())
            {
                WriteToNewFileWithOwnerRWPermissionsUnix(path, data, logger);
            }
            else
            {
                throw new PlatformNotSupportedException();
            }
        }

        /// <summary>
        /// Publish a fresh file so neither the previous permissions nor open handles carry over.
        /// The caller rejects symbolic links. A link that appears later is replaced by rename(2),
        /// never followed.
        /// </summary>
        private static void WriteToNewFileWithOwnerRWPermissionsUnix(string path, byte[] data, TraceSourceLogger logger)
        {
            path = Path.GetFullPath(path);
            byte[] template = Encoding.UTF8.GetBytes(Path.Combine(Path.GetDirectoryName(path), ".msal-XXXXXX") + '\0');
            int fileDescriptor = PosixMkstemp(template);
            if (fileDescriptor == -1)
            {
                throw new IOException($"Cache file creation failed (errno {Marshal.GetLastWin32Error()}).");
            }

            string tempPath = Encoding.UTF8.GetString(template, 0, template.Length - 1);
            bool published = false;
            try
            {
                using var handle = new SafeFileHandle((IntPtr)fileDescriptor, ownsHandle: true);
                // Restore owner access even under a restrictive umask, before writing any bytes.
                if (PosixFchmod(handle, Convert.ToInt32("600", 8)) != 0)
                {
                    throw new IOException($"Setting cache file permissions failed (errno {Marshal.GetLastWin32Error()}).");
                }

                using var stream = new FileStream(handle, FileAccess.Write);
                stream.Write(data, 0, data.Length);
                stream.Flush();
                if (PosixRename(tempPath, path) != 0)
                {
                    throw new IOException($"Cache file replacement failed (errno {Marshal.GetLastWin32Error()}).");
                }

                published = true;
                // Older Linux observers listen for Changed, not Renamed. Touch only the published
                // handle, never reopen the path or retry a committed write on notification failure.
                if (SharedUtilities.IsLinuxPlatform() && PosixFutimens(handle, IntPtr.Zero) != 0)
                {
                    logger.LogWarning($"Cache saved but timestamp update failed (errno {Marshal.GetLastWin32Error()}).");
                }
            }
            finally
            {
                if (!published)
                {
                    File.Delete(tempPath);
                }
            }
        }

        /// <summary>
        /// Windows has a more complex file security system. "600" mode, i.e. read/write for owner translates to this in Windows.
        /// </summary>
        /// <param name="filePath"></param>
        /// <param name="data"></param>
        private static void WriteToNewFileWithOwnerRWPermissionsWindows(string filePath, byte[] data)
        {
            FileSecurity security = new FileSecurity();
            var rights = FileSystemRights.Read | FileSystemRights.Write;

            // https://stackoverflow.com/questions/39480255/c-sharp-how-to-grant-access-only-to-current-user-and-restrict-access-to-others
            security.AddAccessRule(
                new FileSystemAccessRule(
                        WindowsIdentity.GetCurrent().Name,
                        rights,
                        InheritanceFlags.None,
                        PropagationFlags.NoPropagateInherit,
                        AccessControlType.Allow));

            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

            FileStream fs = null;

            try
            {
#if NET45_OR_GREATER
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }

                fs = File.Create(filePath, data.Length, FileOptions.None, security);
#else
                FileInfo info = new FileInfo(filePath);
                fs = info.Create(FileMode.Create, rights, FileShare.Read, data.Length, FileOptions.None, security);
#endif

                fs.Write(data, 0, data.Length);
            }
            finally
            {
                fs?.Dispose();
            }
        }

    }
}
