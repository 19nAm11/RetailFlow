using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using RetailFlow.Api.Authentication;
using RetailFlow.Application.Access;
using RetailFlow.Infrastructure.Configuration;
using RetailFlow.Infrastructure.Persistence;
using RetailFlow.Infrastructure.Persistence.Entities;

namespace RetailFlow.Api.Users;

internal static class UserEndpoints
{
    private const string GetMembershipRoute = "GetAdminMembership";
    private static readonly string[] ListQueryParameters = ["enabled", "sort", "limit", "cursor"];

    public static void MapRetailFlowUsers(this WebApplication app)
    {
        app.MapPost("/api/v1/users/onboarding", OnboardAsync).WithTags("Users")
            .RequireAuthorization(AccessPolicies.ExternalIdentity)
            .RequireRateLimiting("InvitationAcceptance").Produces(StatusCodes.Status429TooManyRequests)
            .Produces<OnboardingResult>().ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden);
        app.MapGet("/api/v1/users/me", GetMeAsync).WithTags("Users").RequireAuthorization(AccessPolicies.Authenticated)
            .Produces<AccountProfile>().ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        var admins = app.MapGroup("/api/v1/admin/users").WithTags("Access administration")
            .RequireAuthorization(AccessPolicies.AdminOnly);
        admins.MapGet("", ListUsersAsync).Produces<AdminUserPage>().ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden);
        admins.MapPost("", ProvisionAsync).Produces<AdminUserDetails>(StatusCodes.Status201Created)
            .ProducesValidationProblem().ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden).ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType);
        admins.MapGet("/{userId:guid}", GetAdminUserAsync).WithName("GetAdminUser").Produces<AdminUserDetails>()
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        var memberships = admins.MapGroup("/{userId:guid}/store-memberships/{storeId:guid}");
        memberships.MapGet("", GetMembershipAsync).WithName(GetMembershipRoute).Produces<StoreGrant>()
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);
        memberships.MapPut("", UpsertMembershipAsync).Produces<StoreGrant>().Produces<StoreGrant>(StatusCodes.Status201Created)
            .ProducesValidationProblem().ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType);
        memberships.MapDelete("", RevokeMembershipAsync).Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> GetMeAsync(HttpContext http, ApplicationUserDirectory directory,
        IOptions<AuthenticationOptions> options, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var profile = await directory.GetProfileAsync(ApplicationAuthorization.GetActorId(http),
            ApplicationAuthorization.HasMfa(http.User, options.Value), cancellationToken);

        return profile is null ? TypedResults.Forbid() : TypedResults.Ok(profile with { EmailVerified = Verification(http.User) });
    }

    private sealed record OnboardingResult(string Status);

    private static bool? Verification(ClaimsPrincipal principal)
    {
        var claim = principal.FindFirst("email_verified");
        return claim?.ValueType == ClaimValueTypes.Boolean && bool.TryParse(claim.Value, out var verified) ? verified : null;
    }

    private static async Task<IResult> OnboardAsync(HttpContext http, ApplicationUserDirectory directory,
        IOptions<AuthenticationOptions> options, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (http.Request.Query.Count != 0)
        {
            return TypedResults.BadRequest();
        }

        var principal = http.User;
        var issuer = principal.FindFirstValue("iss");
        var subject = principal.FindFirstValue("sub");
        var client = options.Value.InvitationClientId;
        if (string.IsNullOrWhiteSpace(client) || principal.FindFirstValue("azp") != client ||
            principal.FindFirstValue("typ") != "Bearer" || issuer != options.Value.Authority ||
            !UserAccount.IsValidIssuer(issuer) || !UserAccount.IsValidSubject(subject) ||
            !principal.HasClaim("retailflow_groups", "/retailflow-invited"))
        {
            return TypedResults.Forbid();
        }

        var verified = Verification(principal) == true && !string.IsNullOrWhiteSpace(principal.FindFirstValue("email"));
        var complete = !string.IsNullOrWhiteSpace(principal.FindFirstValue("given_name")) &&
            !string.IsNullOrWhiteSpace(principal.FindFirstValue("family_name"));
        if (!verified || !complete)
        {
            return await directory.IsDisabledAsync(issuer!, subject!, ct)
                ? TypedResults.Forbid()
                : TypedResults.Ok(new OnboardingResult(verified ? "completeProfile" : "verifyEmail"));
        }

        return await directory.AcceptInvitationAsync(issuer!, subject!, ct)
            ? TypedResults.Ok(new OnboardingResult("pending"))
            : TypedResults.Forbid();
    }

    private static async Task<IResult> ProvisionAsync(ProvisionUserRequest request, HttpContext http,
        ApplicationUserDirectory directory, IOptions<AuthenticationOptions> options,
        CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var memberships = request.Memberships ?? [];
        var errors = new Dictionary<string, string[]>();
        if (!UserAccount.IsValidIssuer(request.IdentityIssuer) ||
            !string.Equals(request.IdentityIssuer, options.Value.Authority, StringComparison.Ordinal))
        {
            errors["identityIssuer"] = ["Use the API's configured identity issuer."];
        }

        if (!UserAccount.IsValidSubject(request.IdentitySubject))
        {
            errors["identitySubject"] = ["Supply a valid external subject of up to 255 characters."];
        }

        if (memberships.Length > 100 || memberships.Any(membership => membership is null || membership.StoreId == Guid.Empty ||
                StoreRoles.GetPermissions(membership.Role) == StorePermissions.None) ||
            memberships.Select(membership => membership.StoreId).Distinct().Count() != memberships.Length)
        {
            errors["memberships"] = ["Supply up to 100 distinct stores, each with a valid store ID and role."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var result = await directory.ProvisionAsync(ApplicationAuthorization.GetActorId(http), request.IdentityIssuer, request.IdentitySubject,
            memberships, DateTime.UtcNow, cancellationToken);
        return result.Status switch
        {
            UserProvisioningStatus.DuplicateIdentity => TypedResults.Problem(statusCode: StatusCodes.Status409Conflict,
                title: "Identity already provisioned", detail: "An application account already exists for this external identity.",
                extensions: new Dictionary<string, object?> { ["code"] = "identity-already-provisioned" }),
            UserProvisioningStatus.StoreNotFound => TypedResults.NotFound(),
            _ => TypedResults.CreatedAtRoute(result.User, "GetAdminUser", new { userId = result.User!.Id })
        };
    }

    private static async Task<IResult> GetAdminUserAsync(Guid userId, HttpContext http,
        ApplicationUserDirectory directory, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var user = await directory.GetUserAsync(userId, cancellationToken);
        return user is null ? TypedResults.NotFound() : TypedResults.Ok(user);
    }

    private static async Task<IResult> ListUsersAsync([AsParameters] AdminUserListRequest request, HttpContext http,
        ApplicationUserDirectory directory, AdminUserListCursor cursor, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var query = http.Request.Query;
        var errors = new Dictionary<string, string[]>();
        var limit = 25;
        if (query.ContainsKey("limit") && (!int.TryParse(request.Limit, NumberStyles.None, CultureInfo.InvariantCulture, out limit) ||
                limit is < 1 or > 100))
        {
            errors["limit"] = ["Use an integer between 1 and 100."];
        }

        var sort = query.ContainsKey("sort") ? request.Sort : "-createdAt";
        if (sort is not ("createdAt" or "-createdAt"))
        {
            errors["sort"] = ["Use createdAt or -createdAt."];
        }

        bool? enabled = null;
        if (query.ContainsKey("enabled"))
        {
            if (bool.TryParse(request.Enabled, out var filter))
            {
                enabled = filter;
            }
            else
            {
                errors["enabled"] = ["Use true or false."];
            }
        }

        if (query.Keys.Any(parameter => !ListQueryParameters.Contains(parameter, StringComparer.OrdinalIgnoreCase)))
        {
            errors["query"] = ["Use only enabled, sort, limit, and cursor."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var scope = new AdminUserListScope(ApplicationAuthorization.GetActorId(http), enabled, sort == "-createdAt", limit);
        AdminUserPosition? after = null;
        if (query.ContainsKey("cursor"))
        {
            after = cursor.Decode(request.Cursor ?? string.Empty, scope);
            if (after is null)
            {
                return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid cursor",
                    detail: "Use a valid cursor from a previous page with the same query options.",
                    extensions: new Dictionary<string, object?> { ["code"] = "invalid-cursor" });
            }
        }

        var users = await directory.ListUsersAsync(enabled, scope.Descending, after, limit, cancellationToken);
        string? nextCursor = null;
        if (users.Count > limit)
        {
            users.RemoveAt(limit);
            nextCursor = cursor.Encode(scope, new AdminUserPosition(users[^1].CreatedAt, users[^1].Id));
        }

        return TypedResults.Ok(new AdminUserPage(users, nextCursor));
    }

    private static async Task<IResult> GetMembershipAsync(Guid userId, Guid storeId, HttpContext http,
        ApplicationUserDirectory directory, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var grant = await directory.GetMembershipAsync(userId, storeId, cancellationToken);
        return grant is null ? TypedResults.NotFound() : TypedResults.Ok(grant);
    }

    private static async Task<IResult> UpsertMembershipAsync(Guid userId, Guid storeId, UpsertMembershipRequest request, HttpContext http,
        ApplicationUserDirectory directory, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (StoreRoles.GetPermissions(request.Role) == StorePermissions.None)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["role"] = ["Use viewer, associate, or manager."] });
        }

        var result = await directory.ChangeMembershipAsync(ApplicationAuthorization.GetActorId(http), userId, storeId, request.Role,
            cancellationToken);
        return result.Status switch
        {
            MembershipChangeStatus.Missing => TypedResults.NotFound(),
            MembershipChangeStatus.Created => TypedResults.CreatedAtRoute(result.Grant, GetMembershipRoute, new { userId, storeId }),
            _ => TypedResults.Ok(result.Grant)
        };
    }

    private static async Task<IResult> RevokeMembershipAsync(Guid userId, Guid storeId, HttpContext http,
        ApplicationUserDirectory directory, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var result = await directory.ChangeMembershipAsync(ApplicationAuthorization.GetActorId(http), userId, storeId, null, cancellationToken);
        return result.Status == MembershipChangeStatus.Missing ? TypedResults.NotFound() : TypedResults.NoContent();
    }

    private sealed class AdminUserListRequest
    {
        [FromQuery(Name = "enabled")]
        public string? Enabled { get; init; }

        [FromQuery(Name = "sort")]
        public string? Sort { get; init; }

        [FromQuery(Name = "limit")]
        public string? Limit { get; init; }

        [FromQuery(Name = "cursor")]
        public string? Cursor { get; init; }
    }

    private sealed record AdminUserPage(IReadOnlyList<AdminUserSummary> Items, string? NextCursor);

    private sealed record UpsertMembershipRequest(string Role);

    private sealed record ProvisionUserRequest(string IdentityIssuer, string IdentitySubject, InitialStoreMembership[]? Memberships = null);
}
