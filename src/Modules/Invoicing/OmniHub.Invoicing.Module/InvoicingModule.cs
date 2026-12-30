using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OmniHub.Invoicing.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;

namespace OmniHub.Invoicing.Module;

public static class InvoicingModule
{
    public static IServiceCollection AddInvoicingModule(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddDataPlaneMigrations(typeof(InvoicingModule).Assembly);
        services.AddScoped<IInvoicingService, InvoicingService>();
        return services;
    }

    public static IEndpointRouteBuilder MapInvoicingEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/invoices")
            .WithMetadata(new RequiredPermissionMetadata(TenantPermissions.InvoicingIssue))
            .WithMetadata(OperationRiskMetadata.KeyedIdempotentFinancialOrSecurityImpact);

        group.MapGet("/", async (ITenantContext tenant, IInvoicingService invoicing, CancellationToken ct) =>
            TypedResults.Ok(await invoicing.ListInvoicesAsync(tenant.TenantId, ct).ConfigureAwait(false)))
            .WithMetadata(OperationRiskMetadata.ReadOnly);

        group.MapPost("/", async (IssueInvoiceRequest req, ITenantContext tenant, IInvoicingService invoicing, CancellationToken ct) =>
            TypedResults.Ok(await invoicing.IssueInvoiceAsync(
                new IssueInvoiceCommand(
                    tenant.TenantId,
                    req.OrderId,
                    req.Series,
                    req.NetTotal,
                    req.VatRate,
                    req.Currency,
                    req.IdempotencyKey), ct).ConfigureAwait(false)));

        return endpoints;
    }

    private sealed record IssueInvoiceRequest(
        Guid OrderId,
        string Series,
        decimal NetTotal,
        decimal VatRate,
        string Currency,
        string IdempotencyKey);
}
