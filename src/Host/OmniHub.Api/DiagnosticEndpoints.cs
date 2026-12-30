using OmniHub.Automation.Contracts;
using OmniHub.Inventory.Contracts;
using OmniHub.Orders.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Shipping.Contracts;

namespace OmniHub.Api;

/// <summary>
/// Read-only, PII-scrubbed, per-section RBAC-gated cross-module causal diagnostic composition endpoint (ADR-007).
/// Composes sibling module *.Contracts without direct SQL access, serving Shadow-mode debugging,
/// support engineers, and future AI SRE/ops agents from one authoritative view.
/// </summary>
internal static class DiagnosticEndpoints
{
    private static readonly HashSet<string> ActiveShipmentLockStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "PENDING",
        "DISPATCHING",
        "RETRY_SCHEDULED",
        "RECONCILING",
        "RECONCILING_ACTIVE",
    };

    public static IEndpointRouteBuilder MapDiagnosticEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/diagnostics")
            .WithTags("Diagnostics")
            .WithMetadata(new RequiredPermissionMetadata(TenantPermissions.OrdersRead))
            .WithMetadata(OperationRiskMetadata.ReadOnly);

        group.MapGet("/orders/{orderId:guid}", async (
            Guid orderId,
            ITenantContext tenant,
            IUserContext user,
            IOperationContext opContext,
            IOrderIntake orders,
            IShippingService shipping,
            IInventoryLedger inventory,
            IAutomationEngine automation,
            CancellationToken ct) =>
        {
            var order = await orders.GetOrderAsync(tenant.TenantId, orderId, ct).ConfigureAwait(false);
            if (order is null)
            {
                return Results.NotFound();
            }

            // STRIDE (OWASP API5 BFLA): enforce each sibling module's granular permission fail-closed.
            var canReadShipments = user.HasPermission(TenantPermissions.OrdersPack);
            var canReadInventory = user.HasPermission(TenantPermissions.InventoryRead);
            var canReadAutomations = user.HasPermission(TenantPermissions.AutomationsManage);

            var redactedSections = new List<string>(3);
            if (!canReadShipments) redactedSections.Add("shipments");
            if (!canReadInventory) redactedSections.Add("inventoryLedger");
            if (!canReadAutomations) redactedSections.Add("automationExecutionLog");

            // DDIA Ch. 1: execute allowed independent module queries concurrently to minimize tail latency.
            var shipmentsTask = canReadShipments
                ? shipping.ListShipmentsAsync(tenant.TenantId, orderId, ct)
                : Task.FromResult<IReadOnlyList<ShipmentDto>>([]);
            var ledgerTask = canReadInventory
                ? inventory.ListLedgerEntriesAsync(tenant.TenantId, skuId: null, limit: 100, referenceId: orderId, ct: ct)
                : Task.FromResult<IReadOnlyList<InventoryLedgerEntryDto>>([]);
            var automationTask = canReadAutomations
                ? automation.GetOrderExecutionLogAsync(tenant.TenantId, orderId, ct)
                : Task.FromResult<IReadOnlyList<AutomationExecutionLogDto>>([]);

            await Task.WhenAll(shipmentsTask, ledgerTask, automationTask).ConfigureAwait(false);

            var shipments = await shipmentsTask.ConfigureAwait(false);
            var ledgerEntries = await ledgerTask.ConfigureAwait(false);
            var automationLog = await automationTask.ConfigureAwait(false);

            var hasActiveOrReconcilingShipment = shipments.Any(s => ActiveShipmentLockStatuses.Contains(s.Status));
            var reconciledOrderActions = ReconcileOrderActions(
                order.AllowedActions ?? [],
                canReadShipments,
                hasActiveOrReconcilingShipment);

            var sanitizedOrder = new OrderDiagnosticSummary(
                order.OrderId,
                order.ChannelId,
                order.ChannelAccountId,
                DiagnosticSanitizer.SanitizeDiagnosticText(order.ExternalOrderId, 128, redactPii: true),
                SanitizeNullable(order.ExternalOrderNumber, 128),
                order.WarehouseId,
                order.Status,
                SanitizeNullable(order.StatusReason, 300),
                SanitizeNullable(order.CarrierCode, 64),
                SanitizeNullable(order.TrackingNumber, 128),
                order.TotalAmount,
                order.Currency,
                order.FinancialStatus,
                order.IsCashOnDelivery,
                order.PlacedAt,
                order.CreatedAt,
                order.ResolvedLines,
                reconciledOrderActions);

            // Explicit taint boundary (ADR-007): untrusted buyer/external text is separated and PII/secret-redacted.
            var untrustedInputs = new UntrustedOrderInputsSnapshot(
                HasCustomerNote: !string.IsNullOrWhiteSpace(order.CustomerNote),
                CustomerNoteRedacted: SanitizeNullable(order.CustomerNote, 240),
                StatusReasonRedacted: SanitizeNullable(order.StatusReason, 240),
                ShippingCity: SanitizeNullable(order.ShippingAddress?.City, 80),
                ShippingCounty: SanitizeNullable(order.ShippingAddress?.Province, 80),
                ShippingCountry: SanitizeNullable(order.ShippingAddress?.Country, 16));

            var shipmentViews = shipments.Select(s => new ShipmentDiagnosticSummary(
                s.ShipmentId,
                s.CarrierCode,
                s.ChannelAccountId,
                s.ServiceCode,
                s.Status,
                SanitizeNullable(s.TrackingNumber, 128),
                s.HasLabel,
                s.AttemptCount,
                SanitizeNullable(s.SafeErrorMessage, 300),
                s.CreatedAt,
                s.UpdatedAt,
                s.AllowedActions ?? [])).ToArray();

            var ledgerViews = ledgerEntries.Select(l => new LedgerDiagnosticEntry(
                l.LedgerId,
                l.WarehouseId,
                l.SkuId,
                l.MovementType,
                l.OnHandDelta,
                l.ReservedDelta,
                DiagnosticSanitizer.SanitizeDiagnosticText(l.ReferenceType, 128, redactPii: true),
                l.ReferenceId,
                l.ActorType,
                l.ActorId,
                l.OnBehalfOfUserId,
                l.CorrelationId,
                SanitizeNullable(l.ReasonRef, 200),
                l.CreatedAt)).ToArray();

            var automationViews = automationLog.Select(a => new AutomationDiagnosticEntry(
                a.ExecutionId,
                a.RuleId,
                a.TriggerEvent,
                a.HopCount,
                a.Outcome,
                DiagnosticSanitizer.SanitizeDiagnosticText(a.Detail, 240, redactPii: true),
                a.ActorType,
                a.ActorId,
                a.CorrelationId,
                a.CausationId,
                a.ExecutedAt)).ToArray();

            return TypedResults.Ok(new OrderDiagnosticSnapshot(
                opContext.CorrelationId,
                sanitizedOrder,
                untrustedInputs,
                shipmentViews,
                ledgerViews,
                automationViews,
                redactedSections));
        });

        return endpoints;
    }

    private static IReadOnlyList<OperationalAffordance> ReconcileOrderActions(
        IReadOnlyList<OperationalAffordance> actions,
        bool canReadShipments,
        bool hasActiveOrReconcilingShipment)
    {
        if (actions.Count == 0)
        {
            return actions;
        }

        return actions.Select(action =>
        {
            if (string.Equals(action.Action, "create_shipment", StringComparison.Ordinal))
            {
                if (!canReadShipments)
                {
                    return action with
                    {
                        Blocked = true,
                        BlockedReason = "Caller lacks orders:pack permission to inspect or create shipments.",
                    };
                }

                if (hasActiveOrReconcilingShipment)
                {
                    return action with
                    {
                        Blocked = true,
                        BlockedReason = "An active or reconciling shipment already exists for this order; do not create a duplicate shipment.",
                    };
                }
            }

            return action;
        }).ToArray();
    }

    private static string? SanitizeNullable(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var sanitized = DiagnosticSanitizer.SanitizeDiagnosticText(value, maxLength, redactPii: true);
        return string.IsNullOrEmpty(sanitized) ? null : sanitized;
    }

    private sealed record OrderDiagnosticSnapshot(
        string CorrelationId,
        OrderDiagnosticSummary Order,
        UntrustedOrderInputsSnapshot UntrustedExternalInputs,
        IReadOnlyList<ShipmentDiagnosticSummary> Shipments,
        IReadOnlyList<LedgerDiagnosticEntry> InventoryLedger,
        IReadOnlyList<AutomationDiagnosticEntry> AutomationExecutionLog,
        IReadOnlyList<string> RedactedSections);

    private sealed record OrderDiagnosticSummary(
        Guid OrderId,
        string ChannelId,
        string ChannelAccountId,
        string ExternalOrderId,
        string? ExternalOrderNumber,
        Guid WarehouseId,
        string Status,
        string? StatusReason,
        string? CarrierCode,
        string? TrackingNumber,
        decimal TotalAmount,
        string Currency,
        string? FinancialStatus,
        bool IsCashOnDelivery,
        DateTimeOffset? PlacedAt,
        DateTimeOffset CreatedAt,
        IReadOnlyList<OrderResolvedLineDto> ResolvedLines,
        IReadOnlyList<OperationalAffordance> AllowedActions);

    private sealed record UntrustedOrderInputsSnapshot(
        bool HasCustomerNote,
        string? CustomerNoteRedacted,
        string? StatusReasonRedacted,
        string? ShippingCity,
        string? ShippingCounty,
        string? ShippingCountry);

    private sealed record ShipmentDiagnosticSummary(
        Guid ShipmentId,
        string CarrierCode,
        string ChannelAccountId,
        string ServiceCode,
        string Status,
        string? TrackingNumber,
        bool HasLabel,
        int AttemptCount,
        string? SafeErrorMessage,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        IReadOnlyList<OperationalAffordance> AllowedActions);

    private sealed record LedgerDiagnosticEntry(
        Guid LedgerId,
        Guid WarehouseId,
        Guid SkuId,
        string MovementType,
        long OnHandDelta,
        long ReservedDelta,
        string ReferenceType,
        Guid? ReferenceId,
        string ActorType,
        Guid? ActorId,
        Guid? OnBehalfOfUserId,
        string? CorrelationId,
        string? ReasonRef,
        DateTimeOffset CreatedAt);

    private sealed record AutomationDiagnosticEntry(
        Guid ExecutionId,
        Guid? RuleId,
        string TriggerEvent,
        int HopCount,
        string Outcome,
        string Detail,
        string ActorType,
        Guid? ActorId,
        string? CorrelationId,
        string? CausationId,
        DateTimeOffset ExecutedAt);
}
