using System.Security.Cryptography;
using System.Text;
using Dapper;
using OmniHub.ControlPlane.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;

namespace OmniHub.ControlPlane.Module;

internal sealed class IdentityService(
    ITenantDbRouter dbRouter,
    TimeProvider timeProvider,
    IOperationContext operationContext) : IIdentityService
{
    private const int SaltBytes = 16;
    private const int HashBytes = 32;
    private const int Pbkdf2Iterations = 210_000;
    private const int MaxFailedAttempts = 5;
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(12);
    private static readonly TimeSpan LastSeenThrottle = TimeSpan.FromMinutes(5);

    // Precomputed dummy hash used when an account or tenant does not exist to prevent timing-based email enumeration.
    private static readonly string DummyPasswordHash = HashPassword("dummy-timing-shield-password-do-not-use");

    public async Task<AuthenticationOutcome> AuthenticateAsync(AuthenticateCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var slug = command.TenantSlug?.Trim().ToLowerInvariant() ?? string.Empty;
        var email = NormalizeEmail(command.Email);
        var password = command.Password ?? string.Empty;

        if (string.IsNullOrWhiteSpace(slug) || string.IsNullOrWhiteSpace(email) || string.IsNullOrEmpty(password))
        {
            VerifyPassword(password, DummyPasswordHash);
            return new AuthenticationOutcome.InvalidCredentials();
        }

        await using var conn = await dbRouter.OpenControlPlaneConnectionAsync(ct).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();

        var candidate = await conn.QuerySingleOrDefaultAsync<AuthCandidateRow>(
            """
            SELECT u.user_id AS UserId,
                   u.email AS Email,
                   u.display_name AS DisplayName,
                   u.password_hash AS PasswordHash,
                   u.is_platform_admin AS IsPlatformAdmin,
                   u.must_change_password AS MustChangePassword,
                   u.failed_login_attempts AS FailedLoginAttempts,
                   u.locked_until AS LockedUntil,
                   u.disabled_at AS UserDisabledAt,
                   t.tenant_id AS TenantId,
                   t.slug AS TenantSlug,
                   m.role AS Role,
                   m.extra_permissions AS ExtraPermissions,
                   m.disabled_at AS MembershipDisabledAt
            FROM control_plane.users u
            JOIN control_plane.tenants t ON t.slug = @Slug
            LEFT JOIN control_plane.tenant_memberships m
                   ON m.tenant_id = t.tenant_id AND m.user_id = u.user_id
            WHERE lower(u.email) = @Email;
            """,
            new { Slug = slug, Email = email }).ConfigureAwait(false);

        if (candidate is null ||
            candidate.UserDisabledAt is not null ||
            (!candidate.IsPlatformAdmin && (candidate.Role is null || candidate.MembershipDisabledAt is not null)))
        {
            // Constant-time shield so unknown emails/non-members take the same time as wrong passwords.
            VerifyPassword(password, DummyPasswordHash);
            return new AuthenticationOutcome.InvalidCredentials();
        }

        if (candidate.LockedUntil is not null && candidate.LockedUntil > now)
        {
            return new AuthenticationOutcome.LockedOut(candidate.LockedUntil.Value);
        }

        if (!VerifyPassword(password, candidate.PasswordHash))
        {
            // DDIA Ch. 7: Atomic counter increment + lockout expiry reset prevents lost updates under concurrent login attempts.
            var lockoutState = await conn.QuerySingleAsync<LockoutUpdateRow>(
                """
                UPDATE control_plane.users
                SET failed_login_attempts = CASE
                        WHEN locked_until IS NOT NULL AND locked_until <= @Now THEN 1
                        ELSE failed_login_attempts + 1
                    END,
                    locked_until = CASE
                        WHEN (CASE WHEN locked_until IS NOT NULL AND locked_until <= @Now THEN 1 ELSE failed_login_attempts + 1 END) >= @MaxAttempts
                            THEN @LockoutUntil
                        ELSE NULL
                    END
                WHERE user_id = @UserId
                RETURNING failed_login_attempts AS FailedLoginAttempts,
                          locked_until AS LockedUntil;
                """,
                new
                {
                    Now = now,
                    MaxAttempts = MaxFailedAttempts,
                    LockoutUntil = now.Add(LockoutDuration),
                    candidate.UserId,
                }).ConfigureAwait(false);

            await WriteAuditAsync(
                conn,
                candidate.TenantId,
                actorUserId: candidate.UserId,
                targetUserId: candidate.UserId,
                eventType: lockoutState.LockedUntil is not null ? "AUTH_LOCKED_OUT" : "AUTH_LOGIN_FAILED",
                details: $"attempt={lockoutState.FailedLoginAttempts}",
                now).ConfigureAwait(false);

            return lockoutState.LockedUntil is not null
                ? new AuthenticationOutcome.LockedOut(lockoutState.LockedUntil.Value)
                : new AuthenticationOutcome.InvalidCredentials();
        }

        var effectiveRole = candidate.Role ?? TenantRoles.Admin;
        var permissions = TenantPermissions.ExpandEffectivePermissions(effectiveRole, candidate.ExtraPermissions);

        var sessionId = Guid.CreateVersion7();
        var rawToken = GenerateOpaqueToken();
        var tokenHash = HashSessionToken(rawToken);
        var expiresAt = now.Add(SessionLifetime);

        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        await conn.ExecuteAsync(
            """
            UPDATE control_plane.users
            SET failed_login_attempts = 0,
                locked_until = NULL
            WHERE user_id = @UserId;
            """,
            new { candidate.UserId },
            tx).ConfigureAwait(false);

        await conn.ExecuteAsync(
            """
            INSERT INTO control_plane.sessions
                (session_id, token_hash, user_id, tenant_id, tenant_slug, expires_at, last_seen_at, created_at)
            VALUES
                (@SessionId, @TokenHash, @UserId, @TenantId, @TenantSlug, @ExpiresAt, @Now, @Now);
            """,
            new
            {
                SessionId = sessionId,
                TokenHash = tokenHash,
                candidate.UserId,
                candidate.TenantId,
                candidate.TenantSlug,
                ExpiresAt = expiresAt,
                Now = now,
            },
            tx).ConfigureAwait(false);

        await WriteAuditAsync(
            conn,
            candidate.TenantId,
            actorUserId: candidate.UserId,
            targetUserId: candidate.UserId,
            eventType: "AUTH_LOGIN_SUCCEEDED",
            details: $"role={effectiveRole}",
            now,
            tx).ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);

        return new AuthenticationOutcome.Succeeded(new AuthenticatedSession(
            sessionId,
            rawToken,
            candidate.UserId,
            candidate.Email,
            candidate.DisplayName,
            new TenantId(candidate.TenantId),
            candidate.TenantSlug,
            effectiveRole,
            permissions,
            candidate.IsPlatformAdmin,
            candidate.MustChangePassword,
            expiresAt));
    }

    public async Task<ValidatedSession?> ValidateSessionAsync(
        string sessionToken,
        string expectedTenantSlug,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionToken) || string.IsNullOrWhiteSpace(expectedTenantSlug))
        {
            return null;
        }

        var tokenHash = HashSessionToken(sessionToken.Trim());
        var normalizedSlug = expectedTenantSlug.Trim().ToLowerInvariant();
        var now = timeProvider.GetUtcNow();

        await using var conn = await dbRouter.OpenControlPlaneConnectionAsync(ct).ConfigureAwait(false);

        var row = await conn.QuerySingleOrDefaultAsync<SessionLookupRow>(
            """
            SELECT s.session_id AS SessionId,
                   s.user_id AS UserId,
                   s.tenant_id AS TenantId,
                   s.tenant_slug AS TenantSlug,
                   s.expires_at AS ExpiresAt,
                   s.last_seen_at AS LastSeenAt,
                   u.email AS Email,
                   u.display_name AS DisplayName,
                   u.is_platform_admin AS IsPlatformAdmin,
                   u.must_change_password AS MustChangePassword,
                   u.disabled_at AS UserDisabledAt,
                   m.role AS Role,
                   m.extra_permissions AS ExtraPermissions,
                   m.disabled_at AS MembershipDisabledAt
            FROM control_plane.sessions s
            JOIN control_plane.users u ON u.user_id = s.user_id
            LEFT JOIN control_plane.tenant_memberships m
                   ON m.tenant_id = s.tenant_id AND m.user_id = s.user_id
            WHERE s.token_hash = @TokenHash
              AND s.revoked_at IS NULL
              AND s.expires_at > @Now;
            """,
            new { TokenHash = tokenHash, Now = now }).ConfigureAwait(false);

        if (row is null ||
            !string.Equals(row.TenantSlug, normalizedSlug, StringComparison.OrdinalIgnoreCase) ||
            row.UserDisabledAt is not null ||
            (!row.IsPlatformAdmin && (row.Role is null || row.MembershipDisabledAt is not null)))
        {
            return null;
        }

        // DDIA Ch. 3: Throttle last_seen_at writes (every 5 min) so normal GETs avoid row-lock churn.
        if (now - row.LastSeenAt >= LastSeenThrottle)
        {
            await conn.ExecuteAsync(
                """
                UPDATE control_plane.sessions
                SET last_seen_at = @Now
                WHERE session_id = @SessionId AND revoked_at IS NULL;
                """,
                new { Now = now, row.SessionId }).ConfigureAwait(false);
        }

        var effectiveRole = row.Role ?? TenantRoles.Admin;
        var permissions = TenantPermissions.ExpandEffectivePermissions(effectiveRole, row.ExtraPermissions);

        return new ValidatedSession(
            row.SessionId,
            row.UserId,
            row.Email,
            row.DisplayName,
            new TenantId(row.TenantId),
            row.TenantSlug,
            effectiveRole,
            permissions,
            row.IsPlatformAdmin,
            row.MustChangePassword,
            row.ExpiresAt);
    }

    public async Task RevokeSessionAsync(string sessionToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionToken))
        {
            return;
        }

        var tokenHash = HashSessionToken(sessionToken.Trim());
        var now = timeProvider.GetUtcNow();

        await using var conn = await dbRouter.OpenControlPlaneConnectionAsync(ct).ConfigureAwait(false);
        await conn.ExecuteAsync(
            """
            UPDATE control_plane.sessions
            SET revoked_at = @Now
            WHERE token_hash = @TokenHash AND revoked_at IS NULL;
            """,
            new { Now = now, TokenHash = tokenHash }).ConfigureAwait(false);
    }

    public async Task<int> RevokeAllUserSessionsAsync(
        Guid userId,
        TenantId? tenantId = null,
        Guid? actorUserId = null,
        CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
        {
            return 0;
        }

        var now = timeProvider.GetUtcNow();
        await using var conn = await dbRouter.OpenControlPlaneConnectionAsync(ct).ConfigureAwait(false);

        int count;
        if (tenantId is { IsEmpty: false } tid)
        {
            count = await conn.ExecuteAsync(
                """
                UPDATE control_plane.sessions
                SET revoked_at = @Now
                WHERE user_id = @UserId AND tenant_id = @TenantId AND revoked_at IS NULL;
                """,
                new { Now = now, UserId = userId, TenantId = tid.Value }).ConfigureAwait(false);
        }
        else
        {
            count = await conn.ExecuteAsync(
                """
                UPDATE control_plane.sessions
                SET revoked_at = @Now
                WHERE user_id = @UserId AND revoked_at IS NULL;
                """,
                new { Now = now, UserId = userId }).ConfigureAwait(false);
        }

        await WriteAuditAsync(
            conn,
            tenantId?.Value,
            actorUserId,
            userId,
            "AUTH_SESSIONS_REVOKED",
            $"count={count}",
            now).ConfigureAwait(false);

        return count;
    }

    public async Task<bool> ChangeOwnPasswordAsync(ChangeOwnPasswordCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ValidatePasswordStrength(command.NewPassword);

        if (command.UserId == Guid.Empty || string.IsNullOrEmpty(command.CurrentPassword))
        {
            return false;
        }

        await using var conn = await dbRouter.OpenControlPlaneConnectionAsync(ct).ConfigureAwait(false);
        var currentHash = await conn.QuerySingleOrDefaultAsync<string>(
            """
            SELECT password_hash
            FROM control_plane.users
            WHERE user_id = @UserId AND disabled_at IS NULL;
            """,
            new { command.UserId }).ConfigureAwait(false);

        if (currentHash is null || !VerifyPassword(command.CurrentPassword, currentHash))
        {
            return false;
        }

        var newHash = HashPassword(command.NewPassword);
        var now = timeProvider.GetUtcNow();

        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        await conn.ExecuteAsync(
            """
            UPDATE control_plane.users
            SET password_hash = @NewHash,
                must_change_password = FALSE,
                failed_login_attempts = 0,
                locked_until = NULL
            WHERE user_id = @UserId;
            """,
            new { NewHash = newHash, command.UserId },
            tx).ConfigureAwait(false);

        // OWASP ASVS V3.3.3: Revoke all other active sessions on password change.
        var revokedOthers = await conn.ExecuteAsync(
            """
            UPDATE control_plane.sessions
            SET revoked_at = @Now
            WHERE user_id = @UserId
              AND revoked_at IS NULL
              AND (@KeepSessionId IS NULL OR session_id <> @KeepSessionId);
            """,
            new { Now = now, command.UserId, command.KeepSessionId },
            tx).ConfigureAwait(false);

        await WriteAuditAsync(
            conn,
            tenantId: null,
            actorUserId: command.UserId,
            targetUserId: command.UserId,
            eventType: "AUTH_PASSWORD_CHANGED",
            details: $"self-service;revoked_other_sessions={revokedOthers}",
            now,
            tx).ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);

        return true;
    }

    public async Task<TenantMemberSummary> ProvisionMemberAsync(ProvisionMemberCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.TenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId is required.", nameof(command));
        }

        var email = NormalizeEmail(command.Email);
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@', StringComparison.Ordinal))
        {
            throw new ArgumentException("A valid email address is required.", nameof(command));
        }

        var displayName = string.IsNullOrWhiteSpace(command.DisplayName) ? email : command.DisplayName.Trim();
        var normalizedRole = TenantRoles.NormalizeOrThrow(command.Role);
        var extraPerms = NormalizeExtraPermissions(command.ExtraPermissions);
        var now = timeProvider.GetUtcNow();

        // DDIA Ch. 7: Perform expensive PBKDF2 hashing OUTSIDE any open PostgreSQL transaction.
        string? precomputedHash = null;
        if (!string.IsNullOrEmpty(command.InitialPassword))
        {
            ValidatePasswordStrength(command.InitialPassword);
            precomputedHash = HashPassword(command.InitialPassword);
        }

        await using var conn = await dbRouter.OpenControlPlaneConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        var candidateUserId = Guid.CreateVersion7();
        if (precomputedHash is not null)
        {
            // Concurrency-safe insert: avoids 23505 race when two requests provision the same new email simultaneously.
            await conn.ExecuteAsync(
                """
                INSERT INTO control_plane.users
                    (user_id, email, display_name, password_hash, is_platform_admin, must_change_password, created_at)
                VALUES
                    (@UserId, @Email, @DisplayName, @PasswordHash, @IsPlatformAdmin, @MustChangePassword, @CreatedAt)
                ON CONFLICT (lower(email)) DO NOTHING;
                """,
                new
                {
                    UserId = candidateUserId,
                    Email = email,
                    DisplayName = displayName,
                    PasswordHash = precomputedHash,
                    command.IsPlatformAdmin,
                    command.MustChangePassword,
                    CreatedAt = now,
                },
                tx).ConfigureAwait(false);
        }

        var existingUser = await conn.QuerySingleOrDefaultAsync<ExistingUserRow>(
            """
            SELECT user_id AS UserId,
                   display_name AS DisplayName,
                   is_platform_admin AS IsPlatformAdmin,
                   must_change_password AS MustChangePassword,
                   disabled_at AS DisabledAt,
                   created_at AS CreatedAt
            FROM control_plane.users
            WHERE lower(email) = @Email;
            """,
            new { Email = email },
            tx).ConfigureAwait(false);

        if (existingUser is null)
        {
            // New user without an initial password
            ValidatePasswordStrength(command.InitialPassword);
            throw new InvalidOperationException("User creation failed unexpectedly.");
        }

        var userId = existingUser.UserId;
        displayName = string.IsNullOrWhiteSpace(existingUser.DisplayName) ? displayName : existingUser.DisplayName;
        var isPlatformAdmin = existingUser.IsPlatformAdmin || command.IsPlatformAdmin;
        var mustChangePassword = existingUser.MustChangePassword;
        var isUserDisabled = existingUser.DisabledAt is not null;
        var createdAt = existingUser.CreatedAt;

        if (command.IsPlatformAdmin && !existingUser.IsPlatformAdmin)
        {
            await conn.ExecuteAsync(
                "UPDATE control_plane.users SET is_platform_admin = TRUE WHERE user_id = @UserId;",
                new { UserId = userId },
                tx).ConfigureAwait(false);
        }

        await conn.ExecuteAsync(
            """
            INSERT INTO control_plane.tenant_memberships
                (tenant_id, user_id, role, extra_permissions, disabled_at, created_at)
            VALUES
                (@TenantId, @UserId, @Role, @ExtraPermissions, NULL, @Now)
            ON CONFLICT (tenant_id, user_id)
            DO UPDATE SET role = EXCLUDED.role,
                          extra_permissions = EXCLUDED.extra_permissions,
                          disabled_at = NULL;
            """,
            new
            {
                TenantId = command.TenantId.Value,
                UserId = userId,
                Role = normalizedRole,
                ExtraPermissions = extraPerms,
                Now = now,
            },
            tx).ConfigureAwait(false);

        await WriteAuditAsync(
            conn,
            command.TenantId.Value,
            command.ActorUserId,
            userId,
            "RBAC_MEMBER_PROVISIONED",
            $"role={normalizedRole};extra={string.Join(',', extraPerms)}",
            now,
            tx).ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);

        return new TenantMemberSummary(
            userId,
            email,
            displayName,
            normalizedRole,
            extraPerms,
            TenantPermissions.ExpandEffectivePermissions(normalizedRole, extraPerms),
            isPlatformAdmin,
            mustChangePassword,
            isUserDisabled,
            createdAt);
    }

    public async Task<TenantMemberSummary?> UpdateMemberAccessAsync(
        UpdateMemberAccessCommand command,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.TenantId.IsEmpty || command.TargetUserId == Guid.Empty)
        {
            throw new ArgumentException("TenantId and TargetUserId are required.", nameof(command));
        }

        var normalizedRole = TenantRoles.NormalizeOrThrow(command.Role);
        var extraPerms = NormalizeExtraPermissions(command.ExtraPermissions);
        var now = timeProvider.GetUtcNow();

        var effectiveActorId = operationContext.CaptureProvenance(explicitActorId: command.ActorUserId).ActorId;
        if (command.Disabled && effectiveActorId == command.TargetUserId)
        {
            throw new ArgumentException("You cannot disable your own workspace membership.", nameof(command));
        }

        await using var conn = await dbRouter.OpenControlPlaneConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        // DDIA Ch. 7 (Write-Skew Prevention): lock active Admin membership + user rows for this tenant
        // so two concurrent Admins cannot simultaneously remove the last active workspace administrator,
        // and globally disabled users never count as active admins.
        if (command.Disabled || !string.Equals(normalizedRole, TenantRoles.Admin, StringComparison.Ordinal))
        {
            var activeAdminIds = (await conn.QueryAsync<Guid>(
                """
                SELECT m.user_id
                FROM control_plane.tenant_memberships m
                JOIN control_plane.users u ON u.user_id = m.user_id
                WHERE m.tenant_id = @TenantId
                  AND m.role = 'Admin'
                  AND m.disabled_at IS NULL
                  AND u.disabled_at IS NULL
                ORDER BY m.user_id ASC
                FOR UPDATE OF m, u;
                """,
                new { TenantId = command.TenantId.Value },
                tx).ConfigureAwait(false)).ToArray();

            if (activeAdminIds.Length == 1 && activeAdminIds[0] == command.TargetUserId)
            {
                throw new InvalidOperationException("Cannot disable or demote the last active workspace administrator.");
            }
        }

        var updated = await conn.ExecuteAsync(
            """
            UPDATE control_plane.tenant_memberships
            SET role = @Role,
                extra_permissions = @ExtraPermissions,
                disabled_at = @DisabledAt
            WHERE tenant_id = @TenantId AND user_id = @UserId;
            """,
            new
            {
                Role = normalizedRole,
                ExtraPermissions = extraPerms,
                DisabledAt = command.Disabled ? now : (DateTimeOffset?)null,
                TenantId = command.TenantId.Value,
                UserId = command.TargetUserId,
            },
            tx).ConfigureAwait(false);

        if (updated == 0)
        {
            return null;
        }

        // If disabled, immediately revoke all active sessions for this user in this tenant.
        if (command.Disabled)
        {
            await conn.ExecuteAsync(
                """
                UPDATE control_plane.sessions
                SET revoked_at = @Now
                WHERE tenant_id = @TenantId AND user_id = @UserId AND revoked_at IS NULL;
                """,
                new { Now = now, TenantId = command.TenantId.Value, UserId = command.TargetUserId },
                tx).ConfigureAwait(false);
        }

        await WriteAuditAsync(
            conn,
            command.TenantId.Value,
            command.ActorUserId,
            command.TargetUserId,
            command.Disabled ? "RBAC_MEMBER_DISABLED" : "RBAC_MEMBER_UPDATED",
            $"role={normalizedRole};extra={string.Join(',', extraPerms)}",
            now,
            tx).ConfigureAwait(false);

        var row = await conn.QuerySingleAsync<MemberRow>(
            """
            SELECT u.user_id AS UserId,
                   u.email AS Email,
                   u.display_name AS DisplayName,
                   m.role AS Role,
                   m.extra_permissions AS ExtraPermissions,
                   u.is_platform_admin AS IsPlatformAdmin,
                   u.must_change_password AS MustChangePassword,
                   (u.disabled_at IS NOT NULL OR m.disabled_at IS NOT NULL) AS IsDisabled,
                   m.created_at AS CreatedAt
            FROM control_plane.tenant_memberships m
            JOIN control_plane.users u ON u.user_id = m.user_id
            WHERE m.tenant_id = @TenantId AND m.user_id = @UserId;
            """,
            new { TenantId = command.TenantId.Value, UserId = command.TargetUserId },
            tx).ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return ToSummary(row);
    }

    public async Task<bool> ResetMemberPasswordAsync(ResetMemberPasswordCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ValidatePasswordStrength(command.TemporaryPassword);

        if (command.TenantId.IsEmpty || command.TargetUserId == Guid.Empty)
        {
            return false;
        }

        // DDIA Ch. 7: Hash password BEFORE opening DB transaction to keep lock holds < 5 ms.
        var newHash = HashPassword(command.TemporaryPassword);
        var now = timeProvider.GetUtcNow();
        await using var conn = await dbRouter.OpenControlPlaneConnectionAsync(ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        // Secure by Design (STRIDE: EoP / Cross-Tenant Account Takeover):
        // A Tenant Admin may NEVER overwrite the global password of a Platform Admin or a user
        // belonging to more than one tenant workspace.
        var targetState = await conn.QuerySingleOrDefaultAsync<ResetTargetRow>(
            """
            SELECT u.is_platform_admin AS IsPlatformAdmin,
                   (SELECT COUNT(*) FROM control_plane.tenant_memberships all_m WHERE all_m.user_id = u.user_id) AS MembershipCount
            FROM control_plane.tenant_memberships m
            JOIN control_plane.users u ON u.user_id = m.user_id
            WHERE m.tenant_id = @TenantId AND m.user_id = @UserId;
            """,
            new { TenantId = command.TenantId.Value, UserId = command.TargetUserId },
            tx).ConfigureAwait(false);

        if (targetState is null)
        {
            return false;
        }

        if (targetState.IsPlatformAdmin || targetState.MembershipCount > 1)
        {
            await WriteAuditAsync(
                conn,
                command.TenantId.Value,
                command.ActorUserId,
                command.TargetUserId,
                "AUTH_PASSWORD_RESET_BLOCKED",
                $"is_platform_admin={targetState.IsPlatformAdmin};memberships={targetState.MembershipCount}",
                now,
                tx).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            throw new UnauthorizedAccessException("Cannot directly reset password for a platform administrator or multi-tenant user.");
        }

        await conn.ExecuteAsync(
            """
            UPDATE control_plane.users
            SET password_hash = @PasswordHash,
                must_change_password = TRUE,
                failed_login_attempts = 0,
                locked_until = NULL
            WHERE user_id = @UserId;
            """,
            new { PasswordHash = newHash, UserId = command.TargetUserId },
            tx).ConfigureAwait(false);

        // Revoke all existing sessions so stolen/old sessions cannot bypass the forced password change.
        await conn.ExecuteAsync(
            """
            UPDATE control_plane.sessions
            SET revoked_at = @Now
            WHERE user_id = @UserId AND revoked_at IS NULL;
            """,
            new { Now = now, UserId = command.TargetUserId },
            tx).ConfigureAwait(false);

        await WriteAuditAsync(
            conn,
            command.TenantId.Value,
            command.ActorUserId,
            command.TargetUserId,
            "AUTH_PASSWORD_RESET_BY_ADMIN",
            "must_change_password=true;sessions_revoked=all",
            now,
            tx).ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    public async Task<IReadOnlyList<TenantMemberSummary>> ListMembersAsync(TenantId tenantId, CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            return [];
        }

        await using var conn = await dbRouter.OpenControlPlaneConnectionAsync(ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<MemberRow>(
            """
            SELECT u.user_id AS UserId,
                   u.email AS Email,
                   u.display_name AS DisplayName,
                   m.role AS Role,
                   m.extra_permissions AS ExtraPermissions,
                   u.is_platform_admin AS IsPlatformAdmin,
                   u.must_change_password AS MustChangePassword,
                   (u.disabled_at IS NOT NULL OR m.disabled_at IS NOT NULL) AS IsDisabled,
                   m.created_at AS CreatedAt
            FROM control_plane.tenant_memberships m
            JOIN control_plane.users u ON u.user_id = m.user_id
            WHERE m.tenant_id = @TenantId
            ORDER BY m.created_at ASC;
            """,
            new { TenantId = tenantId.Value }).ConfigureAwait(false);

        return rows.Select(ToSummary).ToArray();
    }

    private static string NormalizeEmail(string? email) =>
        email?.Trim().ToLowerInvariant() ?? string.Empty;

    private static string[] NormalizeExtraPermissions(IReadOnlyList<string>? extraPermissions)
    {
        if (extraPermissions is null || extraPermissions.Count == 0)
        {
            return [];
        }

        return extraPermissions
            .Select(TenantPermissions.NormalizeOrThrow)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();
    }

    private static void ValidatePasswordStrength(string? password)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 10)
        {
            throw new ArgumentException("Password must be at least 10 characters long.", nameof(password));
        }

        if (password.Length > 256)
        {
            throw new ArgumentException("Password must not exceed 256 characters.", nameof(password));
        }
    }

    private static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA512,
            HashBytes);

        return $"pbkdf2-sha512${Pbkdf2Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    private static bool VerifyPassword(string password, string encodedHash)
    {
        if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(encodedHash))
        {
            return false;
        }

        var parts = encodedHash.Split('$');
        if (parts.Length != 4 ||
            !string.Equals(parts[0], "pbkdf2-sha512", StringComparison.Ordinal) ||
            !int.TryParse(parts[1], out var iterations) ||
            iterations < 100_000)
        {
            return false;
        }

        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(password),
                salt,
                iterations,
                HashAlgorithmName.SHA512,
                expected.Length);

            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static string GenerateOpaqueToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    private static string HashSessionToken(string rawToken) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));

    private Task<int> WriteAuditAsync(
        System.Data.Common.DbConnection conn,
        Guid? tenantId,
        Guid? actorUserId,
        Guid? targetUserId,
        string eventType,
        string details,
        DateTimeOffset now,
        System.Data.Common.DbTransaction? tx = null)
    {
        var provenance = operationContext.CaptureProvenance(
            fallbackWhenSystem: ActorType.System,
            explicitActorId: actorUserId);

        return conn.ExecuteAsync(
            """
            INSERT INTO control_plane.security_audit_log
                (audit_id, tenant_id, actor_user_id, target_user_id, event_type, details, created_at,
                 actor_type, on_behalf_of_user_id, correlation_id)
            VALUES
                (@AuditId, @TenantId, @ActorUserId, @TargetUserId, @EventType, @Details, @CreatedAt,
                 @ActorType, @OnBehalfOfUserId, @CorrelationId);
            """,
            new
            {
                AuditId = Guid.CreateVersion7(),
                TenantId = tenantId,
                ActorUserId = provenance.ActorId,
                TargetUserId = targetUserId,
                EventType = eventType,
                Details = DiagnosticSanitizer.SanitizeDiagnosticText(details, maxLength: 500),
                CreatedAt = now,
                ActorType = provenance.ActorType,
                OnBehalfOfUserId = provenance.OnBehalfOfUserId,
                CorrelationId = provenance.CorrelationId,
            },
            tx);
    }

    private static TenantMemberSummary ToSummary(MemberRow row)
    {
        var extra = row.ExtraPermissions ?? [];
        return new TenantMemberSummary(
            row.UserId,
            row.Email,
            row.DisplayName,
            row.Role,
            extra,
            TenantPermissions.ExpandEffectivePermissions(row.Role, extra),
            row.IsPlatformAdmin,
            row.MustChangePassword,
            row.IsDisabled,
            row.CreatedAt);
    }

    private sealed class AuthCandidateRow
    {
        public Guid UserId { get; init; }
        public string Email { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string PasswordHash { get; init; } = string.Empty;
        public bool IsPlatformAdmin { get; init; }
        public bool MustChangePassword { get; init; }
        public int FailedLoginAttempts { get; init; }
        public DateTimeOffset? LockedUntil { get; init; }
        public DateTimeOffset? UserDisabledAt { get; init; }
        public Guid TenantId { get; init; }
        public string TenantSlug { get; init; } = string.Empty;
        public string? Role { get; init; }
        public string[]? ExtraPermissions { get; init; }
        public DateTimeOffset? MembershipDisabledAt { get; init; }
    }

    private sealed class SessionLookupRow
    {
        public Guid SessionId { get; init; }
        public Guid UserId { get; init; }
        public Guid TenantId { get; init; }
        public string TenantSlug { get; init; } = string.Empty;
        public DateTimeOffset ExpiresAt { get; init; }
        public DateTimeOffset LastSeenAt { get; init; }
        public string Email { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public bool IsPlatformAdmin { get; init; }
        public bool MustChangePassword { get; init; }
        public DateTimeOffset? UserDisabledAt { get; init; }
        public string? Role { get; init; }
        public string[]? ExtraPermissions { get; init; }
        public DateTimeOffset? MembershipDisabledAt { get; init; }
    }

    private sealed class ExistingUserRow
    {
        public Guid UserId { get; init; }
        public string DisplayName { get; init; } = string.Empty;
        public bool IsPlatformAdmin { get; init; }
        public bool MustChangePassword { get; init; }
        public DateTimeOffset? DisabledAt { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
    }

    private sealed class MemberRow
    {
        public Guid UserId { get; init; }
        public string Email { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string Role { get; init; } = string.Empty;
        public string[]? ExtraPermissions { get; init; }
        public bool IsPlatformAdmin { get; init; }
        public bool MustChangePassword { get; init; }
        public bool IsDisabled { get; init; }
        public DateTimeOffset CreatedAt { get; init; }
    }

    private sealed class LockoutUpdateRow
    {
        public int FailedLoginAttempts { get; init; }
        public DateTimeOffset? LockedUntil { get; init; }
    }

    private sealed class ResetTargetRow
    {
        public bool IsPlatformAdmin { get; init; }
        public int MembershipCount { get; init; }
    }
}
