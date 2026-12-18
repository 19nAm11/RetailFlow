using Microsoft.AspNetCore.DataProtection;
using RetailFlow.Api.Http;
using RetailFlow.Application.Catalog;

namespace RetailFlow.Api.Products;

internal sealed record ProductListScope(Guid ActorId, ProductListOptions Options);

internal sealed class ProductListCursor(IDataProtectionProvider provider)
    : ListCursor<ProductListScope, ProductListPosition>(provider, "RetailFlow.Api.ProductList.v1", maxCursorLength: 4096);
