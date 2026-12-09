// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

#if NETFRAMEWORK
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Microsoft.Identity.Client;

public sealed class FrameworkHostProbe : MarshalByRefObject
{
    internal static int RunHosted(string[] args)
    {
        string applicationBase = Path.GetFullPath(args[1]);
        string mode = args[2];
        string bin = Path.Combine(applicationBase, "bin");
        bool shadowCopy = mode == "shadow-copy";
        bool expectMissing = mode == "outside-bin";
        string outside = applicationBase + "-outside";
        var setup = new AppDomainSetup
        {
            ApplicationBase = applicationBase,
            // ASP.NET hosts can configure an absolute private-bin path.
            PrivateBinPath = shadowCopy ? bin : "unused;bin",
            ConfigurationFile = Path.Combine(bin, "MlDsaValidation.exe.config"),
            ShadowCopyFiles = shadowCopy ? "true" : "false",
            ShadowCopyDirectories = bin,
            CachePath = Path.Combine(applicationBase, "shadow-cache"),
            ApplicationName = "MSAL"
        };
        if (expectMissing)
        {
            string drive = Path.GetPathRoot(outside).Substring(0, 2);
            setup.PrivateBinPath += ";" + outside + ";..\\" + Path.GetFileName(outside) + ";" + drive + ".;" + outside.Substring(2);
        }
        else if (mode == "forward-slashes")
        {
            setup.PrivateBinPath = bin.Replace('\\', '/');
        }
        else if (mode == "dotted-absolute")
        {
            string root = Path.GetPathRoot(bin);
            setup.PrivateBinPath = root + ".\\" + bin.Substring(root.Length);
        }

        AppDomain domain = null;
        string api = "AppDomain.CreateDomain";
        try
        {
            domain = AppDomain.CreateDomain("MSAL packaged Framework host", null, setup);
            api = mode == "dotted-absolute" ? "AppDomain.CreateInstanceFromAndUnwrap" : "AppDomain.CreateInstanceAndUnwrap";
            // Fusion rejects this private-bin spelling before our loader runs; load the managed host explicitly.
            var probe = mode == "dotted-absolute" ?
                (FrameworkHostProbe)domain.CreateInstanceFromAndUnwrap(Path.Combine(bin, "MlDsaValidation.exe"), typeof(FrameworkHostProbe).FullName) :
                (FrameworkHostProbe)domain.CreateInstanceAndUnwrap(typeof(FrameworkHostProbe).Assembly.FullName, typeof(FrameworkHostProbe).FullName);
            return probe.RunProbe(args.Skip(3).ToArray(), shadowCopy, expectMissing);
        }
        catch (Exception exception)
        {
            File.WriteAllText(args[4] + ".hosting.json", JsonSerializer.Serialize(new
            {
                status = "FAIL",
                failedApi = api,
                errorType = exception.GetType().FullName,
                hresult = "0x" + exception.HResult.ToString("X8")
            }));
            return 1;
        }
        finally
        {
            if (domain is not null) { AppDomain.Unload(domain); }
        }
    }

    public int RunProbe(string[] arguments, bool shadowCopy, bool expectMissing)
    {
        string applicationBase = AppContext.BaseDirectory;
        string bin = Path.Combine(applicationBase, "bin");
        string originalAssembly = Path.Combine(bin, "Microsoft.Identity.Client.dll");
        string actualAssembly = typeof(ConfidentialClientApplicationBuilder).Assembly.Location;
        string expectedAsset = Path.Combine(bin, "symcrypt.dll");
        if (!File.Exists(expectedAsset))
        {
            expectedAsset = Path.Combine(bin, "runtimes", "win-x64", "native", "symcrypt.dll");
        }
        var report = new Dictionary<string, object>
        {
            ["applicationBase"] = applicationBase,
            ["privateBinPath"] = AppDomain.CurrentDomain.RelativeSearchPath,
            ["workingDirectory"] = Directory.GetCurrentDirectory(),
            ["managedAssembly"] = actualAssembly,
            ["managedCodeBase"] = typeof(ConfidentialClientApplicationBuilder).Assembly.CodeBase,
            ["shadowCopyRequested"] = shadowCopy,
            ["shadowCopyEnabled"] = AppDomain.CurrentDomain.ShadowCopyFiles,
            ["expectedNativeAsset"] = expectedAsset,
            ["expectedMissingAsset"] = expectMissing,
            ["status"] = "FAIL"
        };

        try
        {
            if (IntPtr.Size != 8 || SamePath(applicationBase, bin) ||
                File.Exists(Path.Combine(applicationBase, "symcrypt.dll")) ||
                Directory.Exists(Path.Combine(applicationBase, "runtimes")))
            {
                throw new InvalidOperationException("Expected an x64 Framework host with assets only in the packaged bin layout.");
            }
            bool copied = !SamePath(actualAssembly, originalAssembly);
            if (copied != shadowCopy ||
                (shadowCopy && !Path.GetFullPath(actualAssembly).StartsWith(
                    Path.Combine(applicationBase, "shadow-cache") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException("The requested managed shadow-copy behavior did not actually occur.");
            }
            report["managedShadowCopyVerified"] = true;

            int result = Program.RunCertificateAsync(arguments).GetAwaiter().GetResult();
            using (JsonDocument certificateReport = JsonDocument.Parse(File.ReadAllText(arguments[1] + ".json")))
            {
                JsonElement root = certificateReport.RootElement;
                if (root.GetProperty("withCertificate").GetString() != "PASS")
                {
                    throw new InvalidOperationException("The unchanged WithCertificate path did not complete.");
                }
                string binding = root.GetProperty("symCryptBinding").GetString();
                string loadedAsset = Process.GetCurrentProcess().Modules.Cast<ProcessModule>()
                    .Where(module => string.Equals(module.ModuleName, "symcrypt.dll", StringComparison.OrdinalIgnoreCase))
                    .Select(module => module.FileName).SingleOrDefault();
                report["loadedNativeAsset"] = loadedAsset;
                if (expectMissing)
                {
                    JsonElement error = root.GetProperty("bindingError");
                    bool assetMissing = false;
                    while (true)
                    {
                        assetMissing |= error.TryGetProperty("errorCode", out JsonElement code) &&
                            code.GetString() == "mldsa_symcrypt_asset_missing";
                        if (!error.TryGetProperty("inner", out JsonElement inner) || inner.ValueKind == JsonValueKind.Null)
                        {
                            break;
                        }
                        error = inner;
                    }
                    if (result == 0 || binding != "FAIL" || loadedAsset is not null || !assetMissing)
                    {
                        throw new InvalidOperationException("An outside-bin/current-directory asset was loaded or failed for an unexpected reason.");
                    }
                }
                else if (result != 0 || binding != "PASS" || loadedAsset is null || !SamePath(loadedAsset, expectedAsset))
                {
                    throw new InvalidOperationException("Real SymCrypt signing from the original packaged bin asset is required.");
                }
            }
            report["status"] = "PASS";
            return 0;
        }
        catch (Exception exception)
        {
            report["error"] = exception.GetType().FullName + ": " + exception.Message;
            return 1;
        }
        finally
        {
            File.WriteAllText(arguments[1] + ".hosting.json",
                JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine(JsonSerializer.Serialize(report));
        }
    }

    public override object InitializeLifetimeService() => null;

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
}
#endif
