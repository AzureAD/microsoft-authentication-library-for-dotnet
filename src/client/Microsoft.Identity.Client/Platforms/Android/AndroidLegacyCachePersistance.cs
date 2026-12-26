// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using Android.App;
using Android.Content;
using Microsoft.Identity.Client.Cache;
using Microsoft.Identity.Client.Core;

namespace Microsoft.Identity.Client.Platforms.Android
{
    [Preserve(AllMembers = true)]
    internal class AndroidLegacyCachePersistence : ILegacyCachePersistence, ILegacyCacheRotationPersistence
    {
        private const string SharedPreferencesName = "ActiveDirectoryAuthenticationLibrary";
        private const string SharedPreferencesKey = "cache";
        private static readonly object s_transactionLock = new object();
        object ILegacyCacheRotationPersistence.TransactionLock => s_transactionLock;
        private static bool s_cleanupPending;

        private readonly ILoggerAdapter _logger;
        private readonly Func<ISharedPreferences> _getPreferences;

        public AndroidLegacyCachePersistence(ILoggerAdapter logger)
            : this(logger, () => Application.Context.GetSharedPreferences(SharedPreferencesName, FileCreationMode.Private))
        {
        }

        internal AndroidLegacyCachePersistence(ILoggerAdapter logger, Func<ISharedPreferences> getPreferences)
        {
            _logger = logger;
            _getPreferences = getPreferences;
        }

        void ILegacyCacheRotationPersistence.PersistRotationCleanup(Func<byte[], byte[]> removeCopies)
        {
            // All application instances share the same preferences file and in-memory view.
            lock (s_transactionLock)
            {
                var preferences = _getPreferences();
                string state = preferences.GetString(SharedPreferencesKey, null);
                byte[] updated = removeCopies(state is null ? null : Convert.FromBase64String(state));
                if (updated is null && !s_cleanupPending)
                {
                    return;
                }

                var editor = preferences.Edit();
                if (updated is not null)
                {
                    editor.PutString(SharedPreferencesKey, Convert.ToBase64String(updated));
                }

                if (s_cleanupPending)
                {
                    // A failed Commit can update memory. Force a new disk write even if the cache looks clean.
                    editor.PutString("msal.rotation.retry", Guid.NewGuid().ToString("N"));
                }

                s_cleanupPending = true;
                if (!editor.Commit())
                {
                    throw new InvalidOperationException("Could not persist legacy cache cleanup before refresh token rotation.");
                }

                s_cleanupPending = false;
            }
        }

        byte[] ILegacyCachePersistence.LoadCache()
        {
            try
            {
                ISharedPreferences preferences = _getPreferences();
                string stateString = preferences.GetString(SharedPreferencesKey, null);
                if (stateString != null)
                {
                    return Convert.FromBase64String(stateString);
                }
            }
            catch (Exception ex)
            {
                _logger.ErrorPiiWithPrefix(ex, "An error occurred while reading the adal cache: ");
                // Ignore as the cache seems to be corrupt
            }

            return null;
        }

        void ILegacyCachePersistence.WriteCache(byte[] serializedCache)
        {
            try
            {
                ISharedPreferences preferences = _getPreferences();
                ISharedPreferencesEditor editor = preferences.Edit();
                editor.Remove(SharedPreferencesKey);
                string stateString = Convert.ToBase64String(serializedCache);
                editor.PutString(SharedPreferencesKey, stateString);
                editor.Apply();
            }
            catch (Exception ex)
            {
                _logger.ErrorPiiWithPrefix(ex, "Failed to save adal cache: ");
            }
        }
    }
}
