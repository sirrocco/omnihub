using Microsoft.Extensions.DependencyInjection;
using OmniHub.ControlPlane.Contracts;
using OmniHub.Platform.Abstractions;
using Xunit;

namespace OmniHub.Inventory.IntegrationTests;

[Collection(InventoryPostgresSuite.Name)]
public sealed class IdentityAndRbacIntegrationTests(InventoryPostgresFixture fixture)
{
    [Fact]
    public async Task GlobalUser_Supports_MultiTenant_Memberships_RolePresets_And_ExtraPermissions()
    {
        var (provider, _, _, _) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var directory = provider.GetRequiredService<ITenantDirectory>();
        var identity = provider.GetRequiredService<IIdentityService>();

        var slugA = $"id-a-{Guid.NewGuid():N}"[..14];
        var slugB = $"id-b-{Guid.NewGuid():N}"[..14];
        var tenantA = await directory.CreateTenantAsync(new CreateTenantCommand(slugA, "Workspace Alpha"));
        var tenantB = await directory.CreateTenantAsync(new CreateTenantCommand(slugB, "Workspace Beta"));

        var email = $"multi-{Guid.NewGuid():N}@example.ro";
        const string password = "StrongPassword!2026";

        // Provision same global email as Admin in Alpha and Operator + integrations:manage in Beta
        var memberA = await identity.ProvisionMemberAsync(new ProvisionMemberCommand(
            tenantA.TenantId, email, "Ion Agency", password, TenantRoles.Admin, MustChangePassword: false));

        var memberB = await identity.ProvisionMemberAsync(new ProvisionMemberCommand(
            tenantB.TenantId,
            email,
            "Ion Agency",
            InitialPassword: null, // Reuses existing global user password
            TenantRoles.Operator,
            ExtraPermissions: [TenantPermissions.IntegrationsManage]));

        Assert.Equal(memberA.UserId, memberB.UserId);
        Assert.Contains(TenantPermissions.UsersManage, memberA.EffectivePermissions);
        Assert.DoesNotContain(TenantPermissions.UsersManage, memberB.EffectivePermissions);
        Assert.Contains(TenantPermissions.IntegrationsManage, memberB.EffectivePermissions);

        var authB = await identity.AuthenticateAsync(new AuthenticateCommand(slugB, email, password));
        var okB = Assert.IsType<AuthenticationOutcome.Succeeded>(authB);
        Assert.Equal(tenantB.TenantId, okB.Session.TenantId);
        Assert.Contains(TenantPermissions.IntegrationsManage, okB.Session.Permissions);

        // Session for Beta must never validate against Alpha
        Assert.Null(await identity.ValidateSessionAsync(okB.Session.SessionToken, slugA));
        Assert.NotNull(await identity.ValidateSessionAsync(okB.Session.SessionToken, slugB));
    }

    [Fact]
    public async Task BruteForce_Lockout_And_Instant_Session_Revocation_Work_Deterministically()
    {
        var (provider, clock, _, _) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var directory = provider.GetRequiredService<ITenantDirectory>();
        var identity = provider.GetRequiredService<IIdentityService>();

        var slug = $"lock-{Guid.NewGuid():N}"[..14];
        var tenant = await directory.CreateTenantAsync(new CreateTenantCommand(slug, "Lockout Shop"));

        var email = $"packer-{Guid.NewGuid():N}@example.ro";
        const string password = "PackerPassword!2026";

        var member = await identity.ProvisionMemberAsync(new ProvisionMemberCommand(
            tenant.TenantId, email, "Warehouse Packer", password, TenantRoles.Packer, MustChangePassword: false));

        // 4 wrong attempts -> InvalidCredentials; 5th -> LockedOut
        for (var i = 0; i < 4; i++)
        {
            Assert.IsType<AuthenticationOutcome.InvalidCredentials>(
                await identity.AuthenticateAsync(new AuthenticateCommand(slug, email, "WrongPass123!")));
        }

        Assert.IsType<AuthenticationOutcome.LockedOut>(
            await identity.AuthenticateAsync(new AuthenticateCommand(slug, email, "WrongPass123!")));

        // Even correct password is rejected while locked
        Assert.IsType<AuthenticationOutcome.LockedOut>(
            await identity.AuthenticateAsync(new AuthenticateCommand(slug, email, password)));

        // Advance FakeTimeProvider past 15-minute lockout -> login succeeds
        clock.Advance(TimeSpan.FromMinutes(16));
        var ok = Assert.IsType<AuthenticationOutcome.Succeeded>(
            await identity.AuthenticateAsync(new AuthenticateCommand(slug, email, password)));

        Assert.NotNull(await identity.ValidateSessionAsync(ok.Session.SessionToken, slug));

        // Disabling member immediately revokes active sessions
        await identity.UpdateMemberAccessAsync(new UpdateMemberAccessCommand(
            tenant.TenantId, member.UserId, TenantRoles.Packer, Disabled: true));

        Assert.Null(await identity.ValidateSessionAsync(ok.Session.SessionToken, slug));
    }

    [Fact]
    public async Task TenantAdmin_Cannot_Reset_Password_Of_PlatformAdmin_Or_MultiTenant_User()
    {
        var (provider, _, _, _) = fixture.CreateScopeWithFakeClock();
        await using var _ = provider;

        var directory = provider.GetRequiredService<ITenantDirectory>();
        var identity = provider.GetRequiredService<IIdentityService>();

        var slugA = $"atk-a-{Guid.NewGuid():N}"[..14];
        var slugB = $"atk-b-{Guid.NewGuid():N}"[..14];
        var tenantA = await directory.CreateTenantAsync(new CreateTenantCommand(slugA, "Victim Tenant"));
        var tenantB = await directory.CreateTenantAsync(new CreateTenantCommand(slugB, "Attacker Tenant"));

        var victimEmail = $"victim-{Guid.NewGuid():N}@example.ro";
        var platformEmail = $"super-{Guid.NewGuid():N}@example.ro";

        var victim = await identity.ProvisionMemberAsync(new ProvisionMemberCommand(
            tenantA.TenantId, victimEmail, "Victim User", "VictimPass!2026", TenantRoles.Admin, MustChangePassword: false));

        var superAdmin = await identity.ProvisionMemberAsync(new ProvisionMemberCommand(
            tenantA.TenantId, platformEmail, "Platform Admin", "SuperPass!2026", TenantRoles.Admin, IsPlatformAdmin: true, MustChangePassword: false));

        // Attacker attaches both users to Tenant B and tries to overwrite their global passwords
        await identity.ProvisionMemberAsync(new ProvisionMemberCommand(
            tenantB.TenantId, victimEmail, "Victim", null, TenantRoles.Packer));
        await identity.ProvisionMemberAsync(new ProvisionMemberCommand(
            tenantB.TenantId, platformEmail, "Super", null, TenantRoles.Packer));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            identity.ResetMemberPasswordAsync(new ResetMemberPasswordCommand(tenantB.TenantId, victim.UserId, "AttackerPass!999")));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            identity.ResetMemberPasswordAsync(new ResetMemberPasswordCommand(tenantB.TenantId, superAdmin.UserId, "AttackerPass!999")));
    }
}
