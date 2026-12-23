using RetailFlow.Application.Access;
using Xunit;

namespace RetailFlow.UnitTests;

public sealed class StoreAccessTests
{
    [Theory]
    [InlineData(null, StorePermissions.None)]
    [InlineData("admin", StorePermissions.None)]
    [InlineData("Manager", StorePermissions.None)]
    [InlineData("manager ", StorePermissions.None)]
    [InlineData("viewer", StorePermissions.StoreRead)]
    [InlineData("associate", StorePermissions.StoreRead | StorePermissions.OrderWrite)]
    [InlineData("manager", StorePermissions.StoreRead | StorePermissions.OrderWrite |
        StorePermissions.InventoryWrite | StorePermissions.InventoryAuditRead)]
    public void OnlyExactMembershipRolesGrantTheirDefinedStorePermissions(string? role, StorePermissions expected)
    {
        Assert.Equal(expected, StoreRoles.GetPermissions(role));
    }
}
