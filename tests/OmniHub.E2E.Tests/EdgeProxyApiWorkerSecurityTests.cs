using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace OmniHub.E2E.Tests;

[Collection(FullStackHttpSuite.Name)]
public sealed class EdgeProxyApiWorkerSecurityTests(FullStackHttpFixture fixture)
{
    [Fact]
    public async Task Api_Rejects_Missing_Or_Forged_Tenant_Admin_And_Worker_Headers_FailClosed()
    {
        using var apiClient = fixture.ApiFactory.CreateClient();

        // 1. No tenant header -> 401
        var noTenant = await apiClient.GetAsync("/api/catalog/skus");
        Assert.Equal(HttpStatusCode.Unauthorized, noTenant.StatusCode);

        // 2. Unsigned X-Tenant-Id in Production -> 401 (zero spoofing)
        using var forgedReq = new HttpRequestMessage(HttpMethod.Get, "/api/catalog/skus");
        forgedReq.Headers.TryAddWithoutValidation("X-Tenant-Id", Guid.CreateVersion7().ToString("D"));
        forgedReq.Headers.TryAddWithoutValidation("X-Tenant-Slug", "spoofed");
        var forged = await apiClient.SendAsync(forgedReq);
        Assert.Equal(HttpStatusCode.Unauthorized, forged.StatusCode);

        // 3. ControlPlane admin route without/with wrong X-OmniHub-Admin-Key -> 401
        using var badAdminReq = new HttpRequestMessage(HttpMethod.Get, "/api/tenants/by-slug/acme");
        badAdminReq.Headers.TryAddWithoutValidation("X-OmniHub-Admin-Key", "wrong-key");
        var badAdmin = await apiClient.SendAsync(badAdminReq);
        Assert.Equal(HttpStatusCode.Unauthorized, badAdmin.StatusCode);

        // 4. Internal worker & auth routes without/with wrong keys -> 401
        using var badWorkerReq = new HttpRequestMessage(HttpMethod.Get, "/internal/worker/sync-jobs/pending");
        badWorkerReq.Headers.TryAddWithoutValidation("X-OmniHub-Worker-Key", "wrong-worker-key");
        var badWorker = await apiClient.SendAsync(badWorkerReq);
        Assert.Equal(HttpStatusCode.Unauthorized, badWorker.StatusCode);

        using var badInternalAuthReq = new HttpRequestMessage(HttpMethod.Post, "/internal/auth/authenticate");
        badInternalAuthReq.Headers.TryAddWithoutValidation("X-OmniHub-Admin-Key", "wrong-admin-key");
        badInternalAuthReq.Content = JsonContent.Create(new { tenantSlug = "acme", email = "a@b.c", password = "x" });
        var badInternalAuth = await apiClient.SendAsync(badInternalAuthReq);
        Assert.Equal(HttpStatusCode.Unauthorized, badInternalAuth.StatusCode);

        // 5. /hubs/operations without authenticated tenant context -> 401
        var unauthHub = await apiClient.GetAsync("/hubs/operations");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthHub.StatusCode);
    }

    [Fact]
    public async Task EdgeProxy_Enforces_Bff_Session_Blocks_CrossTenant_Subdomain_Spoofing_And_Isolates_Data()
    {
        var slugA = $"t-a-{Guid.NewGuid():N}"[..14];
        var slugB = $"t-b-{Guid.NewGuid():N}"[..14];

        var tenantAId = await CreateTenantAsync(slugA, "Tenant Alpha");
        var tenantBId = await CreateTenantAsync(slugB, "Tenant Beta");

        var alphaEmail = $"operator@{slugA}.test";
        var betaEmail = $"operator@{slugB}.test";
        await ProvisionMemberAsync(tenantAId, alphaEmail, "AlphaPassword!2026", "Admin");
        await ProvisionMemberAsync(tenantBId, betaEmail, "BetaPassword!2026", "Admin");

        using var edgeClient = fixture.EdgeProxyFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

        // 1. Unauthenticated /api/* call on tenant subdomain -> 401
        using (var unauthReq = new HttpRequestMessage(HttpMethod.Get, $"http://{slugA}.localhost/api/catalog/skus"))
        {
            var unauthResp = await edgeClient.SendAsync(unauthReq);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);
        }

        // 2. Wrong password -> 401
        using (var wrongPwdReq = new HttpRequestMessage(HttpMethod.Post, $"http://{slugA}.localhost/bff/login"))
        {
            wrongPwdReq.Content = JsonContent.Create(new { email = alphaEmail, password = "WrongPassword!999", tenantSlug = slugA });
            var wrongPwdResp = await edgeClient.SendAsync(wrongPwdReq);
            Assert.Equal(HttpStatusCode.Unauthorized, wrongPwdResp.StatusCode);
        }

        // 3. Login on tenant A & B subdomains -> receives HttpOnly SameSite=Lax cookie
        var cookieA = await LoginViaEdgeProxyAsync(edgeClient, slugA, alphaEmail, "AlphaPassword!2026");
        var cookieB = await LoginViaEdgeProxyAsync(edgeClient, slugB, betaEmail, "BetaPassword!2026");

        // 4. Cross-tenant subdomain spoofing: send Tenant A's cookie to Tenant B's host -> 403 Forbidden
        using (var spoofHostReq = new HttpRequestMessage(HttpMethod.Get, $"http://{slugB}.localhost/api/catalog/skus"))
        {
            spoofHostReq.Headers.Add("Cookie", cookieA);
            var spoofHostResp = await edgeClient.SendAsync(spoofHostReq);
            Assert.Equal(HttpStatusCode.Forbidden, spoofHostResp.StatusCode);
        }

        // 4b. Cross-subdomain CSRF defense: POST with mismatched sibling Origin header -> 403 Forbidden
        using (var csrfReq = new HttpRequestMessage(HttpMethod.Post, $"http://{slugA}.localhost/api/catalog/skus"))
        {
            csrfReq.Headers.Add("Cookie", cookieA);
            csrfReq.Headers.TryAddWithoutValidation("Origin", $"http://{slugB}.localhost");
            csrfReq.Content = JsonContent.Create(new { skuCode = "CSRF-SKU", name = "Blocked" });
            var csrfResp = await edgeClient.SendAsync(csrfReq);
            Assert.Equal(HttpStatusCode.Forbidden, csrfResp.StatusCode);
        }

        // 5. Create SKU as Tenant A (also inject spoofed X-Tenant-Id for Tenant B to prove EdgeProxy strips it)
        using (var createSkuReq = new HttpRequestMessage(HttpMethod.Post, $"http://{slugA}.localhost/api/catalog/skus"))
        {
            createSkuReq.Headers.Add("Cookie", cookieA);
            createSkuReq.Headers.TryAddWithoutValidation("X-Tenant-Id", tenantBId.ToString("D"));
            createSkuReq.Content = JsonContent.Create(new { skuCode = "ALPHA-ONLY-SKU", name = "Alpha Mug" });
            var createSkuResp = await edgeClient.SendAsync(createSkuReq);
            Assert.Equal(HttpStatusCode.OK, createSkuResp.StatusCode);
        }

        // 6. Tenant A sees its SKU; Tenant B sees zero SKUs (strict BOLA/IDOR isolation)
        using (var listAReq = new HttpRequestMessage(HttpMethod.Get, $"http://{slugA}.localhost/api/catalog/skus"))
        {
            listAReq.Headers.Add("Cookie", cookieA);
            var listAResp = await edgeClient.SendAsync(listAReq);
            Assert.Equal(HttpStatusCode.OK, listAResp.StatusCode);
            var bodyA = await listAResp.Content.ReadAsStringAsync();
            Assert.Contains("ALPHA-ONLY-SKU", bodyA, StringComparison.Ordinal);
        }

        using (var listBReq = new HttpRequestMessage(HttpMethod.Get, $"http://{slugB}.localhost/api/catalog/skus"))
        {
            listBReq.Headers.Add("Cookie", cookieB);
            var listBResp = await edgeClient.SendAsync(listBReq);
            Assert.Equal(HttpStatusCode.OK, listBResp.StatusCode);
            var bodyB = await listBResp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("ALPHA-ONLY-SKU", bodyB, StringComparison.Ordinal);
        }

        // 7. Server-backed logout immediately revokes the session token
        using (var logoutReq = new HttpRequestMessage(HttpMethod.Post, $"http://{slugA}.localhost/bff/logout"))
        {
            logoutReq.Headers.Add("Cookie", cookieA);
            var logoutResp = await edgeClient.SendAsync(logoutReq);
            Assert.Equal(HttpStatusCode.NoContent, logoutResp.StatusCode);
        }

        using (var afterLogoutReq = new HttpRequestMessage(HttpMethod.Get, $"http://{slugA}.localhost/api/catalog/skus"))
        {
            afterLogoutReq.Headers.Add("Cookie", cookieA);
            var afterLogoutResp = await edgeClient.SendAsync(afterLogoutReq);
            Assert.Equal(HttpStatusCode.Unauthorized, afterLogoutResp.StatusCode);
        }
    }

    [Fact]
    public async Task EdgeProxy_And_Api_Enforce_MustChangePassword_And_Granular_Permissions()
    {
        var slug = $"rbac-{Guid.NewGuid():N}"[..14];
        var tenantId = await CreateTenantAsync(slug, "RBAC Merchant");

        var packerEmail = $"packer@{slug}.test";
        var opsEmail = $"ops-plus@{slug}.test";

        // 1. Packer with mustChangePassword=true
        await ProvisionMemberAsync(tenantId, packerEmail, "TempPacker!2026", "Packer", mustChangePassword: true);
        // 2. Operator with extra integrations:manage permission
        await ProvisionMemberAsync(
            tenantId,
            opsEmail,
            "OpsPlusPass!2026",
            "Operator",
            extraPermissions: ["integrations:manage"],
            mustChangePassword: false);

        using var edgeClient = fixture.EdgeProxyFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

        var packerCookie = await LoginViaEdgeProxyAsync(edgeClient, slug, packerEmail, "TempPacker!2026");

        // Blocked server-side from /api/* until password is changed
        using (var blockedReq = new HttpRequestMessage(HttpMethod.Get, $"http://{slug}.localhost/api/orders"))
        {
            blockedReq.Headers.Add("Cookie", packerCookie);
            var blockedResp = await edgeClient.SendAsync(blockedReq);
            Assert.Equal(HttpStatusCode.Forbidden, blockedResp.StatusCode);
        }

        // Change password via /bff/change-password -> unblocks normal workspace access
        using (var changeReq = new HttpRequestMessage(HttpMethod.Post, $"http://{slug}.localhost/bff/change-password"))
        {
            changeReq.Headers.Add("Cookie", packerCookie);
            changeReq.Content = JsonContent.Create(new
            {
                currentPassword = "TempPacker!2026",
                newPassword = "NewStrongPacker!2026",
            });
            var changeResp = await edgeClient.SendAsync(changeReq);
            Assert.Equal(HttpStatusCode.NoContent, changeResp.StatusCode);
        }

        // Packer can read orders, but gets 403 on integrations & team management
        using (var ordersReq = new HttpRequestMessage(HttpMethod.Get, $"http://{slug}.localhost/api/orders"))
        {
            ordersReq.Headers.Add("Cookie", packerCookie);
            Assert.Equal(HttpStatusCode.OK, (await edgeClient.SendAsync(ordersReq)).StatusCode);
        }

        using (var forbiddenIntReq = new HttpRequestMessage(HttpMethod.Get, $"http://{slug}.localhost/api/integrations/accounts"))
        {
            forbiddenIntReq.Headers.Add("Cookie", packerCookie);
            Assert.Equal(HttpStatusCode.Forbidden, (await edgeClient.SendAsync(forbiddenIntReq)).StatusCode);
        }

        using (var forbiddenTeamReq = new HttpRequestMessage(HttpMethod.Get, $"http://{slug}.localhost/api/team/members"))
        {
            forbiddenTeamReq.Headers.Add("Cookie", packerCookie);
            Assert.Equal(HttpStatusCode.Forbidden, (await edgeClient.SendAsync(forbiddenTeamReq)).StatusCode);
        }

        // Operator with extra integrations:manage permission gets 200 on integrations, still 403 on team
        var opsCookie = await LoginViaEdgeProxyAsync(edgeClient, slug, opsEmail, "OpsPlusPass!2026");

        using (var allowedIntReq = new HttpRequestMessage(HttpMethod.Get, $"http://{slug}.localhost/api/integrations/accounts"))
        {
            allowedIntReq.Headers.Add("Cookie", opsCookie);
            Assert.Equal(HttpStatusCode.OK, (await edgeClient.SendAsync(allowedIntReq)).StatusCode);
        }

        using (var opsTeamReq = new HttpRequestMessage(HttpMethod.Get, $"http://{slug}.localhost/api/team/members"))
        {
            opsTeamReq.Headers.Add("Cookie", opsCookie);
            Assert.Equal(HttpStatusCode.Forbidden, (await edgeClient.SendAsync(opsTeamReq)).StatusCode);
        }
    }

    [Fact]
    public async Task EdgeProxy_Proxies_Shopify_Webhook_To_ConnectorWorker_And_Ingests_Order_Into_Api()
    {
        var slug = $"wh-{Guid.NewGuid():N}"[..14];
        var tenantId = await CreateTenantAsync(slug, "Webhook Merchant");
        var webhookEmail = $"ops@{slug}.test";
        await ProvisionMemberAsync(tenantId, webhookEmail, "WebhookPass!2026", "Admin");

        using var edgeClient = fixture.EdgeProxyFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

        var cookie = await LoginViaEdgeProxyAsync(edgeClient, slug, webhookEmail, "WebhookPass!2026");

        // Configure a Shopify account via EdgeProxy -> Api with a known webhook secret
        const string webhookSecret = "shpss_e2e_test_webhook_secret";
        using (var upsertAccountReq = new HttpRequestMessage(HttpMethod.Post, $"http://{slug}.localhost/api/integrations/accounts/shopify"))
        {
            upsertAccountReq.Headers.Add("Cookie", cookie);
            upsertAccountReq.Content = JsonContent.Create(new
            {
                displayName = "RO Store",
                fields = new Dictionary<string, string>
                {
                    ["baseUrl"] = "https://ro-flagship.myshopify.com",
                    ["accessToken"] = "shpat_e2e_test_token",
                    ["webhookSecret"] = webhookSecret,
                },
            });
            var upsertResp = await edgeClient.SendAsync(upsertAccountReq);
            Assert.True(upsertResp.IsSuccessStatusCode, $"Account upsert failed: {upsertResp.StatusCode}");
        }

        const string shopifyOrderJson =
            """{"id":7700123456,"name":"#RO-1001","currency":"RON","updated_at":"2026-12-29T18:00:00Z","line_items":[{"sku":"CAFEA-250G","variant_id":55001,"quantity":2,"price":"45.00"}]}""";
        var bodyBytes = Encoding.UTF8.GetBytes(shopifyOrderJson);

        // 1. Missing signature header -> 401
        using (var noSigReq = new HttpRequestMessage(HttpMethod.Post, $"http://webhooks.localhost/webhooks/shopify/{tenantId:D}/ro-store"))
        {
            noSigReq.Content = new ByteArrayContent(bodyBytes);
            var noSigResp = await edgeClient.SendAsync(noSigReq);
            Assert.Equal(HttpStatusCode.Unauthorized, noSigResp.StatusCode);
        }

        // 2. Invalid HMAC signature -> 401
        using (var badSigReq = new HttpRequestMessage(HttpMethod.Post, $"http://webhooks.localhost/webhooks/shopify/{tenantId:D}/ro-store"))
        {
            badSigReq.Headers.TryAddWithoutValidation("X-Shopify-Hmac-Sha256", "invalid-signature");
            badSigReq.Content = new ByteArrayContent(bodyBytes);
            var badSigResp = await edgeClient.SendAsync(badSigReq);
            Assert.Equal(HttpStatusCode.Unauthorized, badSigResp.StatusCode);
        }

        // 3. Valid HMAC signature -> 200 and order appears in Tenant's Orders Inbox via EdgeProxy -> Api
        var validSig = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(webhookSecret), bodyBytes));
        using (var validReq = new HttpRequestMessage(HttpMethod.Post, $"http://webhooks.localhost/webhooks/shopify/{tenantId:D}/ro-store"))
        {
            validReq.Headers.TryAddWithoutValidation("X-Shopify-Hmac-Sha256", validSig);
            validReq.Headers.TryAddWithoutValidation("X-Shopify-Topic", "orders/create");
            validReq.Content = new ByteArrayContent(bodyBytes);
            var validResp = await edgeClient.SendAsync(validReq);
            Assert.Equal(HttpStatusCode.OK, validResp.StatusCode);
        }

        using (var ordersReq = new HttpRequestMessage(HttpMethod.Get, $"http://{slug}.localhost/api/orders"))
        {
            ordersReq.Headers.Add("Cookie", cookie);
            var ordersResp = await edgeClient.SendAsync(ordersReq);
            Assert.Equal(HttpStatusCode.OK, ordersResp.StatusCode);
            var ordersJson = await ordersResp.Content.ReadAsStringAsync();
            Assert.Contains("7700123456", ordersJson, StringComparison.Ordinal);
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

    private async Task ProvisionMemberAsync(
        Guid tenantId,
        string email,
        string password,
        string role,
        string[]? extraPermissions = null,
        bool mustChangePassword = false)
    {
        using var apiClient = fixture.ApiFactory.CreateClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/tenants/{tenantId:D}/members");
        req.Headers.TryAddWithoutValidation("X-OmniHub-Admin-Key", FullStackHttpFixture.AdminKey);
        req.Content = JsonContent.Create(new
        {
            email,
            displayName = email,
            password,
            role,
            extraPermissions,
            mustChangePassword,
        });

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
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", setCookie, StringComparison.OrdinalIgnoreCase);

        // Return "name=value" portion for Cookie request header.
        return setCookie.Split(';', 2)[0];
    }
}
