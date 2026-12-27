using OmniHub.Platform.Abstractions;

namespace OmniHub.Invoicing.Contracts;

public sealed record IssueInvoiceCommand(
    TenantId TenantId,
    Guid OrderId,
    string Series,
    decimal NetTotal,
    decimal VatRate,
    string Currency,
    string IdempotencyKey);

public sealed record InvoiceDto(
    Guid InvoiceId,
    Guid OrderId,
    string InvoiceNumber,
    long SequenceNumber,
    decimal NetTotal,
    decimal VatRate,
    decimal VatTotal,
    decimal GrossTotal,
    string Currency,
    DateTimeOffset IssuedAt);

/// <summary>
/// Deep module facade for tenant-scoped sequential invoice numbering and VAT documents (ADR-005).
/// </summary>
public interface IInvoicingService
{
    Task<InvoiceDto> IssueInvoiceAsync(IssueInvoiceCommand command, CancellationToken ct = default);
    Task<IReadOnlyList<InvoiceDto>> ListInvoicesAsync(TenantId tenantId, CancellationToken ct = default);
}
