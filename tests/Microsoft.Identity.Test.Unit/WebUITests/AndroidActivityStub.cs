// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;

// Model only the lifecycle and intent surface used by the linked browser activities.
// Compilation against the real Android APIs is checked with the Android product build.
namespace Android.App
{
    [AttributeUsage(AttributeTargets.Class, Inherited = false)]
    public sealed class ActivityAttribute : Attribute
    {
        public string Name { get; set; }
        public bool Exported { get; set; }
        public string TaskAffinity { get; set; }
        public bool ExcludeFromRecents { get; set; }
    }

    public enum Result { Canceled = 0, Ok = -1 }

    public class Activity : Content.Context
    {
        public Content.Intent Intent { get; set; }
        public Content.Context ApplicationContext => this;
        public bool IsFinishing { get; private set; }
        public List<Content.Intent> StartedActivities { get; } = new List<Content.Intent>();
        public List<Content.Intent> LaunchAttempts { get; } = new List<Content.Intent>();
        public Result? ResultCode { get; private set; }
        public Content.Intent ResultData { get; private set; }
        public int TaskId { get; set; } = 1;
        public bool QueueUiActions { get; set; }
        public Queue<Action> UiActions { get; } = new Queue<Action>();
        public Action<Result, Content.Intent> ResultReceiver { get; set; }
        public Exception StartException { get; set; }
        public Exception DispatchException { get; set; }

        protected virtual void OnCreate(OS.Bundle bundle) { }
        protected virtual void OnResume() { }
        protected virtual void OnNewIntent(Content.Intent intent) { }
        protected virtual void OnSaveInstanceState(OS.Bundle bundle) { }

        public void RunOnUiThread(Action action)
        {
            if (DispatchException is not null)
            {
                throw DispatchException;
            }

            if (QueueUiActions)
            {
                UiActions.Enqueue(action);
            }
            else
            {
                action();
            }
        }

        public void StartActivity(Content.Intent intent)
        {
            LaunchAttempts.Add(intent);
            if (StartException is not null)
            {
                throw StartException;
            }

            StartedActivities.Add(intent);
        }

        public void StartActivityForResult(Content.Intent intent, int requestCode) => StartActivity(intent);

        public void Finish()
        {
            if (!IsFinishing)
            {
                IsFinishing = true;
                ResultReceiver?.Invoke(ResultCode ?? Result.Canceled, ResultData);
            }
        }
        public void SetResult(Result code, Content.Intent data)
        {
            ResultCode = code;
            ResultData = data;
        }
    }

    public sealed class ActivityManager
    {
        public List<AppTask> AppTasks { get; } = new List<AppTask> { new AppTask() };

        public sealed class AppTask
        {
            public RecentTaskInfo TaskInfo { get; } = new RecentTaskInfo();
            public int ForegroundCount { get; private set; }
            public bool Removed { get; set; }
            public void MoveToFront()
            {
                if (Removed)
                {
                    throw new Java.Lang.IllegalArgumentException();
                }

                ForegroundCount++;
            }
        }

        public sealed class RecentTaskInfo
        {
            public int PersistentId { get; set; } = 1;
            public int TaskId => PersistentId;
        }
    }
}

namespace Android.Content
{
    public partial class Context
    {
        public PM.PackageManager PackageManager { get; set; } = new PM.PackageManager();
        public const string ActivityService = "activity";
        public App.ActivityManager ActivityManager { get; } = new App.ActivityManager();
        public object GetSystemService(string service) => ActivityManager;
    }

    [Flags]
    public enum ActivityFlags { ClearTop = 1, SingleTop = 2, NewTask = 4, NewDocument = 8 }

    public class ActivityNotFoundException : Exception { }

    public sealed class Intent
    {
        public const string ActionView = "android.intent.action.VIEW";
        public const string CategoryBrowsable = "android.intent.category.BROWSABLE";
        private readonly Dictionary<string, object> _extras = new Dictionary<string, object>();

        public Intent() { }
        public Intent(string action, Net.Uri uri = null)
        {
            Action = action;
            DataString = uri?.Value;
        }
        public Intent(Context context, Type activityType) => ActivityType = activityType;

        public string Action { get; }
        public string DataString { get; set; }
        public string Package { get; private set; }
        public Type ActivityType { get; }
        public ActivityFlags Flags { get; private set; }
        public List<string> Categories { get; } = new List<string>();
        public string GetStringExtra(string key) => _extras.TryGetValue(key, out object value) ? value as string : null;
        public int GetIntExtra(string key, int defaultValue) => _extras.TryGetValue(key, out object value) ? (int)value : defaultValue;
        public void PutExtra(string key, string value) => _extras[key] = value;
        public void PutExtra(string key, int value) => _extras[key] = value;
        public void AddCategory(string category) => Categories.Add(category);
        public void SetFlags(ActivityFlags flags) => Flags = flags;
        public void SetPackage(string package) => Package = package;
        public void SetData(Net.Uri uri) => DataString = uri.Value;
    }
}

namespace Java.Lang
{
    public sealed class IllegalArgumentException : Exception { }
    public sealed class SecurityException : Exception { }
}

namespace Java.Sql { }

namespace Microsoft.Identity.Client.Platforms.Android.Broker
{
    internal static class BrokerConstants
    {
        internal const string BrokerResultV2 = "broker_result_v2";
        internal const int BrokerRequestId = 1001;
    }

    internal static class AndroidBrokerInteractiveResponseHelper
    {
        internal static void SetBrokerResult(
            global::Android.Content.Intent data,
            int resultCode,
            Core.ILoggerAdapter logger) =>
            throw new NotSupportedException("Browser lifecycle tests must not invoke the broker.");
    }
}

namespace Android.Content.PM
{
    public enum PackageInfoFlags { Signatures = 0x40, MatchDefaultOnly = 0x10000, SigningCertificates = 0x8000000 }
    public sealed class Signature
    {
        private readonly byte[] _bytes;
        public Signature(byte[] bytes) => _bytes = bytes;
        public byte[] ToByteArray() => _bytes;
    }

    public sealed class SigningInfo
    {
        public Signature[] Signers { get; set; }
        public Signature[] GetApkContentsSigners() => Signers;
    }

    public sealed class PackageInfo
    {
        public IList<Signature> Signatures { get; set; }
        public SigningInfo SigningInfo { get; set; }
    }

    public sealed class ActivityInfo
    {
        public string PackageName { get; set; }
    }
    public sealed class ServiceInfo
    {
        public string PackageName { get; set; }
    }
    public sealed class ResolveInfo
    {
        public ActivityInfo ActivityInfo { get; set; }
        public ServiceInfo ServiceInfo { get; set; }
    }
    public sealed class PackageManager
    {
        public sealed class NameNotFoundException : Exception { }
        public Dictionary<string, PackageInfo> Packages { get; } = new Dictionary<string, PackageInfo>(StringComparer.Ordinal);
        public PackageInfo GetPackageInfo(string package, PackageInfoFlags flags)
        {
            if (!Packages.TryGetValue(package, out PackageInfo info))
            {
                throw new NameNotFoundException();
            }

            return new PackageInfo
            {
                Signatures = flags == PackageInfoFlags.Signatures ? info.Signatures : null,
                SigningInfo = flags == PackageInfoFlags.SigningCertificates ? info.SigningInfo : null
            };
        }

        public ResolveInfo DefaultBrowser { get; set; }
        public Content.Intent BrowserProbe { get; private set; }
        public Content.Intent ServiceProbe { get; private set; }
        public List<ResolveInfo> Services { get; } = new List<ResolveInfo>();
        public ResolveInfo ResolveActivity(Content.Intent intent, PackageInfoFlags flags)
        {
            BrowserProbe = intent;
            return flags == PackageInfoFlags.MatchDefaultOnly ? DefaultBrowser : null;
        }

        public IEnumerable<ResolveInfo> QueryIntentServices(Content.Intent intent, PackageInfoFlags flags)
        {
            ServiceProbe = intent;
            return Services;
        }
    }
}

namespace Android.OS
{
    public enum BuildVersionCodes { OMr1 = 27, P = 28 }

    public static class Build
    {
        public static class VERSION
        {
            public static BuildVersionCodes SdkInt { get; set; } = BuildVersionCodes.OMr1;
        }
    }

    public sealed class Bundle
    {
        public Dictionary<string, string> Values { get; } = new Dictionary<string, string>();
        public void PutString(string key, string value) => Values[key] = value;
    }
}

namespace Android.Net
{
    public sealed class Uri
    {
        private Uri(string value) => Value = value;
        public string Value { get; }
        public static Uri Parse(string value) => new Uri(value);
    }
}

namespace Android.Util
{
    internal static class Log
    {
        internal static List<string> Warnings { get; } = new List<string>();
        internal static int Warn(string tag, string message)
        {
            Warnings.Add(message);
            return 0;
        }
    }
}

namespace Android.Support.CustomTabs
{
    public sealed class CustomTabsIntent
    {
        public Content.Intent Intent { get; } = new Content.Intent();
        public void LaunchUrl(App.Activity activity, Net.Uri uri)
        {
            Intent.DataString = uri.Value;
            activity.StartActivity(Intent);
        }

        public sealed class Builder
        {
            public CustomTabsIntent Build() => new CustomTabsIntent();
        }
    }
}
