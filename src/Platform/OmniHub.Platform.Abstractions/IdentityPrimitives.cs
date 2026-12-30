using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace OmniHub.Platform.Abstractions;

/// <summary>
/// Built-in workspace role presets that expand to canonical capability sets.
/// Endpoints should authorize against <see cref="TenantPermissions"/> rather than hardcoding role names.
/// </summary>
public static class TenantRoles
{
    public const string Admin = "Admin";
    public const string Operator = "Operator";
    public const string Packer = "Packer";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Admin,
        Operator,
        Packer,
    };

    public static string NormalizeOrThrow(string role)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        var trimmed = role.Trim();
        if (string.Equals(trimmed, Admin, StringComparison.OrdinalIgnoreCase)) return Admin;
        if (string.Equals(trimmed, Operator, StringComparison.OrdinalIgnoreCase)) return Operator;
        if (string.Equals(trimmed, Packer, StringComparison.OrdinalIgnoreCase)) return Packer;

        throw new ArgumentException($"Unsupported role '{role}'. Allowed: Admin, Operator, Packer.", nameof(role));
    }
}

/// <summary>
/// Granular tenant capabilities checked at API trust boundaries.
/// </summary>
public static class TenantPermissions
{
    public const string OrdersRead = "orders:read";
    public const string OrdersWrite = "orders:write";
    public const string OrdersPack = "orders:pack";
    public const string InventoryRead = "inventory:read";
    public const string InventoryWrite = "inventory:write";
    public const string CatalogWrite = "catalog:write";
    public const string IntegrationsManage = "integrations:manage";
    public const string AutomationsManage = "automations:manage";
    public const string InvoicingIssue = "invoicing:issue";
    public const string UsersManage = "users:manage";

    public static readonly IReadOnlyList<string> All =
    [
        OrdersRead,
        OrdersWrite,
        OrdersPack,
        InventoryRead,
        InventoryWrite,
        CatalogWrite,
        IntegrationsManage,
        AutomationsManage,
        InvoicingIssue,
        UsersManage,
    ];

    private static readonly HashSet<string> ValidSet = new(All, StringComparer.Ordinal);

    private static readonly string[] PackerPermissions =
    [
        OrdersRead,
        OrdersPack,
        InventoryRead,
    ];

    private static readonly string[] OperatorPermissions =
    [
        OrdersRead,
        OrdersWrite,
        OrdersPack,
        InventoryRead,
        InventoryWrite,
        CatalogWrite,
        AutomationsManage,
        InvoicingIssue,
    ];

    public static IReadOnlyList<string> ExpandEffectivePermissions(
        string role,
        IEnumerable<string>? extraPermissions = null)
    {
        var normalizedRole = TenantRoles.NormalizeOrThrow(role);
        var set = new SortedSet<string>(StringComparer.Ordinal);

        IEnumerable<string> basePerms = normalizedRole switch
        {
            TenantRoles.Admin => All,
            TenantRoles.Operator => OperatorPermissions,
            TenantRoles.Packer => PackerPermissions,
            _ => [],
        };

        foreach (var p in basePerms)
        {
            set.Add(p);
        }

        if (extraPermissions is not null)
        {
            foreach (var raw in extraPermissions)
            {
                var perm = NormalizeOrThrow(raw);
                set.Add(perm);
            }
        }

        return [.. set];
    }

    public static string NormalizeOrThrow(string permission)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        var normalized = permission.Trim().ToLowerInvariant();
        if (!ValidSet.Contains(normalized))
        {
            throw new ArgumentException($"Unknown permission '{permission}'.", nameof(permission));
        }

        return normalized;
    }
}

/// <summary>
/// Authenticated user claims resolved from HMAC-verified EdgeProxy headers on each request.
/// </summary>
public interface IUserContext
{
    Guid UserId { get; }
    bool IsAuthenticated { get; }
    bool IsPlatformAdmin { get; }
    bool MustChangePassword { get; }
    IReadOnlySet<string> Permissions { get; }

    bool HasPermission(string permission) =>
        IsPlatformAdmin || Permissions.Contains(permission);
}

/// <summary>
/// Endpoint metadata declaring the granular permission required to invoke a tenant-scoped API route.
/// A <c>null</c> <see cref="Permission"/> explicitly allows any authenticated tenant member;
/// omitting this metadata on a <c>/api/*</c> route fails closed with 403 Forbidden.
/// </summary>
public sealed record RequiredPermissionMetadata(string? Permission)
{
    public static readonly RequiredPermissionMetadata AnyTenantMember = new((string?)null);
}

/// <summary>
/// Single source of truth for the EdgeProxy -> Api internal identity header names
/// and full-claim HMAC-SHA256 wire format (APOSD Ch. 5: eliminates cross-host duplication).
/// </summary>
public static class EdgeIdentitySigner
{
    public const string TenantIdHeader = "X-Tenant-Id";
    public const string TenantSlugHeader = "X-Tenant-Slug";
    public const string UserIdHeader = "X-User-Id";
    public const string UserPermissionsHeader = "X-User-Permissions";
    public const string PlatformAdminHeader = "X-Platform-Admin";
    public const string MustChangePasswordHeader = "X-Must-Change-Password";
    public const string ActorTypeHeader = "X-Actor-Type";
    public const string OnBehalfOfUserIdHeader = "X-On-Behalf-Of-User-Id";
    public const string CorrelationIdHeader = "X-Correlation-Id";
    public const string CausationIdHeader = "X-Causation-Id";
    public const string TimestampHeader = "X-OmniHub-Edge-Timestamp";
    public const string SignatureHeader = "X-OmniHub-Edge-Sig";

    public static readonly string[] AllInternalHeaders =
    [
        TenantIdHeader,
        TenantSlugHeader,
        UserIdHeader,
        UserPermissionsHeader,
        PlatformAdminHeader,
        MustChangePasswordHeader,
        ActorTypeHeader,
        OnBehalfOfUserIdHeader,
        CausationIdHeader,
        TimestampHeader,
        SignatureHeader,
        "X-OmniHub-Worker-Key",
        "X-OmniHub-Admin-Key",
    ];

    private const string SignatureVersionPrefix = "v2:";
    private static readonly long MinUnixSeconds = DateTimeOffset.MinValue.ToUnixTimeSeconds();
    private static readonly long MaxUnixSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    public static string BuildCanonicalPermissions(IEnumerable<string> permissions) =>
        string.Join(',', permissions.OrderBy(p => p, StringComparer.Ordinal));

    public static string ComputeSignature(
        string signingKey,
        Guid tenantId,
        string tenantSlug,
        Guid userId,
        bool isPlatformAdmin,
        bool mustChangePassword,
        string permissionsCsv,
        long unixTimestampSeconds,
        string actorType = ActorTypes.Human,
        Guid? onBehalfOfUserId = null)
    {
        if (!ActorTypes.TryParse(actorType, out var parsedActorType))
        {
            throw new ArgumentException($"Unsupported actorType '{actorType}'.", nameof(actorType));
        }

        var platformFlag = isPlatformAdmin ? "1" : "0";
        var mustChangeFlag = mustChangePassword ? "1" : "0";
        var normalizedActorType = ActorTypes.ToStorageToken(parsedActorType);
        var oboToken = onBehalfOfUserId is { } obo && obo != Guid.Empty ? obo.ToString("D") : string.Empty;

        // Versioned newline-delimited framing prevents ambiguity with colons inside permission tokens (e.g. orders:read).
        var payload = $"v2\n{tenantId:D}\n{tenantSlug}\n{userId:D}\n{platformFlag}\n{mustChangeFlag}\n{permissionsCsv}\n{normalizedActorType}\n{oboToken}\n{unixTimestampSeconds}";
        return SignatureVersionPrefix + Convert.ToHexStringLower(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingKey), Encoding.UTF8.GetBytes(payload)));
    }

    public static bool VerifySignature(
        string signingKey,
        Guid tenantId,
        string tenantSlug,
        Guid userId,
        bool isPlatformAdmin,
        bool mustChangePassword,
        string permissionsCsv,
        long unixTimestampSeconds,
        string providedSignature,
        DateTimeOffset now,
        TimeSpan maxSkew,
        string actorType = ActorTypes.Human,
        Guid? onBehalfOfUserId = null)
    {
        if (unixTimestampSeconds < MinUnixSeconds || unixTimestampSeconds > MaxUnixSeconds)
        {
            return false;
        }

        if (!ActorTypes.TryParse(actorType, out _))
        {
            return false;
        }

        var signedAt = DateTimeOffset.FromUnixTimeSeconds(unixTimestampSeconds);
        if (Math.Abs((now - signedAt).TotalSeconds) > maxSkew.TotalSeconds)
        {
            return false;
        }

        var expected = ComputeSignature(
            signingKey,
            tenantId,
            tenantSlug,
            userId,
            isPlatformAdmin,
            mustChangePassword,
            permissionsCsv,
            unixTimestampSeconds,
            actorType,
            onBehalfOfUserId);

        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var providedBytes = Encoding.UTF8.GetBytes(providedSignature.Trim().ToLowerInvariant());
        return expectedBytes.Length == providedBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }

    public static bool TryParseTimestamp(string? rawTimestamp, out long unixSeconds) =>
        long.TryParse(rawTimestamp, NumberStyles.Integer, CultureInfo.InvariantCulture, out unixSeconds);
}
