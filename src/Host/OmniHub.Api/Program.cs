using Microsoft.AspNetCore.SignalR;
using OmniHub.Catalog.Module;
using OmniHub.ControlPlane.Module;
using OmniHub.Inventory.Module;
using OmniHub.Orders.Module;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;
using OmniHub.Platform.Messaging;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ITenantContext, HttpTenantContext>();
builder.Services.AddSignalR();

builder.Services
    .AddPlatformData(builder.Configuration)
    .AddPlatformMessaging()
    .AddControlPlaneModule()
    .AddCatalogModule()
    .AddInventoryModule()
    .AddOrdersModule();

var app = builder.Build();

if (app.Configuration.GetValue("Database:AutoMigrate", false))
{
    var migrator = app.Services.GetRequiredService<IDatabaseMigrator>();
    await migrator.MigrateControlPlaneAsync();
    await migrator.MigrateCellAsync("shared-1");
}

app.MapGet("/health", () => TypedResults.Ok(new { status = "ok", service = "OmniHub.Api" }));

app.MapControlPlaneEndpoints();
app.MapCatalogEndpoints();
app.MapInventoryEndpoints();
app.MapOrdersEndpoints();
app.MapHub<OperationsHub>("/hubs/operations");

app.Run();

internal sealed class HttpTenantContext(IHttpContextAccessor accessor) : ITenantContext
{
    public TenantId TenantId
    {
        get
        {
            var raw = accessor.HttpContext?.Request.Headers["X-Tenant-Id"].FirstOrDefault();
            return Guid.TryParse(raw, out var id) ? new TenantId(id) : TenantId.Empty;
        }
    }

    public string? TenantSlug => accessor.HttpContext?.Request.Headers["X-Tenant-Slug"].FirstOrDefault();
}

internal sealed class OperationsHub : Hub
{
    public Task JoinTenantGroup(string tenantId) => Groups.AddToGroupAsync(Context.ConnectionId, $"tenant:{tenantId}");
}

public partial class Program;
