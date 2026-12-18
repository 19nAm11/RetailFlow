using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using RetailFlow.Application.Access;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.Api.Authentication;

internal sealed class ApplicationAuthorization(ApplicationAccessResolver access, IOptions<AuthenticationOptions> options)
    : AuthorizationHandler<AccessRequirement>
{
    private static readonly object AccessKey = new();
    private static readonly object AuthorizedStoresKey = new();

    public static ApplicationAccess GetAccess(HttpContext http) => (ApplicationAccess)http.Items[AccessKey]!;

    public static Guid GetActorId(HttpContext http) => GetAccess(http).UserId;

    public static IReadOnlyList<Guid> GetStoreIds(HttpContext http) => (IReadOnlyList<Guid>)http.Items[AuthorizedStoresKey]!;

    public static Guid GetStoreId(HttpContext http) => GetStoreIds(http).Single();

    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, AccessRequirement requirement)
    {
        var selection = context.Resource as RequestedStores;
        var http = selection?.HttpContext ?? context.Resource as HttpContext;
        if (http is null || context.User.Identity?.IsAuthenticated != true)
        {
            return;
        }

        Guid[] storeIds = [];
        if (requirement.StorePermission != StorePermissions.None)
        {
            storeIds = selection?.StoreIds.ToArray() ?? ReadRouteStore(http);
            if (storeIds.Length == 0 || storeIds.Contains(Guid.Empty) || storeIds.Distinct().Count() != storeIds.Length)
            {
                return;
            }
        }

        var hasMfa = HasMfa(context.User, options.Value);
        if (requirement.RequiresAdmin && !hasMfa)
        {
            return;
        }

        var grants = await access.ResolveStoresAsync(context.User.FindFirstValue(JwtRegisteredClaimNames.Iss),
            context.User.FindFirstValue(JwtRegisteredClaimNames.Sub), storeIds, hasMfa, http.RequestAborted);
        if (grants is null || (requirement.RequiresAdmin && !grants.CanAdminister) ||
            (grants.StorePermissions & requirement.StorePermission) != requirement.StorePermission)
        {
            return;
        }

        http.Items[AccessKey] = grants;
        if (storeIds.Length > 0)
        {
            http.Items[AuthorizedStoresKey] = Array.AsReadOnly(storeIds);
        }
        context.Succeed(requirement);
    }

    private static Guid[] ReadRouteStore(HttpContext http) =>
        Guid.TryParse(http.Request.RouteValues["storeId"]?.ToString(), out var storeId) ? [storeId] : [];

    public static bool HasMfa(ClaimsPrincipal principal, AuthenticationOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.AdminMfaAcr))
        {
            return string.Equals(principal.FindFirstValue("acr"), options.AdminMfaAcr, StringComparison.Ordinal);
        }

        if (string.IsNullOrWhiteSpace(options.AdminMfaTimestampClaim) ||
            !long.TryParse(principal.FindFirstValue(options.AdminMfaTimestampClaim), NumberStyles.None,
                CultureInfo.InvariantCulture, out var timestamp))
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        return timestamp >= now.AddMinutes(-5).ToUnixTimeSeconds() && timestamp <= now.AddSeconds(30).ToUnixTimeSeconds();
    }
}

internal sealed record RequestedStores(HttpContext HttpContext, IReadOnlyList<Guid> StoreIds);
