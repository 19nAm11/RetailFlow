using Microsoft.AspNetCore.Authorization;
using RetailFlow.Application.Access;

namespace RetailFlow.Api.Authentication;

internal static class AccessPolicies
{
    public const string Authenticated = "Authenticated";
    public const string ExternalIdentity = "ExternalIdentity";
    public const string AdminOnly = "AdminOnly";
    public const string StoreRead = "StoreRead";
    public const string OrderWrite = "OrderWrite";
    public const string InventoryWrite = "InventoryWrite";
    public const string InventoryAuditRead = "InventoryAuditRead";

    public static void Configure(AuthorizationOptions options)
    {
        // Only the invitation endpoint may run before a local account is approved.
        options.AddPolicy(ExternalIdentity, policy => policy.RequireAuthenticatedUser());
        Add(Authenticated, new AccessRequirement());
        Add(AdminOnly, new AccessRequirement(RequiresAdmin: true));
        Add(StoreRead, new AccessRequirement(StorePermissions.StoreRead));
        Add(OrderWrite, new AccessRequirement(StorePermissions.OrderWrite));
        Add(InventoryWrite, new AccessRequirement(StorePermissions.InventoryWrite));
        Add(InventoryAuditRead, new AccessRequirement(StorePermissions.InventoryAuditRead));

        void Add(string name, AccessRequirement requirement) => options.AddPolicy(name, policy =>
            policy.RequireAuthenticatedUser().AddRequirements(requirement));
    }
}

internal sealed record AccessRequirement(StorePermissions StorePermission = StorePermissions.None, bool RequiresAdmin = false)
    : IAuthorizationRequirement;
