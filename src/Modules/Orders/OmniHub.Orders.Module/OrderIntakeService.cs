using System.Text.Json;
using Dapper;
using OmniHub.Catalog.Contracts;
using OmniHub.Inventory.Contracts;
using OmniHub.Orders.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;

namespace OmniHub.Orders.Module;

internal sealed class OrderIntakeService(
    ITenantDbRouter dbRouter,
    ICatalogService catalogService,
    IInventoryLedger inventoryLedger,
    TimeProvider timeProvider) : IOrderIntake
{
    private const int MaxOrderLinesPerRequest = 500;
    private const int MaxBulkOrderIds = 200;

    private static readonly HashSet<string> AllowedOrderStatuses = new(StringComparer.Ordinal)
    {
        "NEW", "UNMAPPED", "BACKORDERED", "RESERVED", "PACKED", "SHIPPED", "CANCELLED",
    };

    public async Task<IngestOrderResult> IngestAsync(IngestOrderCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.TenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(command));
        }

        if (string.IsNullOrWhiteSpace(command.ChannelId) || string.IsNullOrWhiteSpace(command.ExternalOrderId))
        {
            throw new ArgumentException("ChannelId and ExternalOrderId are required.", nameof(command));
        }

        if (command.Lines.Count is 0 or > MaxOrderLinesPerRequest)
        {
            throw new ArgumentOutOfRangeException(nameof(command), $"Order must contain between 1 and {MaxOrderLinesPerRequest} lines.");
        }

        foreach (var line in command.Lines)
        {
            if (string.IsNullOrWhiteSpace(line.ExternalSku) || line.Quantity <= 0 || line.UnitPrice < 0 ||
                string.IsNullOrWhiteSpace(line.Currency) || line.Currency.Trim().Length != 3)
            {
                throw new ArgumentException("Order line contains invalid SKU, quantity, unit price, or 3-letter currency.", nameof(command));
            }
        }

        var now = timeProvider.GetUtcNow();
        var candidateOrderId = Guid.CreateVersion7();
        var accountId = string.IsNullOrWhiteSpace(command.ChannelAccountId) ? "default" : command.ChannelAccountId.Trim();

        // Idempotent intake keyed on (tenant_id, channel_id, channel_account_id, external_order_id) — never create duplicates.
        await using var tx = await dbRouter.BeginTransactionAsync(command.TenantId, ct).ConfigureAwait(false);

        var orderCurrency = !string.IsNullOrWhiteSpace(command.Currency) && command.Currency.Trim().Length == 3
            ? command.Currency.Trim().ToUpperInvariant()
            : command.Lines[0].Currency.Trim().ToUpperInvariant();
        var totalAmount = command.TotalAmount > 0m
            ? command.TotalAmount
            : command.Lines.Sum(l => l.UnitPrice * l.Quantity);
        var shippingAddressJson = command.ShippingAddress is not null
            ? JsonSerializer.Serialize(command.ShippingAddress)
            : null;

        var insertedId = await tx.Connection.QuerySingleOrDefaultAsync<Guid?>(
            new CommandDefinition(
                """
                INSERT INTO orders (
                    order_id, tenant_id, channel_id, channel_account_id, external_order_id, warehouse_id,
                    status, external_order_number, placed_at, customer_name, customer_email,
                    customer_phone, shipping_address_json, total_amount, currency,
                    financial_status, payment_method, is_cash_on_delivery, customer_note,
                    created_at, updated_at
                )
                VALUES (
                    @OrderId, @TenantId, @ChannelId, @ChannelAccountId, @ExternalOrderId, @WarehouseId,
                    'NEW'::order_status, @ExternalOrderNumber, @PlacedAt, @CustomerName, @CustomerEmail,
                    @CustomerPhone, @ShippingAddressJson::jsonb, @TotalAmount, @Currency,
                    @FinancialStatus, @PaymentMethod, @IsCashOnDelivery, @CustomerNote,
                    @Now, @Now
                )
                ON CONFLICT (tenant_id, channel_id, channel_account_id, external_order_id) DO NOTHING
                RETURNING order_id;
                """,
                new
                {
                    OrderId = candidateOrderId,
                    TenantId = command.TenantId.Value,
                    ChannelId = command.ChannelId.Trim(),
                    ChannelAccountId = accountId,
                    ExternalOrderId = command.ExternalOrderId.Trim(),
                    command.WarehouseId,
                    ExternalOrderNumber = string.IsNullOrWhiteSpace(command.ExternalOrderNumber) ? null : command.ExternalOrderNumber.Trim(),
                    command.PlacedAt,
                    CustomerName = string.IsNullOrWhiteSpace(command.CustomerName) ? null : command.CustomerName.Trim(),
                    CustomerEmail = string.IsNullOrWhiteSpace(command.CustomerEmail) ? null : command.CustomerEmail.Trim(),
                    CustomerPhone = string.IsNullOrWhiteSpace(command.CustomerPhone) ? null : command.CustomerPhone.Trim(),
                    ShippingAddressJson = shippingAddressJson,
                    TotalAmount = totalAmount,
                    Currency = orderCurrency,
                    FinancialStatus = string.IsNullOrWhiteSpace(command.FinancialStatus) ? null : command.FinancialStatus.Trim(),
                    PaymentMethod = string.IsNullOrWhiteSpace(command.PaymentMethod) ? null : command.PaymentMethod.Trim(),
                    command.IsCashOnDelivery,
                    CustomerNote = string.IsNullOrWhiteSpace(command.CustomerNote) ? null : command.CustomerNote.Trim(),
                    Now = now,
                },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        if (insertedId is null)
        {
            var existing = await tx.Connection.QuerySingleAsync<ExistingOrderRow>(
                new CommandDefinition(
                    """
                    SELECT order_id AS OrderId, status::text AS Status, status_reason AS StatusReason
                    FROM orders
                    WHERE tenant_id = @TenantId
                      AND channel_id = @ChannelId
                      AND channel_account_id = @ChannelAccountId
                      AND external_order_id = @ExternalOrderId;
                    """,
                    new
                    {
                        TenantId = command.TenantId.Value,
                        ChannelId = command.ChannelId.Trim(),
                        ChannelAccountId = accountId,
                        ExternalOrderId = command.ExternalOrderId.Trim(),
                    },
                    tx.Transaction,
                    cancellationToken: ct)).ConfigureAwait(false);

            await tx.CommitAsync(ct).ConfigureAwait(false);

            // Single deep entry point (APOSD Ch. 16): reconcile metadata and lifecycle on replay.
            var synced = await SyncExternalLifecycleAsync(
                new SyncExternalOrderLifecycleCommand(
                    command.TenantId,
                    command.ChannelId,
                    command.ExternalOrderId,
                    command.ExternalOrderNumber,
                    command.PlacedAt,
                    command.CustomerName,
                    command.CustomerEmail,
                    command.CustomerPhone,
                    command.ShippingAddress,
                    command.TotalAmount > 0m ? command.TotalAmount : null,
                    command.Currency,
                    command.FinancialStatus,
                    command.PaymentMethod,
                    command.IsCashOnDelivery,
                    command.CustomerNote,
                    command.IsCancelled,
                    command.CancelReason,
                    command.IsFulfilled,
                    command.CarrierCode,
                    command.TrackingNumber,
                    accountId),
                ct).ConfigureAwait(false);

            return new IngestOrderResult(existing.OrderId, synced.Status ?? existing.Status, AlreadyIngested: true, existing.StatusReason);
        }

        var orderId = insertedId.Value;

        // Persist raw external lines before resolving so an order is never dropped even if SKUs are unmapped.
        await tx.Connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO order_lines (line_id, tenant_id, order_id, external_sku, quantity, unit_price, currency)
                SELECT l.line_id, @TenantId, @OrderId, l.external_sku, l.qty, l.unit_price, l.currency
                FROM unnest(@LineIds::uuid[], @ExternalSkus::text[], @Quantities::bigint[], @UnitPrices::numeric[], @Currencies::char(3)[])
                    AS l(line_id, external_sku, qty, unit_price, currency);
                """,
                new
                {
                    TenantId = command.TenantId.Value,
                    OrderId = orderId,
                    LineIds = command.Lines.Select(_ => Guid.CreateVersion7()).ToArray(),
                    ExternalSkus = command.Lines.Select(l => l.ExternalSku.Trim()).ToArray(),
                    Quantities = command.Lines.Select(l => l.Quantity).ToArray(),
                    UnitPrices = command.Lines.Select(l => l.UnitPrice).ToArray(),
                    Currencies = command.Lines.Select(l => l.Currency.ToUpperInvariant()).ToArray(),
                },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);

        // Historical / already-terminal external orders must never reserve live warehouse stock.
        if (command.IsCancelled)
        {
            var reason = string.IsNullOrWhiteSpace(command.CancelReason)
                ? $"Cancelled in {command.ChannelId.Trim()}"
                : $"Cancelled in {command.ChannelId.Trim()}: {command.CancelReason.Trim()}";
            await UpdateOrderStatusAsync(command.TenantId, orderId, "CANCELLED", reason, ct).ConfigureAwait(false);
            return new IngestOrderResult(orderId, "CANCELLED", AlreadyIngested: false, reason);
        }

        if (command.IsFulfilled)
        {
            // Resolve leaf SKUs for display/reporting without reserving live warehouse stock.
            var resolved = await catalogService.ResolveChannelLinesAsync(
                command.TenantId,
                command.ChannelId.Trim(),
                accountId,
                command.Lines.Select(l => new ExternalOrderLineInput(l.ExternalSku.Trim(), l.Quantity)).ToArray(),
                ct).ConfigureAwait(false);

            if (resolved.LeafLines.Count > 0)
            {
                await using var resConn = await dbRouter.OpenConnectionAsync(command.TenantId, ct).ConfigureAwait(false);
                await resConn.ExecuteAsync(
                    new CommandDefinition(
                        """
                        INSERT INTO order_resolved_lines (tenant_id, order_id, sku_id, quantity, picked_qty)
                        SELECT @TenantId, @OrderId, r.sku_id, r.qty, r.qty
                        FROM unnest(@SkuIds::uuid[], @Quantities::bigint[]) AS r(sku_id, qty)
                        ON CONFLICT (tenant_id, order_id, sku_id) DO NOTHING;
                        """,
                        new
                        {
                            TenantId = command.TenantId.Value,
                            OrderId = orderId,
                            SkuIds = resolved.LeafLines.Select(l => l.SkuId).ToArray(),
                            Quantities = resolved.LeafLines.Select(l => l.Quantity).ToArray(),
                        },
                        cancellationToken: ct)).ConfigureAwait(false);
            }

            var carrier = string.IsNullOrWhiteSpace(command.CarrierCode) ? command.ChannelId.Trim() : command.CarrierCode.Trim();
            var tracking = string.IsNullOrWhiteSpace(command.TrackingNumber) ? "FULFILLED-EXTERNALLY" : command.TrackingNumber.Trim();
            await AttachShipmentAsync(command.TenantId, orderId, carrier, tracking, ct).ConfigureAwait(false);
            return new IngestOrderResult(orderId, "SHIPPED", AlreadyIngested: false, null);
        }

        var (status, allocReason) = await AllocateOrderAsync(
            command.TenantId,
            orderId,
            command.ChannelId.Trim(),
            accountId,
            command.WarehouseId,
            command.Lines.Select(l => new ExternalOrderLineInput(l.ExternalSku.Trim(), l.Quantity)).ToArray(),
            replaceExistingResolvedLines: false,
            ct).ConfigureAwait(false);

        return new IngestOrderResult(orderId, status, AlreadyIngested: false, allocReason);
    }

    public async Task<SyncExternalOrderLifecycleResult> SyncExternalLifecycleAsync(
        SyncExternalOrderLifecycleCommand command,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.TenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(command));
        }

        var channelId = command.ChannelId.Trim();
        var accountId = string.IsNullOrWhiteSpace(command.ChannelAccountId) ? "default" : command.ChannelAccountId.Trim();
        var externalOrderId = command.ExternalOrderId.Trim();
        var now = timeProvider.GetUtcNow();
        var shippingAddressJson = command.ShippingAddress is not null
            ? JsonSerializer.Serialize(command.ShippingAddress)
            : null;
        var currency = !string.IsNullOrWhiteSpace(command.Currency) && command.Currency.Trim().Length == 3
            ? command.Currency.Trim().ToUpperInvariant()
            : null;

        ExistingOrderRow? existing;
        await using (var conn = await dbRouter.OpenConnectionAsync(command.TenantId, ct).ConfigureAwait(false))
        {
            existing = await conn.QuerySingleOrDefaultAsync<ExistingOrderRow>(
                new CommandDefinition(
                    """
                    UPDATE orders
                    SET external_order_number = COALESCE(@ExternalOrderNumber, external_order_number),
                        placed_at = COALESCE(@PlacedAt, placed_at),
                        customer_name = COALESCE(@CustomerName, customer_name),
                        customer_email = COALESCE(@CustomerEmail, customer_email),
                        customer_phone = COALESCE(@CustomerPhone, customer_phone),
                        shipping_address_json = COALESCE(@ShippingAddressJson::jsonb, shipping_address_json),
                        total_amount = COALESCE(@TotalAmount, total_amount),
                        currency = COALESCE(@Currency, currency),
                        financial_status = COALESCE(@FinancialStatus, financial_status),
                        payment_method = COALESCE(@PaymentMethod, payment_method),
                        is_cash_on_delivery = COALESCE(@IsCashOnDelivery, is_cash_on_delivery),
                        customer_note = COALESCE(@CustomerNote, customer_note),
                        updated_at = @Now
                    WHERE tenant_id = @TenantId
                      AND channel_id = @ChannelId
                      AND channel_account_id = @ChannelAccountId
                      AND external_order_id = @ExternalOrderId
                    RETURNING order_id AS OrderId, status::text AS Status, status_reason AS StatusReason;
                    """,
                    new
                    {
                        TenantId = command.TenantId.Value,
                        ChannelId = channelId,
                        ChannelAccountId = accountId,
                        ExternalOrderId = externalOrderId,
                        ExternalOrderNumber = string.IsNullOrWhiteSpace(command.ExternalOrderNumber) ? null : command.ExternalOrderNumber.Trim(),
                        command.PlacedAt,
                        CustomerName = string.IsNullOrWhiteSpace(command.CustomerName) ? null : command.CustomerName.Trim(),
                        CustomerEmail = string.IsNullOrWhiteSpace(command.CustomerEmail) ? null : command.CustomerEmail.Trim(),
                        CustomerPhone = string.IsNullOrWhiteSpace(command.CustomerPhone) ? null : command.CustomerPhone.Trim(),
                        ShippingAddressJson = shippingAddressJson,
                        command.TotalAmount,
                        Currency = currency,
                        FinancialStatus = string.IsNullOrWhiteSpace(command.FinancialStatus) ? null : command.FinancialStatus.Trim(),
                        PaymentMethod = string.IsNullOrWhiteSpace(command.PaymentMethod) ? null : command.PaymentMethod.Trim(),
                        command.IsCashOnDelivery,
                        CustomerNote = string.IsNullOrWhiteSpace(command.CustomerNote) ? null : command.CustomerNote.Trim(),
                        Now = now,
                    },
                    cancellationToken: ct)).ConfigureAwait(false);
        }

        if (existing is null)
        {
            return new SyncExternalOrderLifecycleResult(null, null, Found: false);
        }

        if (command.IsCancelled && existing.Status != "CANCELLED")
        {
            await CancelAsync(
                command.TenantId,
                existing.OrderId,
                $"ext-cancel:{channelId}:{externalOrderId}",
                ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(command.CancelReason))
            {
                await UpdateOrderStatusAsync(
                    command.TenantId,
                    existing.OrderId,
                    "CANCELLED",
                    $"Cancelled in {channelId}: {command.CancelReason.Trim()}",
                    ct).ConfigureAwait(false);
            }

            return new SyncExternalOrderLifecycleResult(
                existing.OrderId,
                "CANCELLED",
                Found: true,
                StockReleased: existing.Status == "RESERVED");
        }

        if (command.IsFulfilled && existing.Status is not "CANCELLED" and not "SHIPPED")
        {
            var released = false;
            if (existing.Status == "RESERVED")
            {
                // Release any active reservation when fulfilled externally so SHIPPED orders never hold dangling stock locks.
                await inventoryLedger.ReleaseAsync(
                    new ReleaseReservationCommand(command.TenantId, existing.OrderId, $"ext-fulfill:{channelId}:{externalOrderId}"),
                    ct).ConfigureAwait(false);
                released = true;
            }

            var carrier = string.IsNullOrWhiteSpace(command.CarrierCode) ? channelId : command.CarrierCode.Trim();
            var tracking = string.IsNullOrWhiteSpace(command.TrackingNumber) ? "FULFILLED-EXTERNALLY" : command.TrackingNumber.Trim();
            await AttachShipmentAsync(command.TenantId, existing.OrderId, carrier, tracking, ct).ConfigureAwait(false);

            return new SyncExternalOrderLifecycleResult(
                existing.OrderId,
                "SHIPPED",
                Found: true,
                StockReleased: released,
                MarkedShipped: true);
        }

        return new SyncExternalOrderLifecycleResult(existing.OrderId, existing.Status, Found: true);
    }

    public async Task<RetryAllocationResult?> RetryAllocationAsync(
        TenantId tenantId,
        Guid orderId,
        CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        if (orderId == Guid.Empty)
        {
            throw new ArgumentException("OrderId cannot be empty.", nameof(orderId));
        }

        OrderHeaderRow? order;
        RawOrderLineRow[] rawLines;

        await using (var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false))
        {
            order = await conn.QuerySingleOrDefaultAsync<OrderHeaderRow>(
                new CommandDefinition(
                    """
                    SELECT order_id AS OrderId, channel_id AS ChannelId, channel_account_id AS ChannelAccountId,
                           external_order_id AS ExternalOrderId,
                           warehouse_id AS WarehouseId, status::text AS Status, status_reason AS StatusReason,
                           carrier_code AS CarrierCode, tracking_number AS TrackingNumber, created_at AS CreatedAt
                    FROM orders
                    WHERE tenant_id = @TenantId AND order_id = @OrderId;
                    """,
                    new { TenantId = tenantId.Value, OrderId = orderId },
                    cancellationToken: ct)).ConfigureAwait(false);

            if (order is null)
            {
                return null;
            }

            if (order.Status is "RESERVED" or "PACKED" or "SHIPPED")
            {
                return new RetryAllocationResult(orderId, order.Status, AlreadyAllocated: true, order.StatusReason);
            }

            if (order.Status == "CANCELLED")
            {
                return new RetryAllocationResult(orderId, "CANCELLED", AlreadyAllocated: false, "Cancelled orders cannot be allocated.");
            }

            rawLines = (await conn.QueryAsync<RawOrderLineRow>(
                new CommandDefinition(
                    """
                    SELECT external_sku AS ExternalSku, quantity AS Quantity
                    FROM order_lines
                    WHERE tenant_id = @TenantId AND order_id = @OrderId;
                    """,
                    new { TenantId = tenantId.Value, OrderId = orderId },
                    cancellationToken: ct)).ConfigureAwait(false)).ToArray();
        }

        var (status, reason) = await AllocateOrderAsync(
            tenantId,
            orderId,
            order.ChannelId,
            order.ChannelAccountId,
            order.WarehouseId,
            rawLines.Select(l => new ExternalOrderLineInput(l.ExternalSku, l.Quantity)).ToArray(),
            replaceExistingResolvedLines: true,
            ct).ConfigureAwait(false);

        return new RetryAllocationResult(orderId, status, AlreadyAllocated: false, reason);
    }

    private async Task<(string Status, string? StatusReason)> AllocateOrderAsync(
        TenantId tenantId,
        Guid orderId,
        string channelId,
        string channelAccountId,
        Guid warehouseId,
        IReadOnlyList<ExternalOrderLineInput> externalLines,
        bool replaceExistingResolvedLines,
        CancellationToken ct)
    {
        var resolution = await catalogService.ResolveChannelLinesAsync(tenantId, channelId, channelAccountId, externalLines, ct).ConfigureAwait(false);

        if (resolution.HasUnmapped)
        {
            var reason = $"Unmapped external SKUs: {string.Join(", ", resolution.UnmappedExternalSkus)}";
            await UpdateOrderStatusAsync(tenantId, orderId, "UNMAPPED", reason, ct).ConfigureAwait(false);
            return ("UNMAPPED", reason);
        }

        if (replaceExistingResolvedLines)
        {
            await ReplaceResolvedLinesAsync(tenantId, orderId, resolution.LeafLines, ct).ConfigureAwait(false);
        }
        else
        {
            await PersistResolvedLinesAsync(tenantId, orderId, resolution.LeafLines, ct).ConfigureAwait(false);
        }

        var reserveResult = await inventoryLedger.ReserveAsync(
            new ReserveInventoryCommand(
                tenantId,
                orderId,
                warehouseId,
                IdempotencyKey: $"order-reserve:{orderId}",
                Lines: resolution.LeafLines.Select(l => new ReserveLineItem(l.SkuId, l.Quantity)).ToArray()),
            ct).ConfigureAwait(false);

        if (!reserveResult.Succeeded)
        {
            await UpdateOrderStatusAsync(tenantId, orderId, "BACKORDERED", reserveResult.FailureReason, ct).ConfigureAwait(false);
            return ("BACKORDERED", reserveResult.FailureReason);
        }

        await UpdateOrderStatusAsync(tenantId, orderId, "RESERVED", null, ct).ConfigureAwait(false);
        return ("RESERVED", null);
    }

    public async Task<CommitOrderPickResult> CommitPickLineAsync(CommitOrderPickCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var order = await GetOrderAsync(command.TenantId, command.OrderId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Order {command.OrderId} was not found.");

        var pickResult = await inventoryLedger.CommitPickAsync(
            new CommitPickCommand(
                command.TenantId,
                command.OrderId,
                order.WarehouseId,
                command.BinId,
                command.SkuId,
                command.Quantity,
                command.IdempotencyKey,
                command.UseFefo),
            ct).ConfigureAwait(false);

        // Crash-recovery invariant (DDIA Ch. 7): even if InventoryLedger returned AlreadyCommitted
        // (e.g. process crashed after TX 1 before TX 2), attempt to claim order_pick_commits so
        // picked_qty and PACKED status self-heal exactly once on retry.
        var now = timeProvider.GetUtcNow();
        await using var tx = await dbRouter.BeginTransactionAsync(command.TenantId, ct).ConfigureAwait(false);

        var claimed = await tx.Connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO order_pick_commits (tenant_id, idempotency_key, order_id, sku_id, quantity, committed_at)
                VALUES (@TenantId, @IdempotencyKey, @OrderId, @SkuId, @Qty, @Now)
                ON CONFLICT (tenant_id, idempotency_key) DO NOTHING;
                """,
                new
                {
                    TenantId = command.TenantId.Value,
                    command.IdempotencyKey,
                    command.OrderId,
                    command.SkuId,
                    Qty = command.Quantity,
                    Now = now,
                },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        if (claimed == 0)
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new CommitOrderPickResult(AlreadyCommitted: true, order.Status);
        }

        await tx.Connection.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE order_resolved_lines
                SET picked_qty = picked_qty + @Qty
                WHERE tenant_id = @TenantId AND order_id = @OrderId AND sku_id = @SkuId;
                """,
                new { TenantId = command.TenantId.Value, command.OrderId, command.SkuId, Qty = command.Quantity },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        var unpickedRemaining = await tx.Connection.QuerySingleAsync<int>(
            new CommandDefinition(
                """
                SELECT COUNT(*)
                FROM order_resolved_lines
                WHERE tenant_id = @TenantId AND order_id = @OrderId AND picked_qty < quantity;
                """,
                new { TenantId = command.TenantId.Value, command.OrderId },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        var nextStatus = unpickedRemaining == 0 ? "PACKED" : order.Status;
        if (unpickedRemaining == 0)
        {
            await tx.Connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    UPDATE orders
                    SET status = 'PACKED'::order_status, updated_at = @Now
                    WHERE tenant_id = @TenantId AND order_id = @OrderId;
                    """,
                    new { TenantId = command.TenantId.Value, command.OrderId, Now = now },
                    tx.Transaction,
                    cancellationToken: ct)).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new CommitOrderPickResult(AlreadyCommitted: pickResult.AlreadyCommitted, nextStatus);
    }

    public async Task CancelAsync(TenantId tenantId, Guid orderId, string idempotencyKey, CancellationToken ct = default)
    {
        await inventoryLedger.ReleaseAsync(
            new ReleaseReservationCommand(tenantId, orderId, idempotencyKey),
            ct).ConfigureAwait(false);

        await UpdateOrderStatusAsync(tenantId, orderId, "CANCELLED", "Cancelled", ct).ConfigureAwait(false);
    }

    public async Task AttachShipmentAsync(
        TenantId tenantId,
        Guid orderId,
        string carrierCode,
        string trackingNumber,
        CancellationToken ct = default)
    {
        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        await conn.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE orders
                SET carrier_code = @CarrierCode,
                    tracking_number = @TrackingNumber,
                    status = 'SHIPPED'::order_status,
                    status_reason = NULL,
                    updated_at = @Now
                WHERE tenant_id = @TenantId AND order_id = @OrderId;
                """,
                new
                {
                    TenantId = tenantId.Value,
                    OrderId = orderId,
                    CarrierCode = carrierCode.Trim(),
                    TrackingNumber = trackingNumber.Trim(),
                    Now = timeProvider.GetUtcNow(),
                },
                cancellationToken: ct)).ConfigureAwait(false);
    }

    public async Task<OrderDetailDto?> GetOrderAsync(TenantId tenantId, Guid orderId, CancellationToken ct = default)
    {
        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        var order = await conn.QuerySingleOrDefaultAsync<OrderHeaderRow>(
            new CommandDefinition(
                """
                SELECT order_id AS OrderId, channel_id AS ChannelId, channel_account_id AS ChannelAccountId,
                       external_order_id AS ExternalOrderId,
                       warehouse_id AS WarehouseId, status::text AS Status, status_reason AS StatusReason,
                       carrier_code AS CarrierCode, tracking_number AS TrackingNumber, created_at AS CreatedAt,
                       external_order_number AS ExternalOrderNumber, placed_at AS PlacedAt,
                       customer_name AS CustomerName, customer_email AS CustomerEmail, customer_phone AS CustomerPhone,
                       shipping_address_json::text AS ShippingAddressJson, total_amount AS TotalAmount,
                       currency AS Currency, financial_status AS FinancialStatus, payment_method AS PaymentMethod,
                       is_cash_on_delivery AS IsCashOnDelivery, customer_note AS CustomerNote
                FROM orders
                WHERE tenant_id = @TenantId AND order_id = @OrderId;
                """,
                new { TenantId = tenantId.Value, OrderId = orderId },
                cancellationToken: ct)).ConfigureAwait(false);

        if (order is null)
        {
            return null;
        }

        var rawLines = (await conn.QueryAsync<ResolvedLineRow>(
            new CommandDefinition(
                """
                SELECT sku_id AS SkuId, quantity AS Quantity, picked_qty AS PickedQty
                FROM order_resolved_lines
                WHERE tenant_id = @TenantId AND order_id = @OrderId
                ORDER BY sku_id ASC;
                """,
                new { TenantId = tenantId.Value, OrderId = orderId },
                cancellationToken: ct)).ConfigureAwait(false)).ToArray();

        var skuLookup = rawLines.Length > 0
            ? await catalogService.GetSkusByIdsAsync(tenantId, rawLines.Select(l => l.SkuId).ToArray(), ct).ConfigureAwait(false)
            : new Dictionary<Guid, SkuDto>();

        var lines = rawLines
            .Select(l =>
            {
                skuLookup.TryGetValue(l.SkuId, out var sku);
                return new OrderResolvedLineDto(l.SkuId, l.Quantity, l.PickedQty, sku?.SkuCode, sku?.Name);
            })
            .ToArray();

        var shippingAddress = string.IsNullOrWhiteSpace(order.ShippingAddressJson)
            ? null
            : JsonSerializer.Deserialize<OrderShippingAddressDto>(order.ShippingAddressJson);

        return new OrderDetailDto(
            order.OrderId,
            order.ChannelId,
            order.ExternalOrderId,
            order.WarehouseId,
            order.Status,
            order.StatusReason,
            order.CarrierCode,
            order.TrackingNumber,
            new DateTimeOffset(DateTime.SpecifyKind(order.CreatedAt, DateTimeKind.Utc)),
            lines,
            order.ExternalOrderNumber,
            order.PlacedAt is { } p ? new DateTimeOffset(DateTime.SpecifyKind(p, DateTimeKind.Utc)) : null,
            order.CustomerName,
            order.CustomerEmail,
            order.CustomerPhone,
            shippingAddress,
            order.TotalAmount,
            order.Currency.Trim(),
            order.FinancialStatus,
            order.PaymentMethod,
            order.IsCashOnDelivery,
            order.CustomerNote,
            order.ChannelAccountId,
            ComputeAllowedActions(order.Status));
    }

    private static IReadOnlyList<OperationalAffordance> ComputeAllowedActions(string status) => status switch
    {
        "UNMAPPED" =>
        [
            new("map_sku_listings", "Map unmapped external SKUs in Catalog, then retry allocation."),
            new("retry_allocation", "Re-run SKU resolution and stock reservation once mappings exist."),
            new("cancel_order", "Cancel this order."),
        ],
        "BACKORDERED" =>
        [
            new("receive_or_adjust_stock", "Replenish warehouse stock for missing SKUs, then retry allocation."),
            new("retry_allocation", "Attempt stock reservation again."),
            new("cancel_order", "Cancel this order."),
        ],
        "RESERVED" =>
        [
            new("commit_pick", "Pick and scan resolved SKU lines to pack this order."),
            new("create_shipment", "Generate a carrier shipping label for this order."),
            new("cancel_order", "Cancel this order and release reserved stock."),
        ],
        "PACKED" =>
        [
            new("create_shipment", "Generate a carrier shipping label for this packed order."),
            new("attach_shipment", "Attach an externally created tracking number."),
        ],
        "NEW" =>
        [
            new("retry_allocation", "Resolve SKUs and reserve stock for this order."),
            new("cancel_order", "Cancel this order."),
        ],
        _ => [],
    };

    public async Task<IReadOnlyList<OrderSummaryDto>> ListOrdersAsync(
        TenantId tenantId,
        string? statusFilter = null,
        CancellationToken ct = default)
    {
        string? normalizedFilter = null;
        if (!string.IsNullOrWhiteSpace(statusFilter))
        {
            normalizedFilter = statusFilter.Trim().ToUpperInvariant();
            if (!AllowedOrderStatuses.Contains(normalizedFilter))
            {
                throw new ArgumentException($"Unsupported order status filter '{statusFilter}'.", nameof(statusFilter));
            }
        }

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<OrderSummaryRow>(
            new CommandDefinition(
                """
                SELECT order_id AS OrderId, channel_id AS ChannelId, channel_account_id AS ChannelAccountId,
                       external_order_id AS ExternalOrderId,
                       warehouse_id AS WarehouseId, status::text AS Status, status_reason AS StatusReason,
                       tracking_number AS TrackingNumber, created_at AS CreatedAt,
                       external_order_number AS ExternalOrderNumber, placed_at AS PlacedAt,
                       customer_name AS CustomerName, total_amount AS TotalAmount,
                       currency AS Currency, financial_status AS FinancialStatus,
                       is_cash_on_delivery AS IsCashOnDelivery
                FROM orders
                WHERE tenant_id = @TenantId
                  AND (@StatusFilter IS NULL OR status::text = @StatusFilter)
                ORDER BY COALESCE(placed_at, created_at) DESC
                LIMIT 200;
                """,
                new
                {
                    TenantId = tenantId.Value,
                    StatusFilter = normalizedFilter,
                },
                cancellationToken: ct)).ConfigureAwait(false);

        return rows.Select(r => new OrderSummaryDto(
            r.OrderId,
            r.ChannelId,
            r.ExternalOrderId,
            r.WarehouseId,
            r.Status,
            r.StatusReason,
            r.TrackingNumber,
            new DateTimeOffset(DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc)),
            r.ExternalOrderNumber,
            r.PlacedAt is { } p ? new DateTimeOffset(DateTime.SpecifyKind(p, DateTimeKind.Utc)) : null,
            r.CustomerName,
            r.TotalAmount,
            r.Currency.Trim(),
            r.FinancialStatus,
            r.IsCashOnDelivery,
            r.ChannelAccountId)).ToArray();
    }

    public async Task<BatchPickListDto> GenerateBatchPickListAsync(
        TenantId tenantId,
        IReadOnlyList<Guid> orderIds,
        CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        ArgumentNullException.ThrowIfNull(orderIds);
        var distinctIds = orderIds.Distinct().ToArray();
        if (distinctIds.Length == 0)
        {
            return new BatchPickListDto([], []);
        }

        if (distinctIds.Length > MaxBulkOrderIds)
        {
            throw new ArgumentOutOfRangeException(nameof(orderIds), $"At most {MaxBulkOrderIds} orders may be batched at once.");
        }

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        var items = (await conn.QueryAsync<BatchPickItemDto>(
            new CommandDefinition(
                """
                SELECT rl.sku_id AS SkuId,
                       SUM(rl.quantity - rl.picked_qty)::bigint AS TotalRemainingQty,
                       COUNT(DISTINCT rl.order_id)::int AS OrderCount
                FROM order_resolved_lines rl
                INNER JOIN orders o
                    ON o.tenant_id = rl.tenant_id AND o.order_id = rl.order_id
                WHERE rl.tenant_id = @TenantId
                  AND rl.order_id = ANY(@OrderIds)
                  AND o.status = 'RESERVED'::order_status
                  AND rl.picked_qty < rl.quantity
                GROUP BY rl.sku_id
                ORDER BY rl.sku_id ASC;
                """,
                new { TenantId = tenantId.Value, OrderIds = distinctIds },
                cancellationToken: ct)).ConfigureAwait(false)).ToArray();

        return new BatchPickListDto(distinctIds, items);
    }

    public async Task<int> BulkUpdateStatusAsync(
        TenantId tenantId,
        IReadOnlyList<Guid> orderIds,
        string targetStatus,
        CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        ArgumentNullException.ThrowIfNull(orderIds);
        var normalizedStatus = (targetStatus ?? string.Empty).Trim().ToUpperInvariant();
        if (!AllowedOrderStatuses.Contains(normalizedStatus))
        {
            throw new ArgumentException($"Unsupported target order status '{targetStatus}'.", nameof(targetStatus));
        }

        // Prevent silent inventory/ledger drift: RESERVED, PACKED, and SHIPPED must go through
        // ReserveAsync / CommitPickLineAsync / AttachShipmentAsync, never raw status overwrites.
        if (normalizedStatus is "RESERVED" or "PACKED" or "SHIPPED")
        {
            throw new ArgumentException(
                $"Status '{normalizedStatus}' cannot be set via bulk update because it requires ledger/fulfillment operations.",
                nameof(targetStatus));
        }

        var distinctIds = orderIds.Distinct().ToArray();
        if (distinctIds.Length == 0)
        {
            return 0;
        }

        if (distinctIds.Length > MaxBulkOrderIds)
        {
            throw new ArgumentOutOfRangeException(nameof(orderIds), $"At most {MaxBulkOrderIds} orders may be updated at once.");
        }

        if (normalizedStatus == "CANCELLED")
        {
            var cancelled = 0;
            foreach (var id in distinctIds)
            {
                await CancelAsync(tenantId, id, $"bulk-cancel:{id}", ct).ConfigureAwait(false);
                cancelled++;
            }

            return cancelled;
        }

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        return await conn.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE orders
                SET status = @Status::order_status,
                    updated_at = @Now
                WHERE tenant_id = @TenantId
                  AND order_id = ANY(@OrderIds);
                """,
                new
                {
                    TenantId = tenantId.Value,
                    OrderIds = distinctIds,
                    Status = normalizedStatus,
                    Now = timeProvider.GetUtcNow(),
                },
                cancellationToken: ct)).ConfigureAwait(false);
    }

    private async Task PersistResolvedLinesAsync(
        TenantId tenantId,
        Guid orderId,
        IReadOnlyList<ResolvedLeafLine> leafLines,
        CancellationToken ct)
    {
        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        await conn.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO order_resolved_lines (tenant_id, order_id, sku_id, quantity, picked_qty)
                SELECT @TenantId, @OrderId, l.sku_id, l.qty, 0
                FROM unnest(@SkuIds::uuid[], @Quantities::bigint[]) AS l(sku_id, qty)
                ON CONFLICT (tenant_id, order_id, sku_id) DO NOTHING;
                """,
                new
                {
                    TenantId = tenantId.Value,
                    OrderId = orderId,
                    SkuIds = leafLines.Select(l => l.SkuId).ToArray(),
                    Quantities = leafLines.Select(l => l.Quantity).ToArray(),
                },
                cancellationToken: ct)).ConfigureAwait(false);
    }

    private async Task ReplaceResolvedLinesAsync(
        TenantId tenantId,
        Guid orderId,
        IReadOnlyList<ResolvedLeafLine> leafLines,
        CancellationToken ct)
    {
        await using var tx = await dbRouter.BeginTransactionAsync(tenantId, ct).ConfigureAwait(false);
        await tx.Connection.ExecuteAsync(
            new CommandDefinition(
                """
                DELETE FROM order_resolved_lines
                WHERE tenant_id = @TenantId AND order_id = @OrderId;

                INSERT INTO order_resolved_lines (tenant_id, order_id, sku_id, quantity, picked_qty)
                SELECT @TenantId, @OrderId, l.sku_id, l.qty, 0
                FROM unnest(@SkuIds::uuid[], @Quantities::bigint[]) AS l(sku_id, qty);
                """,
                new
                {
                    TenantId = tenantId.Value,
                    OrderId = orderId,
                    SkuIds = leafLines.Select(l => l.SkuId).ToArray(),
                    Quantities = leafLines.Select(l => l.Quantity).ToArray(),
                },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    private async Task UpdateOrderStatusAsync(
        TenantId tenantId,
        Guid orderId,
        string status,
        string? reason,
        CancellationToken ct)
    {
        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        await conn.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE orders
                SET status = @Status::order_status,
                    status_reason = @Reason,
                    updated_at = @Now
                WHERE tenant_id = @TenantId AND order_id = @OrderId;
                """,
                new
                {
                    TenantId = tenantId.Value,
                    OrderId = orderId,
                    Status = status,
                    Reason = reason,
                    Now = timeProvider.GetUtcNow(),
                },
                cancellationToken: ct)).ConfigureAwait(false);
    }

    private sealed record ExistingOrderRow(Guid OrderId, string Status, string? StatusReason);

    private sealed record RawOrderLineRow(string ExternalSku, long Quantity);

    private sealed record ResolvedLineRow(Guid SkuId, long Quantity, long PickedQty);

    private sealed class OrderHeaderRow
    {
        public Guid OrderId { get; set; }
        public string ChannelId { get; set; } = string.Empty;
        public string ChannelAccountId { get; set; } = "default";
        public string ExternalOrderId { get; set; } = string.Empty;
        public Guid WarehouseId { get; set; }
        public string Status { get; set; } = string.Empty;
        public string? StatusReason { get; set; }
        public string? CarrierCode { get; set; }
        public string? TrackingNumber { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? ExternalOrderNumber { get; set; }
        public DateTime? PlacedAt { get; set; }
        public string? CustomerName { get; set; }
        public string? CustomerEmail { get; set; }
        public string? CustomerPhone { get; set; }
        public string? ShippingAddressJson { get; set; }
        public decimal TotalAmount { get; set; }
        public string Currency { get; set; } = "USD";
        public string? FinancialStatus { get; set; }
        public string? PaymentMethod { get; set; }
        public bool IsCashOnDelivery { get; set; }
        public string? CustomerNote { get; set; }
    }

    private sealed class OrderSummaryRow
    {
        public Guid OrderId { get; set; }
        public string ChannelId { get; set; } = string.Empty;
        public string ChannelAccountId { get; set; } = "default";
        public string ExternalOrderId { get; set; } = string.Empty;
        public Guid WarehouseId { get; set; }
        public string Status { get; set; } = string.Empty;
        public string? StatusReason { get; set; }
        public string? TrackingNumber { get; set; }
        public DateTime CreatedAt { get; set; }
        public string? ExternalOrderNumber { get; set; }
        public DateTime? PlacedAt { get; set; }
        public string? CustomerName { get; set; }
        public decimal TotalAmount { get; set; }
        public string Currency { get; set; } = "USD";
        public string? FinancialStatus { get; set; }
        public bool IsCashOnDelivery { get; set; }
    }
}
