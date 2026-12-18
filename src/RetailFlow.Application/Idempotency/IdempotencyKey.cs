namespace RetailFlow.Application.Idempotency;

public static class IdempotencyKey
{
    public const int MaxLength = 128;

    public static bool IsValid(string? key) =>
        key is { Length: > 0 and <= MaxLength } &&
        key.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');
}
