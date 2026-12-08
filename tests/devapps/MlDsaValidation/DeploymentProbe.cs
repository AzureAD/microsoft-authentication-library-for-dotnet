// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Identity.Client;

#pragma warning disable SYSLIB5006
internal static class DeploymentProbe
{
    internal static int Run(string prefix)
    {
        var report = new Dictionary<string, object>
        {
            ["status"] = "FAIL",
            ["mode"] = "Explicit SymCrypt deployment validation; not natural fallback or certificate loading",
            ["runtime"] = Environment.Version.ToString(),
            ["msalTarget"] = typeof(ConfidentialClientApplicationBuilder).Assembly
                .GetCustomAttribute<System.Runtime.Versioning.TargetFrameworkAttribute>().FrameworkName,
#if !NETFRAMEWORK
            ["nativeProbeDirectories"] = AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES")
#endif
        };
        try
        {
            using (MLDsa key = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa44))
            {
                byte[] input = Encoding.ASCII.GetBytes("MSAL ML-DSA package deployment regression");
                MethodInfo sign = typeof(ConfidentialClientApplicationBuilder).Assembly.GetType(
                    "Microsoft.Identity.Client.PlatformsCommon.Shared.SymCryptMlDsa", true)
                    .GetMethod("Sign", BindingFlags.Static | BindingFlags.NonPublic);
                byte[] signature = (byte[])sign.Invoke(null, new object[] { key, key.ExportMLDsaPublicKey(), input });
                if (!key.VerifyData(input, signature))
                {
                    throw new CryptographicException("The deployed signature failed native verification.");
                }
                File.WriteAllBytes(prefix + ".public.der", key.ExportSubjectPublicKeyInfo());
                File.WriteAllBytes(prefix + ".input", input);
                File.WriteAllBytes(prefix + ".signature", signature);
                using (Process process = Process.GetCurrentProcess())
                {
                    report["nativeAsset"] = process.Modules.Cast<ProcessModule>()
                        .Single(module => Path.GetFileName(module.FileName) == "symcrypt.dll" ||
                            Path.GetFileName(module.FileName) == "libsymcrypt.so").FileName;
                }
                report["status"] = "PASS";
                return 0;
            }
        }
        catch (Exception exception)
        {
            report["errorType"] = (exception.InnerException ?? exception).GetType().FullName;
            report["error"] = (exception.InnerException ?? exception).Message;
            return 1;
        }
        finally
        {
            File.WriteAllText(prefix + ".json", JsonSerializer.Serialize(report));
        }
    }
}
#pragma warning restore SYSLIB5006
