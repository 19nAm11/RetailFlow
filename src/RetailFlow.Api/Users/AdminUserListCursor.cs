using Microsoft.AspNetCore.DataProtection;
using RetailFlow.Api.Http;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.Api.Users;

internal sealed record AdminUserListScope(Guid ActorId, bool? Enabled, bool Descending, int Limit);

internal sealed class AdminUserListCursor(IDataProtectionProvider provider)
    : ListCursor<AdminUserListScope, AdminUserPosition>(provider, "RetailFlow.Api.AdminUserList.v1");
