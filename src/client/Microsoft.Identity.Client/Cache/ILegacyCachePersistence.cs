// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Microsoft.Identity.Client.Cache
{
    internal interface ILegacyCacheRotationPersistence
    {
        object TransactionLock { get; }

        // A null update means no matching copies were found.
        void PersistRotationCleanup(System.Func<byte[], byte[]> removeCopies);
    }

    internal interface ILegacyCachePersistence
    {
        byte[] LoadCache();

        void WriteCache(byte[] serializedCache);
    }
}
