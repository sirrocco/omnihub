using System.Text;
using System.Text.RegularExpressions;

namespace OmniHub.Platform.Abstractions;

/// <summary>
/// Marks a contract property or parameter as containing untrusted external free text authored by
/// buyers, marketplaces, couriers, or suppliers (ADR-007 / STRIDE: Indirect Prompt Injection).
/// Any future AI component inspecting marked fields must isolate them in a zero-tool quarantined reader.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter | AttributeTargets.Field, AllowMultiple = false, Inherited = true)]
public sealed class UntrustedExternalTextAttribute(string source) : Attribute
{
    public string Source { get; } = string.IsNullOrWhiteSpace(source)
        ? throw new ArgumentException("Taint source label is required.", nameof(source))
        : source.Trim();
}

/// <summary>
/// Single centralized, linear-time (<see cref="RegexOptions.NonBacktracking"/>) sanitizer for
/// diagnostic payloads, correlation headers, shadow summaries, and operator/AI-facing timelines
/// (ADR-007, APOSD Ch. 5, Secure by Design).
/// </summary>
public static partial class DiagnosticSanitizer
{
    private const int DefaultMaxDiagnosticLength = 500;
    private const int MaxCorrelationIdLength = 128;
    private const int MaxScanInputLength = 16_384;
    private const int RegexTimeoutMs = 100;
    private const string TimeoutFallback = "[REDACTED_UNSAFE_DIAGNOSTIC]";

    [GeneratedRegex(@"^[a-zA-Z0-9._:/-]{1,128}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, RegexTimeoutMs)]
    private static partial Regex SafeCorrelationIdPattern();

    [GeneratedRegex(@"(?i)\b(bearer|basic|token|apikey|digest)\s+[^\s""',;}{]{4,512}", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, RegexTimeoutMs)]
    private static partial Regex AuthHeaderTokenPattern();

    [GeneratedRegex(@"\beyJ[a-zA-Z0-9_-]{10,512}\.[a-zA-Z0-9_-]{10,512}\.[a-zA-Z0-9_-]{10,512}\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, RegexTimeoutMs)]
    private static partial Regex JwtPattern();

    [GeneratedRegex(@"\b(?:shpat|shpss|shpca|sk_live|sk_test|pk_live|ghp|gho|xoxb|xoxp)_[a-zA-Z0-9_-]{8,256}\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, RegexTimeoutMs)]
    private static partial Regex KnownVendorTokenPattern();

    [GeneratedRegex(@"(?i)\bomnihub_session=[^\s;,'""]{4,512}", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, RegexTimeoutMs)]
    private static partial Regex SessionCookiePattern();

    // Matches JSON-quoted keys ("access_token": "..."), spaced quoted secrets (password="my secret"),
    // truncated quoted secrets (api_key="unterminated), headers (Authorization: ..., Cookie: ...), and key=value tokens.
    [GeneratedRegex(
        @"(?i)\b(api[_-]?key|x-api-key|access[_-]?token|refresh[_-]?token|client[_-]?secret|webhook[_-]?secret|session[_-]?token|private[_-]?key|auth[_-]?token|password|passwd|secret|token|authorization|set-cookie|cookie)[""']?\s*([:=])\s*(?:""[^""\r\n]{1,256}""|""[^\s""',;}{&]{1,256}|'[^'\r\n]{1,256}'|'[^\s""',;}{&]{1,256}|[^\s""',;}{&]{3,256})",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        RegexTimeoutMs)]
    private static partial Regex KeyValueSecretPattern();

    [GeneratedRegex(@"\b[a-zA-Z0-9._%+-]{1,64}@[a-zA-Z0-9.-]{1,253}\.[a-zA-Z]{2,24}\b", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, RegexTimeoutMs)]
    private static partial Regex EmailPattern();

    // Matches international (+CC ...), grouped local (07xx xxx xxx, (021) 123-4567), and RO 10-digit mobile (07xxxxxxxx)
    // without matching ISO dates (2026-12-30) or ungrouped courier AWB tracking numbers.
    [GeneratedRegex(
        @"(?:\+\d{1,3}[\s().-]?(?:\d[\s().-]?){6,14}\d|\b0\d{2,3}[\s.-]\d{3}[\s.-]\d{3,4}\b|\(\d{2,4}\)\s?\d{3}[\s.-]?\d{3,4}\b|\b07\d{8}\b)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
        RegexTimeoutMs)]
    private static partial Regex PhonePattern();

    /// <summary>
    /// Validates and normalizes an inbound correlation/causation header value; returns null if missing or unsafe.
    /// </summary>
    public static string? SanitizeCorrelationId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length > MaxCorrelationIdLength)
        {
            return null;
        }

        try
        {
            return SafeCorrelationIdPattern().IsMatch(trimmed) ? trimmed : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>
    /// Redacts known credentials, bearer/token headers, session cookies, JWTs, JSON secrets,
    /// and key/value secret pairs from diagnostic text in guaranteed linear time.
    /// </summary>
    public static string RedactSecrets(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var bounded = text.Length <= MaxScanInputLength ? text : text[..MaxScanInputLength];
        try
        {
            var result = SessionCookiePattern().Replace(bounded, "omnihub_session=[REDACTED]");
            result = AuthHeaderTokenPattern().Replace(result, "$1 [REDACTED]");
            result = JwtPattern().Replace(result, "[REDACTED_JWT]");
            result = KnownVendorTokenPattern().Replace(result, "[REDACTED_TOKEN]");
            result = KeyValueSecretPattern().Replace(result, "$1$2[REDACTED]");
            return result;
        }
        catch (RegexMatchTimeoutException)
        {
            return TimeoutFallback;
        }
    }

    /// <summary>
    /// Masks email addresses and phone numbers in addition to redacting secrets for diagnostic/AI exports.
    /// </summary>
    public static string RedactSecretsAndPii(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var result = RedactSecrets(text);
        if (string.Equals(result, TimeoutFallback, StringComparison.Ordinal))
        {
            return result;
        }

        try
        {
            result = EmailPattern().Replace(result, "[REDACTED_EMAIL]");
            result = PhonePattern().Replace(result, "[REDACTED_PHONE]");
            return result;
        }
        catch (RegexMatchTimeoutException)
        {
            return TimeoutFallback;
        }
    }

    /// <summary>
    /// Bounds raw input before scanning, strips control characters, redacts secrets (and optionally PII),
    /// and clamps final length for safe storage or display.
    /// </summary>
    public static string SanitizeDiagnosticText(
        string? text,
        int maxLength = DefaultMaxDiagnosticLength,
        bool redactPii = false)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var limit = Math.Clamp(maxLength, 16, 4000);
        // Bound raw scan window BEFORE regex execution to prevent DoS on multi-MB external payloads
        // while keeping enough headroom to redact secrets spanning near the truncation boundary.
        var scanLimit = Math.Min(MaxScanInputLength, Math.Max(limit * 4, 2048));
        var trimmed = text.Trim();
        var preBounded = trimmed.Length <= scanLimit ? trimmed : trimmed[..scanLimit];

        var cleaned = StripControlChars(preBounded);
        var redacted = redactPii ? RedactSecretsAndPii(cleaned) : RedactSecrets(cleaned);
        return redacted.Length <= limit ? redacted : redacted[..limit];
    }

    private static string StripControlChars(string input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var ch in input)
        {
            if (ch is '\r' or '\n' or '\t')
            {
                sb.Append(' ');
            }
            else if (!char.IsControl(ch))
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }
}
