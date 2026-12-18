namespace RetailFlow.Application.Access;

public static class StoreRoles
{
    public const string Viewer = "viewer";
    public const string Associate = "associate";
    public const string Manager = "manager";

    public static StorePermissions GetPermissions(string? role) => role switch
    {
        Viewer => StorePermissions.StoreRead,
        Associate => StorePermissions.StoreRead | StorePermissions.OrderWrite,
        Manager => StorePermissions.StoreRead | StorePermissions.OrderWrite
            | StorePermissions.InventoryWrite | StorePermissions.InventoryAuditRead,
        _ => StorePermissions.None
    };
}

[Flags]
public enum StorePermissions
{
    None = 0,
    StoreRead = 1,
    OrderWrite = 2,
    InventoryWrite = 4,
    InventoryAuditRead = 8
}

public sealed record ApplicationAccess(Guid UserId, bool CanAdminister, StorePermissions StorePermissions)
{
    public const StorePermissions AdminStorePermissions = StorePermissions.StoreRead | StorePermissions.InventoryAuditRead;
}
