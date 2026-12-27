using OmniHub.Platform.Abstractions;

namespace OmniHub.Orders.Contracts;

public sealed record IngestOrderCommand(
    TenantId TenantId,
    string ChannelId,
    string ExternalOrderId,
    IReadOnlyList<IngestOrderLine> Lines);

public sealed record IngestOrderLine(string ExternalSku, long Quantity, decimal UnitPrice, string Currency);

public sealed record IngestOrderResult(Guid OrderId, bool AlreadyIngested);

public interface IOrderIntake
{
    Task<IngestOrderResult> IngestAsync(IngestOrderCommand command, CancellationToken ct = default);
}
