// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Identity.Client;

#pragma warning disable SYSLIB5006 // Test-only injection uses the installed package's BCL key type.
// Test-only access to the existing key-acquisition seam in the installed MSAL assembly.
// No product assembly, signing logic, package reference, or public configuration is replaced.
internal static class PackageSignerInjection
{
    internal static void Install(IConfidentialClientApplication application, MLDsa key)
    {
        Assembly msal = typeof(ConfidentialClientApplicationBuilder).Assembly;
        Type signer = msal.GetType("Microsoft.Identity.Client.PlatformsCommon.Shared.MlDsaCertificateSigner", true);
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("MlDsaPackageInjection"), AssemblyBuilderAccess.Run);
        assembly.SetCustomAttribute(new CustomAttributeBuilder(
            typeof(System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute).GetConstructor(new[] { typeof(string) }),
            new object[] { msal.GetName().Name }));
        TypeBuilder type = assembly.DefineDynamicModule("Test").DefineType("InjectedSigner", TypeAttributes.Public, signer);
        FieldBuilder field = type.DefineField("Key", typeof(MLDsa), FieldAttributes.Public);
        ConstructorBuilder constructor = type.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes);
        ILGenerator body = constructor.GetILGenerator();
        body.Emit(OpCodes.Ldarg_0);
        body.Emit(OpCodes.Call, signer.GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
            null, Type.EmptyTypes, null));
        body.Emit(OpCodes.Ret);
        MethodInfo original = signer.GetMethod("GetPrivateKey", BindingFlags.Instance | BindingFlags.NonPublic);
        MethodBuilder method = type.DefineMethod(original.Name, MethodAttributes.Assembly | MethodAttributes.Virtual | MethodAttributes.HideBySig,
            typeof(MLDsa), new[] { typeof(X509Certificate2) });
        body = method.GetILGenerator();
        body.Emit(OpCodes.Ldarg_0);
        body.Emit(OpCodes.Ldfld, field);
        body.Emit(OpCodes.Ret);
        type.DefineMethodOverride(method, original);
        object instance = Activator.CreateInstance(type.CreateTypeInfo().AsType());
        instance.GetType().GetField("Key").SetValue(instance, key);
        object bundle = typeof(ConfidentialClientApplicationBuilder).Assembly.GetType("Microsoft.Identity.Client.ApplicationBase", true)
            .GetProperty("ServiceBundle", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(application);
        object platform = bundle.GetType().GetProperty("PlatformProxy").GetValue(bundle);
        object crypto = platform.GetType().GetProperty("CryptographyManager").GetValue(platform);
        Type manager = msal.GetType("Microsoft.Identity.Client.PlatformsCommon.Shared.CommonCryptographyManager", true);
        manager.GetField("_mlDsaSigner", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(crypto, instance);
    }
}

namespace System.Runtime.CompilerServices
{
    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    public sealed class IgnoresAccessChecksToAttribute : Attribute
    {
        public IgnoresAccessChecksToAttribute(string assemblyName) { AssemblyName = assemblyName; }
        public string AssemblyName { get; }
    }
}
