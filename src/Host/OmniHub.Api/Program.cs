using OmniHub.ControlPlane.Module;
using OmniHub.Inventory.Module;
using OmniHub.Orders.Module;
using OmniHub.Platform.Data;
using OmniHub.Platform.Messaging;

var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddPlatformData(builder.Configuration)
    .AddPlatformMessaging()
    .AddControlPlaneModule()
    .AddInventoryModule()
    .AddOrdersModule();

var app = builder.Build();

app.MapGet("/health", () => TypedResults.Ok(new { status = "ok", service = "OmniHub.Api" }));

app.MapControlPlaneEndpoints();
app.MapInventoryEndpoints();
app.MapOrdersEndpoints();

app.Run();

public partial class Program;
