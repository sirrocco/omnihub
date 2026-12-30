namespace OmniHub.Platform.Abstractions;

/// <summary>
/// Centralized fail-fast secret validator for non-Development host startups.
/// Prevents accidental production boot with empty, short, or uncommitted placeholder keys.
/// </summary>
public static class ProductionSecretValidator
{
    public const int MinimumSecretLength = 32;

    public static void ValidateRequired(string serviceName, params (string KeyName, string? Value)[] secrets)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        ArgumentNullException.ThrowIfNull(secrets);

        List<string>? invalidKeys = null;
        foreach (var (keyName, value) in secrets)
        {
            if (IsWeakOrPlaceholder(value))
            {
                invalidKeys ??= [];
                invalidKeys.Add(keyName);
            }
        }

        if (invalidKeys is { Count: > 0 })
        {
            throw new InvalidOperationException(
                $"Production {serviceName} requires strong non-placeholder secrets (at least {MinimumSecretLength} characters) for: {string.Join(", ", invalidKeys)}.");
        }
    }

    public static bool IsWeakOrPlaceholder(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var trimmed = value.Trim();
        return trimmed.Length < MinimumSecretLength ||
               trimmed.Contains("CHANGE_ME", StringComparison.OrdinalIgnoreCase);
    }
}
