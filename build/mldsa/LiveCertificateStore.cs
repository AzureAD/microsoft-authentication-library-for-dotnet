// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

#if MODERN_RUNTIME
#pragma warning disable SYSLIB0057 // Windows PowerShell 5.1 has no X509CertificateLoader.
#endif
// Windows-only build tooling, also compiled by Windows PowerShell 5.1.
namespace MsalLiveCredentials
{
    public sealed class KeyIdentity
    {
        public string Name;
        public string Provider;
        public bool Machine;
        public uint ProviderType;
    }

    public sealed class PreparedCertificate : IDisposable
    {
        public byte[] Certificate;
        internal byte[] PrivateKey;
        public void Dispose()
        {
            if (PrivateKey != null) { Array.Clear(PrivateKey, 0, PrivateKey.Length); }
        }
    }

    public static class Store
    {
        public const string Provider = "Microsoft Software Key Storage Provider";
        private const string OwnerProperty = "MSAL.LiveCertificate.Owner.v1";
        private const string BorrowersProperty = "MSAL.LiveCertificate.Borrowers.v1";
        private const string DeletionRequestedProperty = "MSAL.LiveCertificate.DeletionRequested.v1";

        // Preflight never persists keys. Persist only one validated leaf under a fresh,
        // journaled name: an opaque persistent PFX import cannot be recovered safely.
        public static PreparedCertificate Prepare(byte[] pfx, string expectedThumbprint)
        {
            GCHandle pinned = GCHandle.Alloc(pfx, GCHandleType.Pinned);
            IntPtr store = IntPtr.Zero;
            IntPtr context = IntPtr.Zero;
            IntPtr selected = IntPtr.Zero;
            try
            {
                Blob blob = new Blob { Size = pfx.Length, Data = pinned.AddrOfPinnedObject() };
                store = PFXImportCertStore(ref blob, null, 0x8201); // NO_PERSIST_KEY | ALWAYS_CNG_KSP | EXPORTABLE
                if (store == IntPtr.Zero) { throw new Win32Exception(Marshal.GetLastWin32Error(), "PFX preflight import failed."); }
                context = CertEnumCertificatesInStore(store, IntPtr.Zero);
                if (context == IntPtr.Zero) { throw new CryptographicException("The PFX contains no certificate."); }
                selected = CertDuplicateCertificateContext(context);
                // Do not construct an X509Certificate2 over this context: newer runtimes
                // can transfer its ephemeral key handle out of the native context.
                var encoded = (CertificateContext)Marshal.PtrToStructure(selected, typeof(CertificateContext));
                byte[] der = new byte[encoded.Length];
                Marshal.Copy(encoded.Encoded, der, 0, der.Length);
                using (SHA1 sha = SHA1.Create())
                {
                    context = CertEnumCertificatesInStore(store, context);
                    if (context != IntPtr.Zero ||
                        !string.Equals(BitConverter.ToString(sha.ComputeHash(der)).Replace("-", ""),
                            expectedThumbprint, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new CryptographicException("Exactly the configured leaf certificate is required.");
                    }
                    IntPtr key = IntPtr.Zero;
                    uint spec;
                    bool release = false;
                    int handleSize = IntPtr.Size;
                    IntPtr handleBuffer = Marshal.AllocHGlobal(handleSize);
                    try
                    {
                        if (CertGetCertificateContextProperty(selected, 78, handleBuffer, ref handleSize))
                        { key = Marshal.ReadIntPtr(handleBuffer); } // CERT_NCRYPT_KEY_HANDLE_PROP_ID
                        else if (!CryptAcquireCertificatePrivateKey(selected, 0x40040, IntPtr.Zero, out key, out spec, out release))
                        { throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot acquire the ephemeral PFX private key."); }
                    }
                    finally { Marshal.FreeHGlobal(handleBuffer); }
                    try
                    {
                        int length;
                        Check(NCryptSetProperty(key, "Export Policy", BitConverter.GetBytes(3), 4, 0));
                        Check(NCryptExportKey(key, IntPtr.Zero, "PKCS8_PRIVATEKEY", IntPtr.Zero, null, 0, out length, 0));
                        byte[] bytes = new byte[length];
                        try
                        {
                            Check(NCryptExportKey(key, IntPtr.Zero, "PKCS8_PRIVATEKEY", IntPtr.Zero, bytes, bytes.Length, out length, 0));
                            return new PreparedCertificate { Certificate = der, PrivateKey = bytes };
                        }
                        catch { Array.Clear(bytes, 0, bytes.Length); throw; }
                    }
                    finally { if (release) { NCryptFreeObject(key); } }
                }
            }
            finally
            {
                if (context != IntPtr.Zero) { CertFreeCertificateContext(context); }
                if (selected != IntPtr.Zero) { CertFreeCertificateContext(selected); }
                if (store != IntPtr.Zero) { CertCloseStore(store, 0); }
                pinned.Free();
            }
        }

        public static void ImportKey(PreparedCertificate certificate, string name, bool machine, string owner)
        {
            IntPtr provider = IntPtr.Zero, key = IntPtr.Zero, buffer = IntPtr.Zero;
            IntPtr keyName = Marshal.StringToHGlobalUni(name);
            try
            {
                Check(NCryptOpenStorageProvider(out provider, Provider, 0));
                var item = new Buffer { Size = (name.Length + 1) * 2, Type = 45, Data = keyName };
                buffer = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(Buffer)));
                Marshal.StructureToPtr(item, buffer, false);
                var descriptor = new BufferDescriptor { Version = 0, Count = 1, Buffers = buffer };
                // No overwrite flag. The intent record exists before this first persistent operation.
                Check(NCryptImportKey(provider, IntPtr.Zero, "PKCS8_PRIVATEKEY", ref descriptor,
                    out key, certificate.PrivateKey, certificate.PrivateKey.Length, 0x400u | (machine ? 0x20u : 0)));
                byte[] ownerBytes = Encoding.UTF8.GetBytes(owner);
                Check(NCryptSetProperty(key, OwnerProperty, ownerBytes, ownerBytes.Length, 0xC0000000));
                Check(NCryptFinalizeKey(key, 0));
            }
            finally
            {
                if (key != IntPtr.Zero) { NCryptFreeObject(key); }
                if (provider != IntPtr.Zero) { NCryptFreeObject(provider); }
                if (buffer != IntPtr.Zero) { Marshal.FreeHGlobal(buffer); }
                Marshal.FreeHGlobal(keyName);
            }
        }

        public static void AddCertificate(byte[] der, string name, bool machine)
        {
            using (var certificate = new X509Certificate2(der))
            using (var store = new X509Store(StoreName.My, machine ? StoreLocation.LocalMachine : StoreLocation.CurrentUser))
            {
                var info = new ProviderInfo
                {
                    Container = name, Provider = Provider, ProviderType = 0,
                    Flags = machine ? 0x20u : 0, KeySpec = uint.MaxValue
                };
                if (!CertSetCertificateContextProperty(certificate.Handle, 2, 0, ref info)) { throw new Win32Exception(); }
                store.Open(OpenFlags.ReadWrite);
                if (!CertAddCertificateContextToStore(store.StoreHandle, certificate.Handle, 1, IntPtr.Zero))
                { throw new Win32Exception(); } // CERT_STORE_ADD_NEW: never replace a concurrent installation.
            }
        }

        public static KeyIdentity Identity(X509Certificate2 certificate)
        {
            int size = 0;
            if (!CertGetCertificateContextProperty(certificate.Handle, 2, IntPtr.Zero, ref size))
            {
                if (Marshal.GetLastWin32Error() == unchecked((int)0x80092004)) { return null; }
                throw new Win32Exception();
            }
            IntPtr memory = Marshal.AllocHGlobal(size);
            try
            {
                if (!CertGetCertificateContextProperty(certificate.Handle, 2, memory, ref size)) { throw new Win32Exception(); }
                var info = (ProviderInfo)Marshal.PtrToStructure(memory, typeof(ProviderInfo));
                return new KeyIdentity
                {
                    Name = info.Container, Provider = info.Provider,
                    Machine = (info.Flags & 0x20) != 0, ProviderType = info.ProviderType
                };
            }
            finally { Marshal.FreeHGlobal(memory); }
        }

        public static void RequireUsable(X509Certificate2 certificate)
        {
            KeyIdentity identity = Identity(certificate);
            if (identity == null) { throw new CryptographicException("The existing certificate has no persisted private key."); }
            if (identity.ProviderType == 0)
            {
                using (CngKey persisted = CngKey.Open(identity.Name, new CngProvider(identity.Provider),
                    identity.Machine ? CngKeyOpenOptions.MachineKey : CngKeyOpenOptions.None)) { }
            }
            else
            {
                IntPtr provider;
                if (!CryptAcquireContext(out provider, identity.Name, identity.Provider, identity.ProviderType,
                    0x40u | (identity.Machine ? 0x20u : 0))) { throw new Win32Exception(); }
                CryptReleaseContext(provider, 0);
            }
            IntPtr key;
            uint spec;
            bool release;
            if (!CryptAcquireCertificatePrivateKey(certificate.Handle, 0x10044, IntPtr.Zero, out key, out spec, out release))
            {
                throw new CryptographicException("The existing certificate has no accessible matching private key.");
            }
            if (release)
            {
                if (spec == uint.MaxValue) { NCryptFreeObject(key); }
                else { CryptReleaseContext(key, 0); }
            }
        }

        public static bool Exists(string name, bool machine)
        {
            try { using (CngKey key = Open(name, machine)) { return true; } }
            catch (CryptographicException ex)
            {
                if (ex.HResult == unchecked((int)0x80090016)) { return false; } // NTE_BAD_KEYSET only
                throw;
            }
        }

        public static void Delete(string name, bool machine)
        {
            using (CngKey key = Open(name, machine)) { key.Delete(); }
        }

        public static void CommitRecord(string temporary, string path)
        {
            if (File.Exists(path)) { File.Replace(temporary, path, null); }
            else { File.Move(temporary, path); }
        }

        // Store leases on our own keys, not just in an agent-local directory: another
        // job/agent may reuse the same certificate. Never modify externally provisioned keys.
        public static string Borrow(KeyIdentity identity, string job, bool acquire)
        {
            if (identity == null || identity.ProviderType != 0 || identity.Provider != Provider) { return null; }
            if (!acquire && !Exists(identity.Name, identity.Machine)) { return null; }
            using (CngKey key = Open(identity.Name, identity.Machine))
            {
                string owner = GetText(key, OwnerProperty);
                if (owner.Length == 0) { return null; }
                var borrowers = GetText(key, BorrowersProperty).Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();
                borrowers.RemoveAll(value => value == job);
                if (acquire) { borrowers.Add(job); }
                SetText(key, BorrowersProperty, string.Join("\n", borrowers.ToArray()));
                return !acquire && borrowers.Count == 0 && GetText(key, DeletionRequestedProperty) == owner
                    ? owner : null;
            }
        }

        // The last borrower can finish cleanup even after the owner's agent-local journal is gone.
        public static bool RequestDeletion(string name, bool machine, string owner)
        {
            using (CngKey key = Open(name, machine))
            {
                if (GetText(key, OwnerProperty) != owner)
                { throw new InvalidOperationException("The key has a different owner."); }
                SetText(key, DeletionRequestedProperty, owner);
                return GetText(key, BorrowersProperty).Length == 0;
            }
        }

        public static void RequireUnshared(string name, bool machine, string owner)
        {
            using (CngKey key = Open(name, machine))
            {
                string recordedOwner = GetText(key, OwnerProperty);
                if (recordedOwner != owner || GetText(key, BorrowersProperty).Length != 0)
                { throw new InvalidOperationException("The key has a different owner or is still in use by another job."); }
            }
        }

        private static CngKey Open(string name, bool machine)
        {
            return CngKey.Open(name, new CngProvider(Provider), machine ? CngKeyOpenOptions.MachineKey : CngKeyOpenOptions.None);
        }
        private static string GetText(CngKey key, string property)
        {
            byte[] bytes = key.HasProperty(property, CngPropertyOptions.CustomProperty)
                ? key.GetProperty(property, CngPropertyOptions.CustomProperty).GetValue() : null;
            return bytes == null ? "" : Encoding.UTF8.GetString(bytes);
        }
        private static void SetText(CngKey key, string property, string value)
        {
            key.SetProperty(new CngProperty(property, Encoding.UTF8.GetBytes(value),
                CngPropertyOptions.CustomProperty | CngPropertyOptions.Persist));
        }
        private static void Check(int status)
        {
            if (status != 0) { throw new CryptographicException("Windows key provider returned 0x" + status.ToString("X8") + "."); }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Blob { public int Size; public IntPtr Data; }
        [StructLayout(LayoutKind.Sequential)]
        private struct CertificateContext
        {
            public uint Encoding;
            public IntPtr Encoded;
            public int Length;
            public IntPtr Info;
            public IntPtr Store;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct Buffer { public int Size; public int Type; public IntPtr Data; }
        [StructLayout(LayoutKind.Sequential)]
        private struct BufferDescriptor { public int Version; public int Count; public IntPtr Buffers; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProviderInfo
        {
            [MarshalAs(UnmanagedType.LPWStr)] public string Container;
            [MarshalAs(UnmanagedType.LPWStr)] public string Provider;
            public uint ProviderType;
            public uint Flags;
            public uint ParameterCount;
            public IntPtr Parameters;
            public uint KeySpec;
        }
        [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr PFXImportCertStore(ref Blob pfx, string password, uint flags);
        [DllImport("crypt32.dll", SetLastError = true)]
        private static extern IntPtr CertEnumCertificatesInStore(IntPtr store, IntPtr previous);
        [DllImport("crypt32.dll")]
        private static extern bool CertCloseStore(IntPtr store, uint flags);
        [DllImport("crypt32.dll")]
        private static extern bool CertFreeCertificateContext(IntPtr certificate);
        [DllImport("crypt32.dll")]
        private static extern IntPtr CertDuplicateCertificateContext(IntPtr certificate);
        [DllImport("crypt32.dll", SetLastError = true)]
        private static extern bool CertGetCertificateContextProperty(IntPtr certificate, uint property, IntPtr data, ref int size);
        [DllImport("crypt32.dll", SetLastError = true)]
        private static extern bool CertSetCertificateContextProperty(IntPtr certificate, uint property, uint flags, ref ProviderInfo data);
        [DllImport("crypt32.dll", SetLastError = true)]
        private static extern bool CertAddCertificateContextToStore(IntPtr store, IntPtr certificate, uint disposition, IntPtr added);
        [DllImport("crypt32.dll", SetLastError = true)]
        private static extern bool CryptAcquireCertificatePrivateKey(IntPtr certificate, uint flags, IntPtr reserved,
            out IntPtr key, out uint spec, [MarshalAs(UnmanagedType.Bool)] out bool release);
        [DllImport("advapi32.dll")]
        private static extern bool CryptReleaseContext(IntPtr provider, uint flags);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CryptAcquireContext(out IntPtr provider, string container, string name, uint type, uint flags);
        [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)]
        private static extern int NCryptOpenStorageProvider(out IntPtr provider, string name, uint flags);
        [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)]
        private static extern int NCryptExportKey(IntPtr key, IntPtr exportKey, string type, IntPtr parameters,
            byte[] output, int size, out int resultSize, uint flags);
        [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)]
        private static extern int NCryptSetProperty(IntPtr key, string property, byte[] input, int size, uint flags);
        [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)]
        private static extern int NCryptImportKey(IntPtr provider, IntPtr importKey, string type, ref BufferDescriptor parameters,
            out IntPtr key, byte[] input, int size, uint flags);
        [DllImport("ncrypt.dll")]
        private static extern int NCryptFreeObject(IntPtr handle);
        [DllImport("ncrypt.dll")]
        private static extern int NCryptFinalizeKey(IntPtr key, uint flags);
    }
}
