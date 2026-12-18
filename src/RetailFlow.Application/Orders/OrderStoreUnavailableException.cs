namespace RetailFlow.Application.Orders;

public sealed class OrderStoreUnavailableException()
    : InvalidOperationException("The store is unavailable for new orders.")
{
}
