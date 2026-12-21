// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System;
using Microsoft.Identity.Test.LabInfrastructure;

namespace Microsoft.Identity.Test.Integration.Infrastructure
{
    internal static class UserFicTestUser
    {
        internal static UserConfig Create()
        {
            return new UserConfig
            {
                Upn = "TestUserFic@id4slab1.onmicrosoft.com",
                HomeUPN = "TestUserFic@id4slab1.onmicrosoft.com",
                TenantId = "10c419d4-4a50-45b2-aa4e-919fb84df24f",
                ObjectId = new Guid("575711ba-b13d-44e2-a650-f9d4ae8d1992")
            };
        }
    }
}
