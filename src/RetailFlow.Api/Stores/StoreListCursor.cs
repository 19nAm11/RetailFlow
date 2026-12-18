using Microsoft.AspNetCore.DataProtection;
using RetailFlow.Api.Http;
using RetailFlow.Infrastructure.Persistence;

namespace RetailFlow.Api.Stores;

internal sealed record StoreListScope(Guid ActorId, bool AllStores, string? Code, bool Descending, int Limit,
    string? Search = null, bool? IsActive = null);

internal sealed class StoreListCursor(IDataProtectionProvider provider)
    : ListCursor<StoreListScope, StorePagePosition>(provider, "RetailFlow.Api.StoreList.v1");
