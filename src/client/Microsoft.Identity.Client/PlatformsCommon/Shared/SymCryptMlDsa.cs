// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Microsoft.Identity.Client.PlatformsCommon.Shared
{
#pragma warning disable SYSLIB5006 // Keep the BCL backport's experimental APIs internal.
    internal static class SymCryptMlDsa
    {
        private const int PrivateKeyFormat = 2;
        private const int PublicKeyFormat = 3;
        private static readonly Lazy<NativeApi> s_api = new Lazy<NativeApi>(() => new NativeApi());
        private static bool SupportsFallback =>
#if NET462
            false;
#else
            true;
#endif

        internal static byte[] Sign(MLDsa key, byte[] certificatePublicKey, byte[] data)
        {
            if (!SupportsFallback)
            {
                throw new NotSupportedException("SymCrypt fallback is not supported by the net462 asset. Use a newer MSAL target for fallback; native ML-DSA signing remains available when the provider supports it.");
            }
            string stage = "export";
            try
            {
#if !NETSTANDARD2_0
                // MLDsaCng is absent from the netstandard reference surface. Export below still
                // goes through the owning provider and never changes its export policy.
                if (key is MLDsaCng cng)
                {
                    using (CngKey providerKey = cng.GetKey())
                    {
                        if ((providerKey.ExportPolicy & (CngExportPolicies.AllowExport | CngExportPolicies.AllowPlaintextExport)) == 0)
                        {
                            throw new CryptographicException("The ML-DSA provider cannot sign and its private key is not exportable.");
                        }
                    }
                }
#endif

                stage = "native_load";
                NativeApi api = s_api.Value;
                stage = "key_import";
                using (SafeMlDsaKey imported = api.Allocate(GetParameters(key.Algorithm)))
                {
                    byte[] privateKey = new byte[key.Algorithm.PrivateKeySizeInBytes];
                    GCHandle pin = GCHandle.Alloc(privateKey, GCHandleType.Pinned);
                    try
                    {
                        // The supported BCL API exports FIPS 204 expanded bytes, not PFX/PKCS#8 or a presumed seed.
                        // It enforces the owning provider's export policy; MSAL never changes that policy.
                        stage = "export";
                        key.ExportMLDsaPrivateKey(privateKey.AsSpan());
                        stage = "key_import";
                        Check(api.SetValue(privateKey, (UIntPtr)privateKey.Length, PrivateKeyFormat, 0, imported), "key_import");
                    }
                    finally
                    {
#if NET8_0_OR_GREATER
                    CryptographicOperations.ZeroMemory(privateKey);
#else
                        Array.Clear(privateKey, 0, privateKey.Length);
#endif
                        pin.Free();
                    }

                    byte[] publicKey = new byte[key.Algorithm.PublicKeySizeInBytes];
                    Check(api.GetValue(imported, publicKey, (UIntPtr)publicKey.Length, PublicKeyFormat, 0), "key_import");
                    if (!publicKey.SequenceEqual(certificatePublicKey))
                    {
                        throw new CryptographicException("The imported ML-DSA private key does not match the certificate's public key.");
                    }

                    byte[] signature = new byte[key.Algorithm.SignatureSizeInBytes];
                    // RFC 9964: pure ML-DSA, complete JWS signing input, empty context, raw signature.
                    stage = "signing";
                    Check(api.Sign(imported, data, (UIntPtr)data.Length, IntPtr.Zero, UIntPtr.Zero, 0,
                        signature, (UIntPtr)signature.Length), "signing");
                    return signature;
                }
            }
            catch (Exception exception) when (exception is not MsalClientException)
            {
                throw Failure(stage, exception);
            }
        }

        internal static string DescribeFailure(string errorCode) => errorCode switch
        {
            "mldsa_symcrypt_platform" => "SymCrypt does not support this operating system; packaged assets target Windows and glibc Linux.",
            "mldsa_symcrypt_architecture" => "SymCrypt has no packaged asset for this process architecture.",
            "mldsa_symcrypt_asset_missing" => "The packaged SymCrypt native asset is missing. Check the application's native asset deployment.",
            "mldsa_symcrypt_native_load" => "The SymCrypt native library could not load. Check its architecture and native dependencies.",
            "mldsa_symcrypt_abi" => "SymCrypt exports or ABI are incompatible with the required 103.13 contract.",
            "mldsa_symcrypt_export" => "The certificate provider denied or does not support private-key export for SymCrypt fallback. Use a provider capable of native ML-DSA signing; do not weaken key protection.",
            "mldsa_symcrypt_key_import" => "SymCrypt could not import a signing key matching the certificate. Check the credential association and compatible native package.",
            "mldsa_symcrypt_signing" => "SymCrypt failed while signing the ML-DSA assertion. Check the native error code and supported package version.",
            _ => "SymCrypt fallback failed unexpectedly."
        };

        internal static string SafeFailureCode(Exception failure)
        {
            if (failure is null)
            { return "none"; }
            if (failure is NotSupportedException)
            { return "unsupported_target"; }
            string code = (failure as MsalClientException)?.ErrorCode;
            return code switch
            {
                "mldsa_symcrypt_platform" or "mldsa_symcrypt_architecture" or "mldsa_symcrypt_asset_missing" or
                "mldsa_symcrypt_native_load" or "mldsa_symcrypt_abi" or "mldsa_symcrypt_export" or
                "mldsa_symcrypt_key_import" or "mldsa_symcrypt_signing" => code,
                _ => "unknown"
            };
        }

        internal static string DescribeFailure(Exception failure)
        {
#if NET462
            if (failure is NotSupportedException)
            {
                return "SymCrypt fallback is not supported by the net462 asset.";
            }
#endif
            string description = DescribeFailure((failure as MsalClientException)?.ErrorCode);
            if (failure.Data["SymCryptNativeError"] is uint nativeError)
            {
                description += " Native error: 0x" + nativeError.ToString("X8", CultureInfo.InvariantCulture) + ".";
            }
            if (failure.InnerException is Win32Exception win32)
            {
                description += " Win32 error: " + win32.NativeErrorCode.ToString(CultureInfo.InvariantCulture) + ".";
            }
            return description;
        }

        private static MsalClientException Failure(string stage, Exception cause = null, uint? nativeError = null)
        {
            string code = "mldsa_symcrypt_" + stage;
            string detail = nativeError.HasValue ? " Native error: 0x" + nativeError.Value.ToString("X8", CultureInfo.InvariantCulture) + "." :
                cause is null ? string.Empty : " HRESULT: 0x" + cause.HResult.ToString("X8", CultureInfo.InvariantCulture) + ".";
            if (cause is Win32Exception win32)
            { detail += " Win32 error: " + win32.NativeErrorCode.ToString(CultureInfo.InvariantCulture) + "."; }
            var failure = new MsalClientException(code, DescribeFailure(code) + detail, cause);
            if (nativeError.HasValue)
            { failure.Data["SymCryptNativeError"] = nativeError.Value; }
            return failure;
        }

        internal static string GetRuntimeIdentifier(bool windows, bool linux, string architecture)
        {
            if (!windows && !linux)
            { throw Failure("platform"); }
            if (architecture != "x64" && architecture != "arm64")
            { throw Failure("architecture"); }
            return (windows ? "win-" : "linux-") + architecture;
        }

        internal static bool IsFullyQualifiedNativePath(string path, bool windows) =>
            !string.IsNullOrEmpty(path) && (windows ?
                (path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' &&
                    (path[2] == '\\' || path[2] == '/')) ||
                path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal) :
                path[0] == '/');

        private static string GetCurrentRuntimeIdentifier(out bool windows)
        {
#if NET462
            // This target lacks RuntimeInformation and is rejected before Lazy initialization.
            windows = false;
            throw new NotSupportedException("SymCrypt fallback requires a newer MSAL target.");
#else
            windows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            string architecture = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "x64",
                Architecture.Arm64 => "arm64",
                _ => "unsupported"
            };
            return GetRuntimeIdentifier(windows, RuntimeInformation.IsOSPlatform(OSPlatform.Linux), architecture);
#endif
        }

        private static int GetParameters(MLDsaAlgorithm algorithm) => algorithm.Name switch
        {
            "ML-DSA-44" => 1,
            "ML-DSA-65" => 2,
            "ML-DSA-87" => 3,
            _ => throw new ArgumentException("Unsupported ML-DSA parameter set.", nameof(algorithm))
        };

        internal static void Check(uint error, string operation)
        {
            if (error != 0)
            {
                throw Failure(operation, nativeError: error);
            }
        }

        private sealed class SafeMlDsaKey : SafeHandleZeroOrMinusOneIsInvalid
        {
            private readonly FreeKey _free;

            internal SafeMlDsaKey(IntPtr handle, FreeKey free) : base(true)
            {
                _free = free;
                SetHandle(handle);
            }

            protected override bool ReleaseHandle()
            {
                _free(handle);
                return true;
            }
        }

        // ABI: microsoft/SymCrypt v103.13.0, inc/symcrypt.h and module exports.
        // Delegates and the loaded module live for the process; private-key handles do not.
        private sealed class NativeApi
        {
            private readonly AllocateKey _allocate;
            private readonly FreeKey _free;

            internal readonly ImportKey SetValue;
            internal readonly ExportKey GetValue;
            internal readonly SignData Sign;

            internal NativeApi()
            {
                string rid = GetCurrentRuntimeIdentifier(out bool windows);
                string fileName = windows ? "symcrypt.dll" : "libsymcrypt.so";
                string path = null;
#if NET8_0_OR_GREATER || NETSTANDARD2_0
                // The host supplies absolute native probe directories, including single-file extraction.
                // Load an absolute asset from those directories; a bare-name load can fall through to
                // ambient OS search paths on Unix, even with DllImportSearchPath restrictions.
                foreach (string directory in ((string)AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") ?? string.Empty)
                    .Split(new[] { Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (IsFullyQualifiedNativePath(directory, windows))
                    {
                        string candidate = FindAsset(Path.GetFullPath(directory), rid, fileName);
                        if (candidate is not null)
                        {
                            path = candidate;
                            break;
                        }
                    }
                }
#endif
                path ??= FindAsset(AppContext.BaseDirectory, rid, fileName);
#if NETFRAMEWORK
                if (path is null)
                {
                    // Framework shadow-copies managed assemblies, not their native assets.
                    // Use configured original private-bin directories, never the shadow cache or working directory.
                    string applicationBase = Path.GetFullPath(AppContext.BaseDirectory)
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    foreach (string entry in (AppDomain.CurrentDomain.RelativeSearchPath ?? string.Empty)
                        .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        bool rooted = Path.IsPathRooted(entry);
                        bool absolute = (entry.Length >= 3 && char.IsLetter(entry[0]) && entry[1] == ':' &&
                            (entry[2] == '\\' || entry[2] == '/')) ||
                            entry.StartsWith(@"\\", StringComparison.Ordinal) || entry.StartsWith("//", StringComparison.Ordinal);
                        // A drive-relative or current-drive-rooted entry depends on ambient process state.
                        if (rooted && !absolute)
                        {
                            continue;
                        }

                        string directory = Path.GetFullPath(rooted ? entry : Path.Combine(applicationBase, entry));
                        string boundedDirectory = directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                            + Path.DirectorySeparatorChar;
                        if (!boundedDirectory.StartsWith(applicationBase, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        path = FindAsset(directory, rid, fileName);
                        if (path is not null)
                        {
                            break;
                        }
                    }
                }
#endif
                if (path is null)
                {
                    throw Failure("asset_missing");
                }

                IntPtr module;
                try
                {
                    if (windows)
                    {
                        module = WindowsNativeLibrary.Load(path, 0x00000100 | 0x00000800); // DLL directory and System32 only.
                    }
                    else
                    {
#if NET8_0_OR_GREATER
                        module = NativeLibrary.Load(path);
#else
                        module = Dlopen(path, 2); // RTLD_NOW | RTLD_LOCAL, absolute application-owned path.
#endif
                    }
                    if (module == IntPtr.Zero)
                    {
                        throw new DllNotFoundException();
                    }
                }
                catch (Exception exception) { throw Failure("native_load", exception); }

                T Bind<T>(string name) where T : Delegate
                {
                    try
                    {
                        IntPtr address;
                        if (windows)
                        {
                            address = GetProcAddress(module, name);
                        }
                        else
                        {
#if NET8_0_OR_GREATER
                            address = NativeLibrary.GetExport(module, name);
#else
                            address = Dlsym(module, name);
#endif
                        }
                        if (address == IntPtr.Zero)
                        {
                            throw new EntryPointNotFoundException("The packaged SymCrypt asset does not export " + name + ".");
                        }
                        return Marshal.GetDelegateForFunctionPointer<T>(address);
                    }
                    catch (Exception exception) { throw Failure("abi", exception); }
                }

                Check(Bind<Initialize>("SymCryptModuleInitEx")(103, 13), "abi");
                _allocate = Bind<AllocateKey>("SymCryptMlDsakeyAllocate");
                _free = Bind<FreeKey>("SymCryptMlDsakeyFree");
                SetValue = Bind<ImportKey>("SymCryptMlDsakeySetValue");
                GetValue = Bind<ExportKey>("SymCryptMlDsakeyGetValue");
                Sign = Bind<SignData>("SymCryptMlDsaSign");
            }

            internal SafeMlDsaKey Allocate(int parameters)
            {
                IntPtr key = _allocate(parameters);
                if (key == IntPtr.Zero)
                {
                    throw new OutOfMemoryException("SymCrypt could not allocate an ML-DSA key.");
                }
                return new SafeMlDsaKey(key, _free);
            }

            private static string FindAsset(string directory, string rid, string fileName)
            {
                string path = Path.Combine(directory, "runtimes", rid, "native", fileName);
                if (!File.Exists(path))
                {
                    // Runtime-specific publish can flatten the native asset.
                    path = Path.Combine(directory, fileName);
                }
                return File.Exists(path) ? path : null;
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);

#if !NET8_0_OR_GREATER
        [DllImport("libdl.so.2", EntryPoint = "dlopen", CharSet = CharSet.Ansi)]
        private static extern IntPtr Dlopen(string path, int flags);

        [DllImport("libdl.so.2", EntryPoint = "dlsym", CharSet = CharSet.Ansi)]
        private static extern IntPtr Dlsym(IntPtr module, string name);
#endif

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint Initialize(uint api, uint minor);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr AllocateKey(int parameters);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void FreeKey(IntPtr key);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint ImportKey([In] byte[] source, UIntPtr size, int format, uint flags, SafeMlDsaKey key);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint ExportKey(SafeMlDsaKey key, [Out] byte[] destination, UIntPtr size, int format, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate uint SignData(SafeMlDsaKey key, [In] byte[] data, UIntPtr size, IntPtr context, UIntPtr contextSize,
            uint flags, [Out] byte[] signature, UIntPtr signatureSize);
    }
#pragma warning restore SYSLIB5006
}
