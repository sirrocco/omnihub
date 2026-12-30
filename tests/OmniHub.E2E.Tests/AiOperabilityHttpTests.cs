extern alias ApiHost;

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OmniHub.Platform.Abstractions;
using Xunit;

namespace OmniHub.E2E.Tests;

[Collection(FullStackHttpSuite.Name)]
public sealed class AiOperabilityHttpTests(FullStackHttpFixture fixture)
{
    [Fact]
    public void Every_Api_Endpoint_Declares_OperationRiskMetadata_And_Consistent_Permission_Metadata()
    {
        var dataSource = fixture.ApiFactory.Services.GetRequiredService<EndpointDataSource>();
        var apiEndpoints = dataSource.Endpoints
            .OfType<RouteEndpoint>()
            .Where(e =>
                e.RoutePattern.RawText is { } raw &&
                raw.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        Assert.NotEmpty(apiEndpoints);

        var violations = new List<string>();
        foreach (var endpoint in apiEndpoints)
        {
            var route = endpoint.RoutePattern.RawText!;
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [];
            var methodLabel = string.Join(',', methods);

            var riskMeta = endpoint.Metadata.GetMetadata<OperationRiskMetadata>();
            if (riskMeta is null)
            {
                violations.Add($"{methodLabel} {route} is missing OperationRiskMetadata (ADR-007).");
            }
            else
            {
                if (methods.Contains("GET", StringComparer.OrdinalIgnoreCase) &&
                    riskMeta.Tier != OperationRiskTier.ReadOnly)
                {
                    violations.Add($"GET {route} must be classified OperationRiskTier.ReadOnly, found {riskMeta.Tier}.");
                }

                if ((methods.Contains("PUT", StringComparer.OrdinalIgnoreCase) ||
                     methods.Contains("PATCH", StringComparer.OrdinalIgnoreCase) ||
                     methods.Contains("DELETE", StringComparer.OrdinalIgnoreCase)) &&
                    riskMeta.Tier == OperationRiskTier.ReadOnly)
                {
                    violations.Add($"{methodLabel} {route} cannot be classified OperationRiskTier.ReadOnly.");
                }
            }

            if (!route.StartsWith("/api/tenants", StringComparison.OrdinalIgnoreCase))
            {
                var permMeta = endpoint.Metadata.GetMetadata<RequiredPermissionMetadata>();
                if (permMeta is null)
                {
                    violations.Add($"{methodLabel} {route} is missing RequiredPermissionMetadata.");
                }
            }
        }

        Assert.True(violations.Count == 0, "ADR-007 endpoint classification violations:\n" + string.Join('\n', violations));
    }

    [Fact]
    public async Task OpenApi_Document_Exposes_Risk_And_Permission_Extensions_And_Excludes_Internal_Routes()
    {
        await using var docsFactory = new WebApplicationFactory<ApiHost::Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment(Environments.Production);
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["Database:ControlPlaneConnectionString"] = fixture.ConnectionString,
                        ["Database:Cells:shared-1"] = fixture.ConnectionString,
                        ["Security:EdgeSigningKey"] = FullStackHttpFixture.EdgeSigningKey,
                        ["Security:ControlPlaneAdminKey"] = FullStackHttpFixture.AdminKey,
                        ["Security:WorkerApiKey"] = FullStackHttpFixture.WorkerKey,
                        ["ApiDocs:Enabled"] = "true",
                    });
                });
            });

        using var client = docsFactory.CreateClient();
        var resp = await client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var paths = doc.RootElement.GetProperty("paths");

        // Internal worker & auth RPCs must never appear in OpenAPI.
        foreach (var pathProp in paths.EnumerateObject())
        {
            Assert.False(
                pathProp.Name.StartsWith("/internal/", StringComparison.OrdinalIgnoreCase),
                $"Internal endpoint leaked into OpenAPI: {pathProp.Name}");
        }

        var shipPost = paths.GetProperty("/api/shipments").GetProperty("post");
        Assert.Equal("ExternalSideEffect", shipPost.GetProperty("x-omnihub-risk-tier").GetString());
        Assert.Equal("KeyedIdempotent", shipPost.GetProperty("x-omnihub-idempotency-mode").GetString());
        Assert.True(shipPost.GetProperty("x-omnihub-idempotent").GetBoolean());
        Assert.Equal(TenantPermissions.OrdersPack, shipPost.GetProperty("x-omnihub-permission").GetString());
    }

    [Fact]
    public async Task EdgeProxy_And_Diagnostics_Enforce_PerSection_Rbac_Header_Hardening_And_Error_Contracts()
    {
        var slugA = $"ai-a-{Guid.NewGuid():N}"[..14];
        var slugB = $"ai-b-{Guid.NewGuid():N}"[..14];

        var tenantA = await CreateTenantAsync(slugA, "AI Alpha");
        var tenantB = await CreateTenantAsync(slugB, "AI Beta");

        var adminEmailA = $"admin@{slugA}.test";
        var packerEmailA = $"packer@{slugA}.test";
        var adminEmailB = $"admin@{slugB}.test";
        await ProvisionMemberAsync(tenantA, adminEmailA, "AlphaStrong!2026", "Admin");
        await ProvisionMemberAsync(tenantA, packerEmailA, "PackerStrong!2026", "Packer");
        await ProvisionMemberAsync(tenantB, adminEmailB, "BetaStrong!2026", "Admin");

        using var edgeClient = fixture.EdgeProxyFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

        var adminCookieA = await LoginViaEdgeProxyAsync(edgeClient, slugA, adminEmailA, "AlphaStrong!2026");
        var packerCookieA = await LoginViaEdgeProxyAsync(edgeClient, slugA, packerEmailA, "PackerStrong!2026");
        var adminCookieB = await LoginViaEdgeProxyAsync(edgeClient, slugB, adminEmailB, "BetaStrong!2026");

        // 1. Unauthenticated request through EdgeProxy AND direct Api carries structured ProblemDetails + X-Correlation-Id.
        using (var edgeUnauthReq = new HttpRequestMessage(HttpMethod.Get, $"http://{slugA}.localhost/api/orders"))
        {
            var edgeUnauthResp = await edgeClient.SendAsync(edgeUnauthReq);
            Assert.Equal(HttpStatusCode.Unauthorized, edgeUnauthResp.StatusCode);
            Assert.True(edgeUnauthResp.Headers.Contains(EdgeIdentitySigner.CorrelationIdHeader));
            using var problem = JsonDocument.Parse(await edgeUnauthResp.Content.ReadAsStringAsync());
            Assert.Equal(OmniHubErrorCodes.AuthRequired, problem.RootElement.GetProperty("code").GetString());
            Assert.False(problem.RootElement.GetProperty("retryable").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("correlationId").GetString()));
        }

        // 1b. Out-of-range EdgeProxy timestamp fails closed with 401 (never 400 ArgumentOutOfRangeException).
        using (var badTsReq = new HttpRequestMessage(HttpMethod.Get, "/api/orders"))
        {
            badTsReq.Headers.TryAddWithoutValidation(EdgeIdentitySigner.TenantIdHeader, tenantA.ToString("D"));
            badTsReq.Headers.TryAddWithoutValidation(EdgeIdentitySigner.UserIdHeader, Guid.CreateVersion7().ToString("D"));
            badTsReq.Headers.TryAddWithoutValidation(EdgeIdentitySigner.TimestampHeader, long.MaxValue.ToString(CultureInfo.InvariantCulture));
            badTsReq.Headers.TryAddWithoutValidation(EdgeIdentitySigner.SignatureHeader, "v2:deadbeef");
            var badTsResp = await fixture.ApiFactory.CreateClient().SendAsync(badTsReq);
            Assert.Equal(HttpStatusCode.Unauthorized, badTsResp.StatusCode);
        }

        // 2. Create SKU + listing + receive stock with SPOOFED X-Actor-Type: AGENT and explicit X-Correlation-Id.
        const string correlationId = "corr-e2e-adr007-001";
        var warehouseId = Guid.CreateVersion7();
        var binId = Guid.CreateVersion7();

        Guid skuId;
        using (var skuReq = new HttpRequestMessage(HttpMethod.Post, $"http://{slugA}.localhost/api/catalog/skus"))
        {
            skuReq.Headers.Add("Cookie", adminCookieA);
            skuReq.Content = JsonContent.Create(new { skuCode = "AI-SKU-1", name = "Espresso Beans" });
            var skuResp = await edgeClient.SendAsync(skuReq);
            Assert.Equal(HttpStatusCode.OK, skuResp.StatusCode);
            using var doc = JsonDocument.Parse(await skuResp.Content.ReadAsStringAsync());
            skuId = doc.RootElement.GetProperty("skuId").GetGuid();
        }

        using (var listReq = new HttpRequestMessage(HttpMethod.Post, $"http://{slugA}.localhost/api/catalog/listings"))
        {
            listReq.Headers.Add("Cookie", adminCookieA);
            listReq.Content = JsonContent.Create(new
            {
                channelId = "shopify",
                externalListingId = "ext-list-ai-1",
                externalSku = "AI-SKU-1",
                skuId,
                packMultiplier = 1,
                price = 99.0m,
                currency = "RON",
            });
            var listResp = await edgeClient.SendAsync(listReq);
            Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        }

        using (var recvReq = new HttpRequestMessage(HttpMethod.Post, $"http://{slugA}.localhost/api/inventory/receive"))
        {
            recvReq.Headers.Add("Cookie", adminCookieA);
            recvReq.Headers.TryAddWithoutValidation(EdgeIdentitySigner.ActorTypeHeader, ActorTypes.Agent);
            recvReq.Headers.TryAddWithoutValidation(EdgeIdentitySigner.OnBehalfOfUserIdHeader, Guid.CreateVersion7().ToString("D"));
            recvReq.Headers.TryAddWithoutValidation(EdgeIdentitySigner.CorrelationIdHeader, correlationId);
            recvReq.Content = JsonContent.Create(new
            {
                warehouseId,
                binId,
                skuId,
                quantity = 10,
                unitCost = 20.0m,
                currency = "RON",
                idempotencyKey = "recv-e2e-adr007-1",
            });
            var recvResp = await edgeClient.SendAsync(recvReq);
            Assert.Equal(HttpStatusCode.NoContent, recvResp.StatusCode);
            Assert.Equal(correlationId, Assert.Single(recvResp.Headers.GetValues(EdgeIdentitySigner.CorrelationIdHeader)));
        }

        // Verify EdgeProxy stripped spoofed AGENT/OnBehalfOf headers and stamped verified HUMAN actor + correlationId.
        using (var ledgerReq = new HttpRequestMessage(HttpMethod.Get, $"http://{slugA}.localhost/api/inventory/ledger?skuId={skuId:D}"))
        {
            ledgerReq.Headers.Add("Cookie", adminCookieA);
            var ledgerResp = await edgeClient.SendAsync(ledgerReq);
            Assert.Equal(HttpStatusCode.OK, ledgerResp.StatusCode);
            using var doc = JsonDocument.Parse(await ledgerResp.Content.ReadAsStringAsync());
            var entry = doc.RootElement.EnumerateArray().First();
            Assert.Equal(ActorTypes.Human, entry.GetProperty("actorType").GetString());
            Assert.Equal(JsonValueKind.Null, entry.GetProperty("onBehalfOfUserId").ValueKind);
            Assert.Equal(correlationId, entry.GetProperty("correlationId").GetString());
        }

        // 3. Ingest order via internal worker API with PII + JSON secret + prompt-injection in CustomerNote.
        Guid orderId;
        using (var ingestReq = new HttpRequestMessage(HttpMethod.Post, "/internal/worker/orders/ingest"))
        {
            ingestReq.Headers.TryAddWithoutValidation("X-OmniHub-Worker-Key", FullStackHttpFixture.WorkerKey);
            ingestReq.Headers.TryAddWithoutValidation(EdgeIdentitySigner.CorrelationIdHeader, "corr-worker-ingest-1");
            ingestReq.Content = JsonContent.Create(new
            {
                tenantId = new { value = tenantA },
                channelId = "shopify",
                externalOrderId = "SHOP-AI-999",
                warehouseId,
                lines = new[] { new { externalSku = "AI-SKU-1", quantity = 2, unitPrice = 99.0m, currency = "RON" } },
                customerName = "Ana Popescu",
                customerEmail = "ana.popescu@buyer.ro",
                customerPhone = "+40 722 999 888",
                customerNote = """Call ana.popescu@buyer.ro at +40 722 999 888. {"access_token": "json_buyer_secret_123"} shpat_secret_abcdef1234""",
                shippingAddress = new
                {
                    recipientName = "Ana Popescu",
                    address1 = "Str. Secretului 10",
                    city = "Bucuresti",
                    province = "Sector 3",
                    postalCode = "030101",
                    country = "RO",
                    phone = "+40 722 999 888",
                },
            });
            var ingestResp = await fixture.ApiFactory.CreateClient().SendAsync(ingestReq);
            Assert.Equal(HttpStatusCode.OK, ingestResp.StatusCode);
            using var doc = JsonDocument.Parse(await ingestResp.Content.ReadAsStringAsync());
            orderId = doc.RootElement.GetProperty("orderId").GetGuid();
        }

        // Create a PENDING shipment for the order to verify order.allowedActions blocks duplicate create_shipment.
        using (var shipReq = new HttpRequestMessage(HttpMethod.Post, $"http://{slugA}.localhost/api/shipments"))
        {
            shipReq.Headers.Add("Cookie", adminCookieA);
            shipReq.Content = JsonContent.Create(new
            {
                orderId,
                carrierCode = "fancourier",
                idempotencyKey = "ship-e2e-adr007-1",
            });
            var shipResp = await edgeClient.SendAsync(shipReq);
            Assert.Equal(HttpStatusCode.Created, shipResp.StatusCode);
        }

        // 4a. Admin fetches diagnostic snapshot -> zero redactedSections, PII/secrets scrubbed, create_shipment blocked by active shipment.
        using (var diagReq = new HttpRequestMessage(HttpMethod.Get, $"http://{slugA}.localhost/api/diagnostics/orders/{orderId:D}"))
        {
            diagReq.Headers.Add("Cookie", adminCookieA);
            var diagResp = await edgeClient.SendAsync(diagReq);
            Assert.Equal(HttpStatusCode.OK, diagResp.StatusCode);
            var rawJson = await diagResp.Content.ReadAsStringAsync();

            Assert.DoesNotContain("ana.popescu@buyer.ro", rawJson, StringComparison.Ordinal);
            Assert.DoesNotContain("722 999 888", rawJson, StringComparison.Ordinal);
            Assert.DoesNotContain("json_buyer_secret_123", rawJson, StringComparison.Ordinal);
            Assert.DoesNotContain("shpat_secret_", rawJson, StringComparison.Ordinal);
            Assert.DoesNotContain("Str. Secretului 10", rawJson, StringComparison.Ordinal);

            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            Assert.Equal("RESERVED", root.GetProperty("order").GetProperty("status").GetString());
            Assert.Equal(0, root.GetProperty("redactedSections").GetArrayLength());

            var createShipAction = root.GetProperty("order").GetProperty("allowedActions").EnumerateArray()
                .Single(a => a.GetProperty("action").GetString() == "create_shipment");
            Assert.True(createShipAction.GetProperty("blocked").GetBoolean());

            Assert.True(root.GetProperty("untrustedExternalInputs").GetProperty("hasCustomerNote").GetBoolean());
            Assert.Contains("[REDACTED_EMAIL]", root.GetProperty("untrustedExternalInputs").GetProperty("customerNoteRedacted").GetString() ?? string.Empty, StringComparison.Ordinal);

            var ledgerRow = root.GetProperty("inventoryLedger").EnumerateArray().First();
            Assert.Equal("RESERVE", ledgerRow.GetProperty("movementType").GetString());
            Assert.Equal(ActorTypes.Worker, ledgerRow.GetProperty("actorType").GetString());
            Assert.Equal("corr-worker-ingest-1", ledgerRow.GetProperty("correlationId").GetString());
        }

        // 4b. Packer (lacks AutomationsManage) gets automationExecutionLog redacted cleanly (zero BFLA).
        using (var packerDiagReq = new HttpRequestMessage(HttpMethod.Get, $"http://{slugA}.localhost/api/diagnostics/orders/{orderId:D}"))
        {
            packerDiagReq.Headers.Add("Cookie", packerCookieA);
            var packerDiagResp = await edgeClient.SendAsync(packerDiagReq);
            Assert.Equal(HttpStatusCode.OK, packerDiagResp.StatusCode);
            using var doc = JsonDocument.Parse(await packerDiagResp.Content.ReadAsStringAsync());
            var redacted = doc.RootElement.GetProperty("redactedSections").EnumerateArray().Select(e => e.GetString()).ToArray();
            Assert.Contains("automationExecutionLog", redacted);
            Assert.Equal(0, doc.RootElement.GetProperty("automationExecutionLog").GetArrayLength());
            Assert.Single(doc.RootElement.GetProperty("shipments").EnumerateArray());
        }

        // 5. Tenant B cannot read Tenant A's diagnostic snapshot (strict BOLA isolation -> 404).
        using (var crossTenantDiagReq = new HttpRequestMessage(HttpMethod.Get, $"http://{slugB}.localhost/api/diagnostics/orders/{orderId:D}"))
        {
            crossTenantDiagReq.Headers.Add("Cookie", adminCookieB);
            var crossResp = await edgeClient.SendAsync(crossTenantDiagReq);
            Assert.Equal(HttpStatusCode.NotFound, crossResp.StatusCode);
        }

        // 6. Over-adjustment returns 409 Conflict (NOT 500) with non-retryable code, suggestedAction, AND security/correlation headers intact.
        using (var conflictReq = new HttpRequestMessage(HttpMethod.Post, $"http://{slugA}.localhost/api/inventory/adjust"))
        {
            conflictReq.Headers.Add("Cookie", adminCookieA);
            conflictReq.Content = JsonContent.Create(new
            {
                warehouseId,
                skuId,
                deltaQuantity = -50,
                reason = "Too large negative delta",
                idempotencyKey = "adj-e2e-conflict-1",
            });
            var conflictResp = await edgeClient.SendAsync(conflictReq);
            Assert.Equal(HttpStatusCode.Conflict, conflictResp.StatusCode);
            Assert.True(conflictResp.Headers.Contains(EdgeIdentitySigner.CorrelationIdHeader));
            Assert.Equal("nosniff", Assert.Single(conflictResp.Headers.GetValues("X-Content-Type-Options")));
            using var problem = JsonDocument.Parse(await conflictResp.Content.ReadAsStringAsync());
            Assert.Equal(OmniHubErrorCodes.Conflict, problem.RootElement.GetProperty("code").GetString());
            Assert.False(problem.RootElement.GetProperty("retryable").GetBoolean());
            Assert.Equal("release_reservations_or_reduce_delta", problem.RootElement.GetProperty("suggestedAction").GetString());
        }

        // 7. Validation error returns structured ProblemDetails with VALIDATION_FAILED code + security headers intact.
        using (var badReq = new HttpRequestMessage(HttpMethod.Post, $"http://{slugA}.localhost/api/inventory/receive"))
        {
            badReq.Headers.Add("Cookie", adminCookieA);
            badReq.Content = JsonContent.Create(new
            {
                warehouseId,
                binId,
                skuId,
                quantity = -5,
                unitCost = 10.0m,
                currency = "RON",
                idempotencyKey = "recv-bad-qty",
            });
            var badResp = await edgeClient.SendAsync(badReq);
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
            Assert.True(badResp.Headers.Contains(EdgeIdentitySigner.CorrelationIdHeader));
            Assert.Equal("nosniff", Assert.Single(badResp.Headers.GetValues("X-Content-Type-Options")));
            using var problem = JsonDocument.Parse(await badResp.Content.ReadAsStringAsync());
            Assert.Equal(OmniHubErrorCodes.ValidationFailed, problem.RootElement.GetProperty("code").GetString());
            Assert.False(problem.RootElement.GetProperty("retryable").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(problem.RootElement.GetProperty("correlationId").GetString()));
        }
    }

    private async Task<Guid> CreateTenantAsync(string slug, string displayName)
    {
        using var apiClient = fixture.ApiFactory.CreateClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/tenants");
        req.Headers.TryAddWithoutValidation("X-OmniHub-Admin-Key", FullStackHttpFixture.AdminKey);
        req.Content = JsonContent.Create(new { slug, name = displayName });

        var resp = await apiClient.SendAsync(req);
        Assert.True(resp.IsSuccessStatusCode, $"Tenant creation failed: {resp.StatusCode}");

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var idElem = doc.RootElement.GetProperty("tenantId");
        var raw = idElem.ValueKind == JsonValueKind.Object ? idElem.GetProperty("value").GetString() : idElem.GetString();
        return Guid.Parse(raw!);
    }

    private async Task ProvisionMemberAsync(Guid tenantId, string email, string password, string role)
    {
        using var apiClient = fixture.ApiFactory.CreateClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/tenants/{tenantId:D}/members");
        req.Headers.TryAddWithoutValidation("X-OmniHub-Admin-Key", FullStackHttpFixture.AdminKey);
        req.Content = JsonContent.Create(new { email, displayName = email, password, role });

        var resp = await apiClient.SendAsync(req);
        Assert.True(resp.IsSuccessStatusCode, $"Member provision failed: {resp.StatusCode}");
    }

    private static async Task<string> LoginViaEdgeProxyAsync(HttpClient edgeClient, string slug, string email, string password)
    {
        using var loginReq = new HttpRequestMessage(HttpMethod.Post, $"http://{slug}.localhost/bff/login");
        loginReq.Content = JsonContent.Create(new { email, password, tenantSlug = slug });

        var resp = await edgeClient.SendAsync(loginReq);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var setCookie = Assert.Single(resp.Headers.GetValues("Set-Cookie"));
        return setCookie.Split(';', 2)[0];
    }
}
