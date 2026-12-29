using OmniHub.Platform.Abstractions;

namespace OmniHub.ControlPlane.Contracts;

public sealed record AuthenticatedSession(
    Guid SessionId,
    string SessionToken,
    Guid UserId,
    string Email,
    string DisplayName,
    TenantId TenantId,
    string TenantSlug,
    string Role,
    IReadOnlyList<string> Permissions,
    bool IsPlatformAdmin,
    bool MustChangePassword,
    DateTimeOffset ExpiresAt);

public sealed record ValidatedSession(
    Guid SessionId,
    Guid UserId,
    string Email,
    string DisplayName,
    TenantId TenantId,
    string TenantSlug,
    string Role,
    IReadOnlyList<string> Permissions,
    bool IsPlatformAdmin,
    bool MustChangePassword,
    DateTimeOffset ExpiresAt);

public abstract record AuthenticationOutcome
{
    public sealed record Succeeded(AuthenticatedSession Session) : AuthenticationOutcome;
    public sealed record InvalidCredentials : AuthenticationOutcome;
    public sealed record LockedOut(DateTimeOffset LockedUntil) : AuthenticationOutcome;
}

public sealed record AuthenticateCommand(
    string TenantSlug,
    string Email,
    string Password,
    string? ClientIp = null);

public sealed record ProvisionMemberCommand(
    TenantId TenantId,
    string Email,
    string DisplayName,
    string? InitialPassword,
    string Role,
    IReadOnlyList<string>? ExtraPermissions = null,
    bool IsPlatformAdmin = false,
    bool MustChangePassword = true,
    Guid? ActorUserId = null);

public sealed record UpdateMemberAccessCommand(
    TenantId TenantId,
    Guid TargetUserId,
    string Role,
    IReadOnlyList<string>? ExtraPermissions = null,
    bool Disabled = false,
    Guid? ActorUserId = null);

public sealed record ResetMemberPasswordCommand(
    TenantId TenantId,
    Guid TargetUserId,
    string TemporaryPassword,
    Guid? ActorUserId = null);

public sealed record ChangeOwnPasswordCommand(
    Guid UserId,
    string CurrentPassword,
    string NewPassword,
    Guid? KeepSessionId = null);

public sealed record TenantMemberSummary(
    Guid UserId,
    string Email,
    string DisplayName,
    string Role,
    IReadOnlyList<string> ExtraPermissions,
    IReadOnlyList<string> EffectivePermissions,
    bool IsPlatformAdmin,
    bool MustChangePassword,
    bool IsDisabled,
    DateTimeOffset CreatedAt);

/// <summary>
/// Deep ControlPlane identity &amp; session facade encapsulating PBKDF2 password hashing,
/// timing-safe verification, brute-force lockout, server-backed opaque sessions,
/// permission expansion, and immutable security audit logging (APOSD Ch. 4 &amp; Secure by Design).
/// </summary>
public interface IIdentityService
{
    Task<AuthenticationOutcome> AuthenticateAsync(AuthenticateCommand command, CancellationToken ct = default);
    Task<ValidatedSession?> ValidateSessionAsync(string sessionToken, string expectedTenantSlug, CancellationToken ct = default);
    Task RevokeSessionAsync(string sessionToken, CancellationToken ct = default);
    Task<int> RevokeAllUserSessionsAsync(Guid userId, TenantId? tenantId = null, Guid? actorUserId = null, CancellationToken ct = default);
    Task<bool> ChangeOwnPasswordAsync(ChangeOwnPasswordCommand command, CancellationToken ct = default);
    Task<TenantMemberSummary> ProvisionMemberAsync(ProvisionMemberCommand command, CancellationToken ct = default);
    Task<TenantMemberSummary?> UpdateMemberAccessAsync(UpdateMemberAccessCommand command, CancellationToken ct = default);
    Task<bool> ResetMemberPasswordAsync(ResetMemberPasswordCommand command, CancellationToken ct = default);
    Task<IReadOnlyList<TenantMemberSummary>> ListMembersAsync(TenantId tenantId, CancellationToken ct = default);
}
