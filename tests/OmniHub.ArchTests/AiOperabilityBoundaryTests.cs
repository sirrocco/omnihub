using System.Diagnostics;
using System.Reflection;
using OmniHub.Connectors.Sdk;
using OmniHub.Orders.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Shipping.Contracts;
using Xunit;

namespace OmniHub.ArchTests;

public sealed class AiOperabilityBoundaryTests
{
    [Fact]
    public void Canonical_Untrusted_Buyer_And_Vendor_Text_Fields_Must_Carry_UntrustedExternalText_Attribute()
    {
        (Type Type, string[] PropertyNames)[] requiredTaintedFields =
        [
            (typeof(CanonicalOrderEvent), ["RawDiagnosticPayload", "CustomerName", "CustomerEmail", "CustomerPhone", "CustomerNote", "CancelReason"]),
            (typeof(CanonicalShippingAddress), ["RecipientName", "Company", "Address1", "Address2", "City", "Province", "PostalCode", "Phone"]),
            (typeof(CanonicalChannelListing), ["Title"]),
            (typeof(CanonicalShipmentRequest), ["RecipientName", "Street", "City", "County", "RecipientPhone", "RecipientEmail", "Contents", "Notes"]),
            (typeof(OrderShippingAddressDto), ["RecipientName", "Company", "Address1", "Address2", "City", "Province", "PostalCode", "Phone"]),
            (typeof(IngestOrderCommand), ["CustomerName", "CustomerEmail", "CustomerPhone", "CustomerNote", "CancelReason"]),
            (typeof(SyncExternalOrderLifecycleCommand), ["CustomerName", "CustomerEmail", "CustomerPhone", "CustomerNote", "CancelReason"]),
            (typeof(OrderDetailDto), ["StatusReason", "CustomerName", "CustomerEmail", "CustomerPhone", "CustomerNote"]),
            (typeof(OrderSummaryDto), ["StatusReason", "CustomerName"]),
            (typeof(ShipmentParcelInput), ["Contents"]),
            (typeof(ShipmentParcelDto), ["Contents"]),
            (typeof(CreateShipmentCommand), ["Notes"]),
            (typeof(ClaimedShipmentDto), ["Contents", "RecipientName", "RecipientStreet", "RecipientCity", "RecipientCounty", "RecipientPhone", "RecipientEmail", "Notes"]),
        ];

        var missing = new List<string>();
        foreach (var (type, propNames) in requiredTaintedFields)
        {
            foreach (var propName in propNames)
            {
                var prop = type.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
                Assert.NotNull(prop);

                if (prop.GetCustomAttribute<UntrustedExternalTextAttribute>() is null)
                {
                    missing.Add($"{type.Name}.{propName}");
                }
            }
        }

        Assert.True(
            missing.Count == 0,
            "ADR-007 taint classification missing [UntrustedExternalText] on:\n" + string.Join('\n', missing));
    }

    [Fact]
    public void EdgeIdentitySigner_Strips_Internal_Provenance_Headers_And_Cryptographically_Binds_Actor_Claims()
    {
        Assert.Contains(EdgeIdentitySigner.ActorTypeHeader, EdgeIdentitySigner.AllInternalHeaders);
        Assert.Contains(EdgeIdentitySigner.OnBehalfOfUserIdHeader, EdgeIdentitySigner.AllInternalHeaders);
        Assert.Contains(EdgeIdentitySigner.CausationIdHeader, EdgeIdentitySigner.AllInternalHeaders);

        const string signingKey = "test-signing-key-for-adr-007-hmac-verification";
        var tenantId = Guid.CreateVersion7();
        var userId = Guid.CreateVersion7();
        var delegatingUserId = Guid.CreateVersion7();
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var ts = now.ToUnixTimeSeconds();
        var perms = EdgeIdentitySigner.BuildCanonicalPermissions([TenantPermissions.OrdersRead, TenantPermissions.OrdersPack]);

        var sig = EdgeIdentitySigner.ComputeSignature(
            signingKey, tenantId, "acme", userId, false, false, perms, ts, ActorTypes.Human, null);
        Assert.StartsWith("v2:", sig, StringComparison.Ordinal);

        Assert.True(EdgeIdentitySigner.VerifySignature(
            signingKey, tenantId, "acme", userId, false, false, perms, ts, sig, now, TimeSpan.FromMinutes(5), ActorTypes.Human, null));

        // Tampering with actorType (HUMAN -> AGENT) must fail verification.
        Assert.False(EdgeIdentitySigner.VerifySignature(
            signingKey, tenantId, "acme", userId, false, false, perms, ts, sig, now, TimeSpan.FromMinutes(5), ActorTypes.Agent, null));

        // Tampering with onBehalfOfUserId must fail verification.
        Assert.False(EdgeIdentitySigner.VerifySignature(
            signingKey, tenantId, "acme", userId, false, false, perms, ts, sig, now, TimeSpan.FromMinutes(5), ActorTypes.Human, delegatingUserId));

        // Out-of-range Unix timestamp must fail closed (return false) rather than throw ArgumentOutOfRangeException.
        Assert.False(EdgeIdentitySigner.VerifySignature(
            signingKey, tenantId, "acme", userId, false, false, perms, long.MaxValue, sig, now, TimeSpan.FromMinutes(5), ActorTypes.Human, null));
        Assert.False(EdgeIdentitySigner.VerifySignature(
            signingKey, tenantId, "acme", userId, false, false, perms, long.MinValue, sig, now, TimeSpan.FromMinutes(5), ActorTypes.Human, null));

        // Unrecognized actorType fails fast on ComputeSignature and fails closed on VerifySignature.
        Assert.Throws<ArgumentException>(() => EdgeIdentitySigner.ComputeSignature(
            signingKey, tenantId, "acme", userId, false, false, perms, ts, "INVALID_ACTOR", null));
        Assert.False(EdgeIdentitySigner.VerifySignature(
            signingKey, tenantId, "acme", userId, false, false, perms, ts, sig, now, TimeSpan.FromMinutes(5), "INVALID_ACTOR", null));

        // Valid delegated Agent signature verifies only for exact matching claims.
        var agentSig = EdgeIdentitySigner.ComputeSignature(
            signingKey, tenantId, "acme", userId, false, false, perms, ts, ActorTypes.Agent, delegatingUserId);

        Assert.True(EdgeIdentitySigner.VerifySignature(
            signingKey, tenantId, "acme", userId, false, false, perms, ts, agentSig, now, TimeSpan.FromMinutes(5), ActorTypes.Agent, delegatingUserId));
        Assert.False(EdgeIdentitySigner.VerifySignature(
            signingKey, tenantId, "acme", userId, false, false, perms, ts, agentSig, now, TimeSpan.FromMinutes(5), ActorTypes.Agent, Guid.CreateVersion7()));
    }

    [Fact]
    public void DiagnosticSanitizer_Redacts_Json_Quoted_Cookie_Token_Secrets_Preserves_Dates_And_Resists_ReDoS()
    {
        const string dirty =
            """{"access_token": "real_json_secret_999", "api_key":"json_key_888", "password": "my spaced pass"} """ +
            "Authorization: Token opaque_auth_token_777 Cookie: omnihub_session=myshop.opaque_cookie_666 " +
            "api_key=\"unterminated_secret_555 token=generic_opaque_444 " +
            "Authorization: Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.signature123456 " +
            "shpat_live_1234567890abcdef contact buyer@example.ro or +40 722 123 456 or 0722123456 " +
            "placed=2026-12-30 awb=2150987654321";

        var scrubbed = DiagnosticSanitizer.SanitizeDiagnosticText(dirty, maxLength: 1000, redactPii: true);
        Assert.DoesNotContain("real_json_secret_999", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("json_key_888", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("my spaced pass", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("opaque_auth_token_777", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("opaque_cookie_666", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("unterminated_secret_555", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("generic_opaque_444", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("eyJhbGciOi", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("shpat_live_", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("buyer@example.ro", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("722 123 456", scrubbed, StringComparison.Ordinal);
        Assert.DoesNotContain("0722123456", scrubbed, StringComparison.Ordinal);
        Assert.Contains("[REDACTED_EMAIL]", scrubbed, StringComparison.Ordinal);
        Assert.Contains("[REDACTED_PHONE]", scrubbed, StringComparison.Ordinal);

        // ISO dates and courier AWB numbers must NOT be falsely redacted as phone numbers.
        Assert.Contains("2026-12-30", scrubbed, StringComparison.Ordinal);
        Assert.Contains("2150987654321", scrubbed, StringComparison.Ordinal);

        // ReDoS regression: 100 KB of alternating "a." without '@' must execute in linear time (< 500 ms).
        var hostile = string.Concat(Enumerable.Repeat("a.", 50_000));
        var sw = Stopwatch.StartNew();
        var result = DiagnosticSanitizer.SanitizeDiagnosticText(hostile, maxLength: 300, redactPii: true);
        sw.Stop();
        Assert.Equal(300, result.Length);
        Assert.True(sw.ElapsedMilliseconds < 500, $"DiagnosticSanitizer took {sw.ElapsedMilliseconds}ms on adversarial input.");

        Assert.Equal("corr-2026_ab:1", DiagnosticSanitizer.SanitizeCorrelationId("  corr-2026_ab:1  "));
        Assert.Null(DiagnosticSanitizer.SanitizeCorrelationId("bad\r\nX-Injected: 1"));
        Assert.Null(DiagnosticSanitizer.SanitizeCorrelationId("spaces not allowed"));
        Assert.Null(DiagnosticSanitizer.SanitizeCorrelationId(new string('a', 129)));
    }
}
