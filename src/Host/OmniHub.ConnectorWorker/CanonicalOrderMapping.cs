using OmniHub.Connectors.Sdk;
using OmniHub.Orders.Contracts;

namespace OmniHub.ConnectorWorker;

internal static class CanonicalOrderMapping
{
    public static IngestOrderCommand ToIngestCommand(CanonicalOrderEvent order, string channelAccountId, Guid warehouseId) =>
        new(
            order.TenantId,
            order.ChannelId,
            order.ExternalOrderId,
            warehouseId,
            order.Lines.Select(l => new IngestOrderLine(l.ExternalSku, l.Quantity, l.UnitPrice, l.Currency)).ToArray(),
            order.ExternalOrderNumber,
            order.PlacedAt,
            order.CustomerName,
            order.CustomerEmail,
            order.CustomerPhone,
            MapShippingAddress(order.ShippingAddress),
            order.TotalAmount,
            order.Currency,
            order.FinancialStatus,
            order.PaymentMethod,
            order.IsCashOnDelivery,
            order.CustomerNote,
            channelAccountId,
            order.IsCancelled,
            order.CancelReason,
            order.IsFulfilled,
            order.CarrierCode,
            order.TrackingNumber);

    public static SyncExternalOrderLifecycleCommand ToLifecycleCommand(CanonicalOrderEvent order, string channelAccountId) =>
        new(
            order.TenantId,
            order.ChannelId,
            order.ExternalOrderId,
            order.ExternalOrderNumber,
            order.PlacedAt,
            order.CustomerName,
            order.CustomerEmail,
            order.CustomerPhone,
            MapShippingAddress(order.ShippingAddress),
            order.TotalAmount,
            order.Currency,
            order.FinancialStatus,
            order.PaymentMethod,
            order.IsCashOnDelivery,
            order.CustomerNote,
            order.IsCancelled,
            order.CancelReason,
            order.IsFulfilled,
            order.CarrierCode,
            order.TrackingNumber,
            channelAccountId);

    private static OrderShippingAddressDto? MapShippingAddress(CanonicalShippingAddress? addr) =>
        addr is null
            ? null
            : new OrderShippingAddressDto(
                addr.RecipientName,
                addr.Company,
                addr.Address1,
                addr.Address2,
                addr.City,
                addr.Province,
                addr.PostalCode,
                addr.Country,
                addr.Phone);
}
