// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
#if __ANDROID_29__
using AndroidX.Browser.CustomTabs;
#else
using Android.Support.CustomTabs;
#endif
using Microsoft.Identity.Client.Core;
using Microsoft.Identity.Client.UI;
using Uri = Android.Net.Uri;

namespace Microsoft.Identity.Client.Platforms.Android.SystemWebview
{
    /// <summary>
    /// </summary>
    [Activity(Name = "microsoft.identity.client.AuthenticationActivity", Exported = false, TaskAffinity = "", ExcludeFromRecents = true)]
    [Preserve(AllMembers = true)]
    internal class AuthenticationActivity : Activity
    {
        internal static SystemWebViewRequest PendingRequest { get; set; }

        /// <summary>
        /// Default Constructor
        /// </summary>
        public AuthenticationActivity()
        { }

        private const string CustomTabsServiceAction =
            "android.support.customtabs.action.CustomTabsService";

        // Padded Base64URL SHA-512 certificate hashes from MSAL Android's browser_safelist:
        // https://github.com/AzureAD/microsoft-authentication-library-for-android/blob/5bcd1c134fd1c88756b2232aa04fb2c043ef069d/msal/src/main/res/raw/msal_default_config.json
        private static readonly IReadOnlyDictionary<string, string[]> s_browserSigners =
            new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["com.android.chrome"] = new[] { "7fmduHKTdHHrlMvldlEqAIlSfii1tl35bxj1OXN5Ve8c4lU6URVu4xtSHc3BVZxS6WWJnxMDhIfQN0N0K2NDJg==" },
                ["org.mozilla.firefox"] = new[] { "2gCe6pR_AO_Q2Vu8Iep-4AsiKNnUHQxu0FaDHO_qa178GByKybdT_BuE8_dYk99G5Uvx_gdONXAOO2EaXidpVQ==" },
                ["com.sec.android.app.sbrowser"] = new[] { "ABi2fbt8vkzj7SJ8aD5jc4xJFTDFntdkMrYXL3itsvqY1QIw-dZozdop5rgKNxjbrQAd5nntAGpgh9w84O1Xgg==" },
                ["com.cloudmosa.puffinFree"] = new[] { "1WqG8SoK2WvE4NTYgr2550TRhjhxT-7DWxu6C_o6GrOLK6xzG67Hq7GCGDjkAFRCOChlo2XUUglLRAYu3Mn8Ag==" },
                ["com.duckduckgo.mobile.android"] = new[] { "S5Av4cfEycCvIvKPpKGjyCuAE5gZ8y60-knFfGkAEIZWPr9lU5kA7iOAlSZxaJei08s0ruDvuEzFYlmH-jAi4Q==" },
                ["com.explore.web.browser"] = new[] { "BzDzBVSAwah8f_A0MYJCPOkt0eb7WcIEw6Udn7VLcizjoU3wxAzVisCm6bW7uTs4WpMfBEJYf0nDgzTYvYHCag==" },
                ["com.ksmobile.cb"] = new[] { "lFDYx1Rwc7_XUn4KlfQk2klXLufRyuGHLa3a7rNjqQMkMaxZueQfxukVTvA7yKKp3Md3XUeeDSWGIZcRy7nouw==" },
                ["com.microsoft.emmx"] = new[]
                {
                    "Ivy-Rk6ztai_IudfbyUrSHugzRqAtHWslFvHT0PTvLMsEKLUIgv7ZZbVxygWy_M5mOPpfjZrd3vOx3t-cA6fVQ==",
                    "KxJRZ8RFW-6BQa-e4xNE7UmeGU6BWIR_6dzgaAOQWh0rWVENxsXU5TjnWuTR9GqOFbCKMilXKIu7as6VJRjuSw=="
                },
                ["com.opera.browser"] = new[] { "FIJ3IIeqB7V0qHpRNEpYNkhEGA_eJaf7ntca-Oa_6Feev3UkgnpguTNV31JdAmpEFPGNPo0RHqdlU0k-3jWJWw==" },
                ["com.opera.mini.native"] = new[] { "TOTyHs086iGIEdxrX_24aAewTZxV7Wbi6niS2ZrpPhLkjuZPAh1c3NQ_U4Lx1KdgyhQE4BiS36MIfP6LbmmUYQ==" },
                ["mobi.mgeek.TunnyBrowser"] = new[] { "RMVoXuK1sfJZuGZ8onG1yhMc-sKiAV2NiB_GZfdNlN8XJ78XEE2wPM6LnQiyltF25GkHiPN2iKQiGwaO2bkyyQ==" },
                ["org.mozilla.focus"] = new[] { "L72dT-stFqomSY7sYySrgBJ3VYKbipMZapmUXfTZNqOzN_dekT5wdBACJkpz0C6P0yx5EmZ5IciI93Q0hq0oYA==" },
                ["com.cake.browser"] = new[] { "442kvSdZT1fEAewzSi8Wre73x4mWmHBhOFtQ-9T9N6ExZzUdsELUmaaS0edsI7ur2nY-bjbWX7IpluFOyvKkOA==" },
                ["com.brave.browser"] = new[] { "wIwX1v_1TfPxHm5qn-_jdGoH3Pa9VVMR5dtVz0Y0xqPkyM_KlavjWPSgOolrVH05AVO1cHWoLPqMzCH04Pw8LQ==" },
                ["com.kiwibrowser.browser"] = new[] { "kmPeixKA04JcDuWNBMUPu_6WaODr6a9ofROUIHIGxiiFGvH8Y92MonrDQmsNqEJO2DQkpEQc425WmAYB4NlD3Q==" },
                ["com.mi.globalbrowser.mini"] = new[] { "6FEWlPfWn-omfES2ZYDj5bZUIR5au_nfyRr-o_1R3fesjfoV1JptBMumtvVIo0q37abcMRWQt9RUSNXpzKpNdA==" },
                ["mark.via.gp"] = new[] { "oTJf5e5nB1NinkdBpkkmhPnwbVRmDlHZ-s_QhvyuGKM5nq5XtjA439O31wxrkL6ReHyyKfDHFUHpQnoXoj--Ig==" }
            };

        internal virtual IReadOnlyDictionary<string, string[]> BrowserSigners => s_browserSigners;

        private string _requestUrl;
        private bool _restarted;
        private SystemWebViewRequest _request;

        /// <summary>
        /// </summary>
        protected override void OnCreate(Bundle bundle)
        {
            base.OnCreate(bundle);

            _request = PendingRequest;
            if (!HasPendingRequest() || !_request.MatchesIntent(Intent))
            {
                global::Android.Util.Log.Warn("MSAL", "Ignoring a system browser launch that does not match the pending request.");
                Finish();
                return;
            }

            _requestUrl = _request.AuthorizationUri.AbsoluteUri;
            if (Intent.GetStringExtra(AndroidConstants.CustomTabRedirect) is not null)
            {
                ProcessResponse(Intent);
                return;
            }

            // If activity is killed by the OS, savedInstance will be the saved bundle.
            if (bundle != null)
            {
                _restarted = true;
                return;
            }
        }

        /// <summary>
        ///
        /// </summary>
        /// <param name="intent"></param>
        protected override void OnNewIntent(Intent intent)
        {
            base.OnNewIntent(intent);
            if (IsFinishing)
            {
                return;
            }

            if (!HasPendingRequest() || !_request.MatchesIntent(intent))
            {
                Finish();
                return;
            }

            ProcessResponse(intent);
        }

        private void ProcessResponse(Intent intent)
        {
            string url = intent?.GetStringExtra(AndroidConstants.CustomTabRedirect);
            if (!_request.IsValidRedirect(url))
            {
                _request.RequestContext.Logger.Warning("Ignoring a system browser response that does not match the pending request.");
                return;
            }

            CompleteRequest(AuthorizationResult.FromUri(url));
        }

        /// <summary>
        ///
        /// </summary>
        protected override void OnResume()
        {
            base.OnResume();

            if (IsFinishing)
            {
                return;
            }

            if (!HasPendingRequest())
            {
                Finish();
                return;
            }

            if (_restarted)
            {
                cancelRequest();
                return;
            }

            _restarted = true;

            try
            {
                string browserPackage = SelectCustomTabsBrowser(ApplicationContext.PackageManager, BrowserSigners);
                if (browserPackage is null)
                {
                    FailBrowserLaunch();
                    return;
                }

                _request.RequestContext.Logger.Info(() =>
                    string.Format(
                    CultureInfo.CurrentCulture,
                    "Browser with custom tabs package available. Using {0}. ",
                    browserPackage));

                CustomTabsIntent customTabsIntent = new CustomTabsIntent.Builder().Build();
                customTabsIntent.Intent.SetPackage(browserPackage);
                customTabsIntent.LaunchUrl(this, Uri.Parse(_requestUrl));
            }
            catch (ActivityNotFoundException ex)
            {
                FailBrowserLaunch(ex);
            }
            catch (Java.Lang.SecurityException ex)
            {
                FailBrowserLaunch(ex);
            }
        }

        /// <summary>
        ///
        /// </summary>
        /// <param name="outState"></param>
        protected override void OnSaveInstanceState(Bundle outState)
        {
            base.OnSaveInstanceState(outState);
            outState.PutString(AndroidConstants.RequestUrlKey, _requestUrl);
        }

        /**
         * Cancels the auth request.
         */
        private void cancelRequest()
        {
            CompleteRequest(AuthorizationResult.FromStatus(AuthorizationStatus.UserCancel));
        }

        /**
         * Return the error back to caller.
         */
        private void CompleteRequest(AuthorizationResult result)
        {
            FinishRequest();
            _request.Completion.TrySetResult(result);
        }

        private void FailBrowserLaunch(Exception cause = null)
        {
            FinishRequest();
            _request.Completion.TrySetException(new MsalClientException(
                MsalError.AndroidActivityNotFound, MsalErrorMessage.AndroidActivityNotFound, cause));
        }

        private void FinishRequest()
        {
            if (ReferenceEquals(PendingRequest, _request))
            {
                PendingRequest = null;
            }

            _request.RestoreCallerTask();
            Finish();
        }

        private bool HasPendingRequest()
        {
            if (_request is not null && !_request.Completion.Task.IsCompleted && ReferenceEquals(PendingRequest, _request))
            {
                return true;
            }

            global::Android.Util.Log.Warn("MSAL", "Ignoring system browser activity without a pending authentication request.");
            return false;
        }

        internal static string GetTrustedCustomTabsBrowser(PackageManager packageManager) =>
            SelectCustomTabsBrowser(packageManager, s_browserSigners);

        internal static string SelectCustomTabsBrowser(
            PackageManager packageManager,
            IReadOnlyDictionary<string, string[]> trustedSigners)
        {
            var services = packageManager?.QueryIntentServices(new Intent(CustomTabsServiceAction), 0);
            if (services is null)
            {
                return null;
            }

            // Resolve generic browsing, not an app link for the authorization host.
            var browserIntent = new Intent(Intent.ActionView, Uri.Parse("https://"));
            browserIntent.AddCategory(Intent.CategoryBrowsable);
            string defaultPackage = packageManager.ResolveActivity(browserIntent, PackageInfoFlags.MatchDefaultOnly)
                ?.ActivityInfo?.PackageName;

            // Stable ordering preserves Android's service priority for all alternatives.
            var candidates = services.Select(service => service?.ServiceInfo?.PackageName)
                .Where(package => !string.IsNullOrEmpty(package) && trustedSigners.ContainsKey(package))
                .Distinct(StringComparer.Ordinal)
                .OrderByDescending(package => string.Equals(package, defaultPackage, StringComparison.Ordinal));

            return candidates.FirstOrDefault(package => HasTrustedSigners(packageManager, package, trustedSigners[package]));
        }

#if NET8_0_OR_GREATER
        [System.Runtime.Versioning.SupportedOSPlatformGuard("android28.0")]
#endif
        private static bool SupportsSigningInfo => Build.VERSION.SdkInt >= BuildVersionCodes.P;

        private static bool HasTrustedSigners(PackageManager manager, string package, string[] expectedHashes)
        {
            IList<Signature> signers;
            try
            {
                if (SupportsSigningInfo)
                {
                    signers = manager.GetPackageInfo(package, PackageInfoFlags.SigningCertificates)
                        ?.SigningInfo?.GetApkContentsSigners();
                }
                else
                {
#pragma warning disable CS0618, CA1422 // Required before Android API 28.
                    signers = manager.GetPackageInfo(package, PackageInfoFlags.Signatures)?.Signatures;
#pragma warning restore CS0618, CA1422
                }
            }
            catch (PackageManager.NameNotFoundException)
            {
                return false;
            }
            catch (Java.Lang.SecurityException)
            {
                return false;
            }

            if (signers is null || signers.Count == 0)
            {
                return false;
            }

            using var sha512 = SHA512.Create();
            foreach (Signature signer in signers)
            {
                byte[] bytes = signer?.ToByteArray();
                if (bytes is null || bytes.Length == 0)
                {
                    return false;
                }

                string hash = Convert.ToBase64String(sha512.ComputeHash(bytes)).Replace('+', '-').Replace('/', '_');
                if (!expectedHashes.Contains(hash, StringComparer.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
