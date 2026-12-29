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

        // 4. Internal worker route without/with wrong X-OmniHub-Worker-Key -> 401
        using var badWorkerReq = new HttpRequestMessage(HttpMethod.Get, "/internal/worker/sync-jobs/pending");
        badWorkerReq.Headers.TryAddWithoutValidation("X-OmniHub-Worker-Key", "wrong-worker-key");
        var badWorker = await apiClient.SendAsync(badWorkerReq);
        Assert.Equal(HttpStatusCode.Unauthorized, badWorker.StatusCode);
    }

    [Fact]
    public async Task EdgeProxy_Enforces_Bff_Session_Blocks_CrossTenant_Subdomain_Spoofing_And_Isolates_Data()
    {
        var slugA = $"t-a-{Guid.NewGuid():N}"[..14];
        var slugB = $"t-b-{Guid.NewGuid():N}"[..14];

        var tenantAId = await CreateTenantAsync(slugA, "Tenant Alpha");
        var tenantBId = await CreateTenantAsync(slugB, "Tenant Beta");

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

        // 2. Login on tenant A subdomain -> receives HttpOnly SameSite=Lax cookie
        var cookieA = await LoginViaEdgeProxyAsync(edgeClient, slugA, "operator@alpha.test");
        var cookieB = await LoginViaEdgeProxyAsync(edgeClient, slugB, "operator@beta.test");

        // 3. Cross-tenant subdomain spoofing: send Tenant A's cookie to Tenant B's host -> 403 Forbidden
        using (var spoofHostReq = new HttpRequestMessage(HttpMethod.Get, $"http://{slugB}.localhost/api/catalog/skus"))
        {
            spoofHostReq.Headers.Add("Cookie", cookieA);
            var spoofHostResp = await edgeClient.SendAsync(spoofHostReq);
            Assert.Equal(HttpStatusCode.Forbidden, spoofHostResp.StatusCode);
        }

        // 4. Create SKU as Tenant A (also inject a spoofed X-Tenant-Id for Tenant B to prove EdgeProxy strips it)
        using (var createSkuReq = new HttpRequestMessage(HttpMethod.Post, $"http://{slugA}.localhost/api/catalog/skus"))
        {
            createSkuReq.Headers.Add("Cookie", cookieA);
            createSkuReq.Headers.TryAddWithoutValidation("X-Tenant-Id", tenantBId.ToString("D"));
            createSkuReq.Content = JsonContent.Create(new { skuCode = "ALPHA-ONLY-SKU", name = "Alpha Mug" });
            var createSkuResp = await edgeClient.SendAsync(createSkuReq);
            Assert.Equal(HttpStatusCode.OK, createSkuResp.StatusCode);
        }

        // 5. Tenant A sees its SKU; Tenant B sees zero SKUs (strict BOLA/IDOR isolation)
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

        Assert.NotEqual(tenantAId, tenantBId);
    }

    [Fact]
    public async Task EdgeProxy_Proxies_Shopify_Webhook_To_ConnectorWorker_And_Ingests_Order_Into_Api()
    {
        var slug = $"wh-{Guid.NewGuid():N}"[..14];
        var tenantId = await CreateTenantAsync(slug, "Webhook Merchant");

        using var edgeClient = fixture.EdgeProxyFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
            HandleCookies = false,
        });

        var cookie = await LoginViaEdgeProxyAsync(edgeClient, slug, "ops@webhook.test");

        // Configure a Shopify account via EdgeProxy -> Api with a known webhook secret
        const string webhookSecret = "shpss_e2e_test_webhook_secret";
        using (var upsertAccountReq = new HttpRequestMessage(HttpMethod.Post, $"http://{slug}.localhost/api/integrations/accounts/shopify"))
        {
            upsertAccountReq.Headers.Add("Cookie", cookie);
            upsertAccountReq.Content = JsonContent.Create(new
            {
                accountId = "ro-store",
                displayName = "RO Flagship Store",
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
        req.Content = JsonContent.Create(new { slug, displayName });

        var resp = await apiClient.SendAsync(req);
        Assert.True(resp.IsSuccessStatusCode, $"Tenant creation failed: {resp.StatusCode}");

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var idElem = doc.RootElement.GetProperty("tenantId");
        var raw = idElem.ValueKind == JsonValueKind.Object ? idElem.GetProperty("value").GetString() : idElem.GetString();
        return Guid.Parse(raw!);
    }

    private static async Task<string> LoginViaEdgeProxyAsync(HttpClient edgeClient, string slug, string email)
    {
        using var loginReq = new HttpRequestMessage(HttpMethod.Post, $"http://{slug}.localhost/bff/login");
        loginReq.Content = JsonContent.Create(new { email, tenantSlug = slug });

        var resp = await edgeClient.SendAsync(loginReq);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var setCookie = Assert.Single(resp.Headers.GetValues("Set-Cookie"));
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", setCookie, StringComparison.OrdinalIgnoreCase);

        // Return "name=value" portion for Cookie request header.
        return setCookie.Split(';', 2)[0];
    }
}
