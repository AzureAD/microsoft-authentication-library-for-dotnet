// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;

namespace Microsoft.Identity.Client.Cache
{
    internal interface INativeCacheExclusiveScope
    {
        // Runs a multi-step cache sequence with no interleaved writes from other accessor instances.
        void RunExclusive(Action action);
    }
}
