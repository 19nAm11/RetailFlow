using RetailFlow.Domain.Stores;

namespace RetailFlow.Application.Stores;

internal static class StoreFieldValidation
{
    public static string Message(string field) => field switch
    {
        "code" => $"Use 1 to {Store.MaxCodeLength} ASCII characters. Start with a letter or digit and use only letters, digits, hyphens, or underscores.",
        "name" => $"Supply a name of 1 to {Store.MaxNameLength} characters without control characters.",
        "city" => $"Supply a city of 1 to {Store.MaxLocationFieldLength} characters without control characters.",
        "region" => $"Supply a region of at most {Store.MaxLocationFieldLength} characters without control characters.",
        _ => "Supply a two-letter ASCII country code."
    };
}
