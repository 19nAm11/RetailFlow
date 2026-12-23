namespace RetailFlow.IntegrationTests;

// This list is independent of endpoint metadata. Review additions and removals as wire changes.
internal sealed record ApiOperation(string Method, string Path, string? Policy, int Status = 200, bool JsonBody = false)
{
    public string Key => $"{Method} {Path}";

    public static readonly ApiOperation[] All =
    [
        new("GET", "/health/live", null),
        new("GET", "/health/ready", null),
        new("GET", "/api/v1/health/live", null),
        new("GET", "/api/v1/health/ready", null),

        new("POST", "/api/v1/users/onboarding", "ExternalIdentity"),
        new("GET", "/api/v1/users/me", "Authenticated"),
        new("GET", "/api/v1/admin/users", "AdminOnly"),
        new("POST", "/api/v1/admin/users", "AdminOnly", 201, true),
        new("GET", "/api/v1/admin/users/{userId}", "AdminOnly"),
        new("GET", "/api/v1/admin/users/{userId}/store-memberships/{storeId}", "AdminOnly"),
        new("PUT", "/api/v1/admin/users/{userId}/store-memberships/{storeId}", "AdminOnly", 201, true),
        new("DELETE", "/api/v1/admin/users/{userId}/store-memberships/{storeId}", "AdminOnly", 204),

        new("GET", "/api/v1/stores", "Authenticated"),
        new("POST", "/api/v1/stores", "AdminOnly", 201, true),
        new("GET", "/api/v1/stores/{storeId}", "Authenticated"),
        new("PATCH", "/api/v1/stores/{storeId}", "AdminOnly", JsonBody: true),
        new("GET", "/api/v1/products", "AdminOnly"),
        new("POST", "/api/v1/products", "AdminOnly", 201, true),
        new("GET", "/api/v1/products/{productId}", "AdminOnly"),
        new("PATCH", "/api/v1/products/{productId}", "AdminOnly", JsonBody: true),
        new("GET", "/api/v1/stores/{storeId}/products", "StoreRead"),
        new("GET", "/api/v1/stores/{storeId}/products/{productId}", "StoreRead"),

        new("GET", "/api/v1/stores/{storeId}/inventory", "StoreRead"),
        new("GET", "/api/v1/stores/{storeId}/inventory/{productId}", "StoreRead"),
        new("GET", "/api/v1/inventory/{storeId}/{productId}", "StoreRead"),
        new("PATCH", "/api/v1/inventory/{storeId}/{productId}/reorder-threshold", "InventoryWrite", 204, true),
        new("POST", "/api/v1/inventory/adjustments", "Authenticated", 201, true),
        new("GET", "/api/v1/stores/{storeId}/inventory-movements/{movementId}", "InventoryAuditRead"),
        new("GET", "/api/v1/inventory/movements", "Authenticated"),
        new("GET", "/api/v1/inventory/low-stock", "Authenticated"),
        new("GET", "/api/v1/inventory/replenishment", "Authenticated"),

        new("GET", "/api/v1/orders", "Authenticated"),
        new("POST", "/api/v1/orders", "Authenticated", 201, true),
        new("GET", "/api/v1/orders/{id}", "Authenticated"),
        new("GET", "/api/v1/orders/{id}/events", "Authenticated"),
        new("GET", "/api/v1/stores/{storeId}/orders/{orderId}", "StoreRead"),
        new("POST", "/api/v1/orders/{id}/confirm", "Authenticated"),
        new("POST", "/api/v1/orders/{id}/cancel", "Authenticated"),

        new("POST", "/api/v1/analytics/orders/summary", "Authenticated", JsonBody: true),
        new("GET", "/api/v1/analytics/operations", "Authenticated"),
        new("GET", "/api/v1/analytics/sales", "Authenticated"),
        new("GET", "/api/v1/analytics/top-products", "Authenticated"),
        new("GET", "/api/v1/analytics/daily-orders", "Authenticated"),
        new("GET", "/api/v1/analytics/daily-sales", "Authenticated")
    ];
}
