var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));

var app = builder.Build();

app.MapGet("/health", () => TypedResults.Ok(new { status = "ok", service = "OmniHub.EdgeProxy" }));
app.MapReverseProxy();

app.Run();

public partial class Program;
