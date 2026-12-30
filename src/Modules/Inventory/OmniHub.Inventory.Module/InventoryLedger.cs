using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using OmniHub.Inventory.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;

namespace OmniHub.Inventory.Module;

internal sealed record StockChangedEventPayload(
    Guid TenantId,
    Guid WarehouseId,
    Guid SkuId,
    long OnHandQty,
    long ReservedQty,
    long AvailableQty,
    long Version,
    string MovementType);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(StockChangedEventPayload))]
internal sealed partial class InventoryJsonContext : JsonSerializerContext;

internal sealed class InventoryLedger(
    ITenantDbRouter dbRouter,
    TimeProvider timeProvider,
    IOperationContext operationContext) : IInventoryLedger
{
    private static readonly TimeSpan IdempotencyTtl = TimeSpan.FromDays(30);

    public async Task ReceiveAsync(ReceiveInventoryCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ValidateTenantAndKey(command.TenantId, command.IdempotencyKey);

        if (command.Quantity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(command), "Receive quantity must be positive.");
        }

        if (command.UnitCost < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(command), "Unit cost cannot be negative.");
        }

        if (string.IsNullOrWhiteSpace(command.Currency) || command.Currency.Length != 3)
        {
            throw new ArgumentException("Currency must be a 3-letter ISO code.", nameof(command));
        }

        var now = timeProvider.GetUtcNow();
        await using var tx = await dbRouter.BeginTransactionAsync(command.TenantId, ct).ConfigureAwait(false);

        if (!await TryClaimIdempotencyKeyAsync(tx, command.TenantId, "RECEIVE", command.IdempotencyKey, now, ct).ConfigureAwait(false))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return;
        }

        var balance = await tx.Connection.QuerySingleAsync<BalanceRow>(
            new CommandDefinition(
                """
                INSERT INTO inventory_balances (tenant_id, warehouse_id, sku_id, on_hand_qty, reserved_qty, version, updated_at)
                VALUES (@TenantId, @WarehouseId, @SkuId, @Qty, 0, 1, @Now)
                ON CONFLICT (tenant_id, warehouse_id, sku_id)
                DO UPDATE SET
                    on_hand_qty = inventory_balances.on_hand_qty + @Qty,
                    version = inventory_balances.version + 1,
                    updated_at = @Now
                RETURNING warehouse_id AS WarehouseId, sku_id AS SkuId, on_hand_qty AS OnHandQty,
                          reserved_qty AS ReservedQty, available_qty AS AvailableQty, version AS Version;
                """,
                new
                {
                    TenantId = command.TenantId.Value,
                    command.WarehouseId,
                    command.SkuId,
                    Qty = command.Quantity,
                    Now = now,
                },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        var layerId = Guid.CreateVersion7();
        var ledgerId = Guid.CreateVersion7();

        await tx.Connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO inventory_cost_layers (
                    layer_id, tenant_id, warehouse_id, bin_id, sku_id, batch_number, expiry_date,
                    received_at, initial_qty, remaining_qty, unit_cost, currency, po_id, created_at
                )
                VALUES (
                    @LayerId, @TenantId, @WarehouseId, @BinId, @SkuId, @BatchNumber, @ExpiryDate,
                    @Now, @Qty, @Qty, @UnitCost, @Currency, @PurchaseOrderId, @Now
                );

                INSERT INTO inventory_ledger (
                    ledger_id, tenant_id, warehouse_id, bin_id, sku_id, layer_id, movement_type,
                    on_hand_delta, reserved_delta, unit_cost, currency, reference_type, reference_id,
                    idempotency_key, created_at,
                    actor_type, actor_id, on_behalf_of_user_id, correlation_id, reason_ref
                )
                VALUES (
                    @LedgerId, @TenantId, @WarehouseId, @BinId, @SkuId, @LayerId, 'RECEIVE'::inventory_movement_type,
                    @Qty, 0, @UnitCost, @Currency, 'RECEIPT', @ReferenceId,
                    @IdempotencyKey, @Now,
                    @ActorType, @ActorId, @OnBehalfOfUserId, @CorrelationId, @ReasonRef
                );
                """,
                new
                {
                    LayerId = layerId,
                    LedgerId = ledgerId,
                    TenantId = command.TenantId.Value,
                    command.WarehouseId,
                    command.BinId,
                    command.SkuId,
                    command.BatchNumber,
                    ExpiryDate = command.ExpiryDate?.ToDateTime(TimeOnly.MinValue),
                    Qty = command.Quantity,
                    command.UnitCost,
                    Currency = command.Currency.ToUpperInvariant(),
                    command.PurchaseOrderId,
                    ReferenceId = command.PurchaseOrderId ?? layerId,
                    command.IdempotencyKey,
                    Now = now,
                    ActorType = ActorTypeToken,
                    ActorId,
                    OnBehalfOfUserId,
                    CorrelationId,
                    ReasonRef = NormalizeReasonRef(),
                },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        await InsertStockChangedOutboxAsync(tx, command.TenantId, balance, "RECEIVE", now, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<ReservationResult> ReserveAsync(ReserveInventoryCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ValidateTenantAndKey(command.TenantId, command.IdempotencyKey);

        if (command.Lines.Count == 0)
        {
            throw new ArgumentException("At least one reservation line is required.", nameof(command));
        }

        // Collapse duplicate SKUs and sort deterministically by SkuId ASC to uphold the global lock hierarchy.
        var sortedLines = command.Lines
            .GroupBy(l => l.SkuId)
            .Select(g => new ReserveLineItem(g.Key, g.Sum(x => x.Quantity)))
            .OrderBy(l => l.SkuId)
            .ToArray();

        if (sortedLines.Any(l => l.Quantity <= 0))
        {
            throw new ArgumentOutOfRangeException(nameof(command), "All reservation line quantities must be positive.");
        }

        var now = timeProvider.GetUtcNow();
        await using var tx = await dbRouter.BeginTransactionAsync(command.TenantId, ct).ConfigureAwait(false);

        if (!await TryClaimIdempotencyKeyAsync(tx, command.TenantId, "RESERVE", command.IdempotencyKey, now, ct).ConfigureAwait(false))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new ReservationResult(true);
        }

        var skuIds = sortedLines.Select(l => l.SkuId).ToArray();

        // Global lock hierarchy Step 2: lock inventory_balances in (warehouse_id ASC, sku_id ASC) order.
        var lockedBalances = (await tx.Connection.QueryAsync<BalanceRow>(
            new CommandDefinition(
                """
                SELECT warehouse_id AS WarehouseId, sku_id AS SkuId, on_hand_qty AS OnHandQty,
                       reserved_qty AS ReservedQty, available_qty AS AvailableQty, version AS Version
                FROM inventory_balances
                WHERE tenant_id = @TenantId
                  AND warehouse_id = @WarehouseId
                  AND sku_id = ANY(@SkuIds)
                ORDER BY warehouse_id ASC, sku_id ASC
                FOR UPDATE;
                """,
                new { TenantId = command.TenantId.Value, command.WarehouseId, SkuIds = skuIds },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false)).ToDictionary(b => b.SkuId);

        foreach (var line in sortedLines)
        {
            if (!lockedBalances.TryGetValue(line.SkuId, out var current) || current.AvailableQty < line.Quantity)
            {
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                return new ReservationResult(false, $"Insufficient available stock for SKU {line.SkuId}.");
            }
        }

        var quantities = sortedLines.Select(l => l.Quantity).ToArray();
        var ledgerIds = sortedLines.Select(_ => Guid.CreateVersion7()).ToArray();

        var updatedBalances = (await tx.Connection.QueryAsync<BalanceRow>(
            new CommandDefinition(
                """
                WITH req AS (
                    SELECT sku_id, qty, ledger_id
                    FROM unnest(@SkuIds::uuid[], @Quantities::bigint[], @LedgerIds::uuid[])
                        AS t(sku_id, qty, ledger_id)
                ),
                upd_bal AS (
                    UPDATE inventory_balances b
                    SET reserved_qty = b.reserved_qty + req.qty,
                        version = b.version + 1,
                        updated_at = @Now
                    FROM req
                    WHERE b.tenant_id = @TenantId
                      AND b.warehouse_id = @WarehouseId
                      AND b.sku_id = req.sku_id
                    RETURNING b.warehouse_id, b.sku_id, b.on_hand_qty, b.reserved_qty, b.available_qty, b.version
                ),
                ins_res AS (
                    INSERT INTO inventory_reservations (
                        tenant_id, order_id, warehouse_id, sku_id, reserved_qty, fulfilled_qty, status, created_at, updated_at
                    )
                    SELECT @TenantId, @OrderId, @WarehouseId, req.sku_id, req.qty, 0, 'ACTIVE'::reservation_status, @Now, @Now
                    FROM req
                ),
                ins_led AS (
                    INSERT INTO inventory_ledger (
                        ledger_id, tenant_id, warehouse_id, bin_id, sku_id, layer_id, movement_type,
                        on_hand_delta, reserved_delta, unit_cost, currency, reference_type, reference_id,
                        idempotency_key, created_at,
                        actor_type, actor_id, on_behalf_of_user_id, correlation_id, reason_ref
                    )
                    SELECT req.ledger_id, @TenantId, @WarehouseId, NULL, req.sku_id, NULL, 'RESERVE'::inventory_movement_type,
                           0, req.qty, NULL, NULL, 'ORDER', @OrderId, @IdempotencyKey, @Now,
                           @ActorType, @ActorId, @OnBehalfOfUserId, @CorrelationId, @ReasonRef
                    FROM req
                )
                SELECT warehouse_id AS WarehouseId, sku_id AS SkuId, on_hand_qty AS OnHandQty,
                       reserved_qty AS ReservedQty, available_qty AS AvailableQty, version AS Version
                FROM upd_bal;
                """,
                new
                {
                    TenantId = command.TenantId.Value,
                    command.OrderId,
                    command.WarehouseId,
                    SkuIds = skuIds,
                    Quantities = quantities,
                    LedgerIds = ledgerIds,
                    command.IdempotencyKey,
                    Now = now,
                    ActorType = ActorTypeToken,
                    ActorId,
                    OnBehalfOfUserId,
                    CorrelationId,
                    ReasonRef = NormalizeReasonRef(),
                },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false)).ToArray();

        await InsertStockChangedOutboxBatchAsync(tx, command.TenantId, updatedBalances, "RESERVE", now, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new ReservationResult(true);
    }

    public async Task<ReleaseResult> ReleaseAsync(ReleaseReservationCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ValidateTenantAndKey(command.TenantId, command.IdempotencyKey);

        var now = timeProvider.GetUtcNow();
        await using var tx = await dbRouter.BeginTransactionAsync(command.TenantId, ct).ConfigureAwait(false);

        if (!await TryClaimIdempotencyKeyAsync(tx, command.TenantId, "RELEASE", command.IdempotencyKey, now, ct).ConfigureAwait(false))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new ReleaseResult(AlreadyReleased: true);
        }

        // Identify candidate balance keys first (non-locking) so we lock inventory_balances BEFORE inventory_reservations.
        var targetKeys = (await tx.Connection.QueryAsync<BalanceKeyRow>(
            new CommandDefinition(
                """
                SELECT warehouse_id AS WarehouseId, sku_id AS SkuId
                FROM inventory_reservations
                WHERE tenant_id = @TenantId
                  AND order_id = @OrderId
                  AND status = 'ACTIVE'::reservation_status
                ORDER BY warehouse_id ASC, sku_id ASC;
                """,
                new { TenantId = command.TenantId.Value, command.OrderId },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false)).ToArray();

        if (targetKeys.Length == 0)
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new ReleaseResult(AlreadyReleased: true);
        }

        // Global lock hierarchy Step 2: lock parent inventory_balances in (warehouse_id ASC, sku_id ASC) order.
        await tx.Connection.ExecuteAsync(
            new CommandDefinition(
                """
                SELECT 1
                FROM inventory_balances b
                INNER JOIN unnest(@WarehouseIds::uuid[], @SkuIds::uuid[]) AS k(warehouse_id, sku_id)
                    ON b.warehouse_id = k.warehouse_id AND b.sku_id = k.sku_id
                WHERE b.tenant_id = @TenantId
                ORDER BY b.warehouse_id ASC, b.sku_id ASC
                FOR UPDATE;
                """,
                new
                {
                    TenantId = command.TenantId.Value,
                    WarehouseIds = targetKeys.Select(k => k.WarehouseId).ToArray(),
                    SkuIds = targetKeys.Select(k => k.SkuId).ToArray(),
                },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        // Global lock hierarchy Step 3: lock active reservations and compute remaining unfulfilled quantity.
        var activeReservations = (await tx.Connection.QueryAsync<ActiveReservationRow>(
            new CommandDefinition(
                """
                SELECT warehouse_id AS WarehouseId, sku_id AS SkuId,
                       (reserved_qty - fulfilled_qty) AS UnfulfilledQty
                FROM inventory_reservations
                WHERE tenant_id = @TenantId
                  AND order_id = @OrderId
                  AND status = 'ACTIVE'::reservation_status
                ORDER BY warehouse_id ASC, sku_id ASC
                FOR UPDATE;
                """,
                new { TenantId = command.TenantId.Value, command.OrderId },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false)).ToArray();

        if (activeReservations.Length == 0)
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new ReleaseResult(AlreadyReleased: true);
        }

        var warehouseIds = activeReservations.Select(r => r.WarehouseId).ToArray();
        var skuIds = activeReservations.Select(r => r.SkuId).ToArray();
        var releaseQtys = activeReservations.Select(r => r.UnfulfilledQty).ToArray();
        var ledgerIds = activeReservations.Select(_ => Guid.CreateVersion7()).ToArray();

        var updatedBalances = (await tx.Connection.QueryAsync<BalanceRow>(
            new CommandDefinition(
                """
                WITH rel AS (
                    SELECT warehouse_id, sku_id, qty, ledger_id
                    FROM unnest(@WarehouseIds::uuid[], @SkuIds::uuid[], @ReleaseQtys::bigint[], @LedgerIds::uuid[])
                        AS t(warehouse_id, sku_id, qty, ledger_id)
                ),
                upd_res AS (
                    UPDATE inventory_reservations r
                    SET status = 'RELEASED'::reservation_status,
                        updated_at = @Now
                    FROM rel
                    WHERE r.tenant_id = @TenantId
                      AND r.order_id = @OrderId
                      AND r.warehouse_id = rel.warehouse_id
                      AND r.sku_id = rel.sku_id
                ),
                upd_bal AS (
                    UPDATE inventory_balances b
                    SET reserved_qty = b.reserved_qty - rel.qty,
                        version = b.version + 1,
                        updated_at = @Now
                    FROM rel
                    WHERE b.tenant_id = @TenantId
                      AND b.warehouse_id = rel.warehouse_id
                      AND b.sku_id = rel.sku_id
                      AND rel.qty > 0
                    RETURNING b.warehouse_id, b.sku_id, b.on_hand_qty, b.reserved_qty, b.available_qty, b.version
                ),
                ins_led AS (
                    INSERT INTO inventory_ledger (
                        ledger_id, tenant_id, warehouse_id, bin_id, sku_id, layer_id, movement_type,
                        on_hand_delta, reserved_delta, unit_cost, currency, reference_type, reference_id,
                        idempotency_key, created_at,
                        actor_type, actor_id, on_behalf_of_user_id, correlation_id, reason_ref
                    )
                    SELECT rel.ledger_id, @TenantId, rel.warehouse_id, NULL, rel.sku_id, NULL, 'RELEASE'::inventory_movement_type,
                           0, -rel.qty, NULL, NULL, 'ORDER', @OrderId, @IdempotencyKey, @Now,
                           @ActorType, @ActorId, @OnBehalfOfUserId, @CorrelationId, @ReasonRef
                    FROM rel
                    WHERE rel.qty > 0
                )
                SELECT warehouse_id AS WarehouseId, sku_id AS SkuId, on_hand_qty AS OnHandQty,
                       reserved_qty AS ReservedQty, available_qty AS AvailableQty, version AS Version
                FROM upd_bal;
                """,
                new
                {
                    TenantId = command.TenantId.Value,
                    command.OrderId,
                    WarehouseIds = warehouseIds,
                    SkuIds = skuIds,
                    ReleaseQtys = releaseQtys,
                    LedgerIds = ledgerIds,
                    command.IdempotencyKey,
                    Now = now,
                    ActorType = ActorTypeToken,
                    ActorId,
                    OnBehalfOfUserId,
                    CorrelationId,
                    ReasonRef = NormalizeReasonRef(),
                },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false)).ToArray();

        if (updatedBalances.Length > 0)
        {
            await InsertStockChangedOutboxBatchAsync(tx, command.TenantId, updatedBalances, "RELEASE", now, ct).ConfigureAwait(false);
        }

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new ReleaseResult(AlreadyReleased: false);
    }

    public async Task<PickCommitResult> CommitPickAsync(CommitPickCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ValidateTenantAndKey(command.TenantId, command.IdempotencyKey);

        if (command.Quantity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(command), "Pick quantity must be positive.");
        }

        var now = timeProvider.GetUtcNow();
        await using var tx = await dbRouter.BeginTransactionAsync(command.TenantId, ct).ConfigureAwait(false);

        if (!await TryClaimIdempotencyKeyAsync(tx, command.TenantId, "PICK_COMMIT", command.IdempotencyKey, now, ct).ConfigureAwait(false))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new PickCommitResult(AlreadyCommitted: true);
        }

        // Global lock hierarchy Step 2: lock inventory_balances first.
        var balance = await tx.Connection.QuerySingleOrDefaultAsync<BalanceRow>(
            new CommandDefinition(
                """
                SELECT warehouse_id AS WarehouseId, sku_id AS SkuId, on_hand_qty AS OnHandQty,
                       reserved_qty AS ReservedQty, available_qty AS AvailableQty, version AS Version
                FROM inventory_balances
                WHERE tenant_id = @TenantId
                  AND warehouse_id = @WarehouseId
                  AND sku_id = @SkuId
                FOR UPDATE;
                """,
                new { TenantId = command.TenantId.Value, command.WarehouseId, command.SkuId },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"No inventory balance found for SKU {command.SkuId} in warehouse {command.WarehouseId}.");

        // Global lock hierarchy Step 3: lock inventory_reservations.
        var reservation = await tx.Connection.QuerySingleOrDefaultAsync<ReservationRow>(
            new CommandDefinition(
                """
                SELECT reserved_qty AS ReservedQty, fulfilled_qty AS FulfilledQty, status::text AS Status
                FROM inventory_reservations
                WHERE tenant_id = @TenantId
                  AND order_id = @OrderId
                  AND warehouse_id = @WarehouseId
                  AND sku_id = @SkuId
                FOR UPDATE;
                """,
                new { TenantId = command.TenantId.Value, command.OrderId, command.WarehouseId, command.SkuId },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"No reservation found for order {command.OrderId} and SKU {command.SkuId}.");

        if (!string.Equals(reservation.Status, "ACTIVE", StringComparison.Ordinal) ||
            reservation.ReservedQty - reservation.FulfilledQty < command.Quantity)
        {
            throw new InvalidOperationException(
                $"Reservation for order {command.OrderId} / SKU {command.SkuId} cannot fulfill pick quantity {command.Quantity}.");
        }

        // Global lock hierarchy Step 4: lock active cost layers in deterministic FIFO or FEFO order.
        var layerOrderSql = command.UseFefo
            ? "ORDER BY expiry_date ASC NULLS LAST, received_at ASC, layer_id ASC"
            : "ORDER BY received_at ASC, layer_id ASC";

        var layers = (await tx.Connection.QueryAsync<CostLayerRow>(
            new CommandDefinition(
                $"""
                SELECT layer_id AS LayerId, remaining_qty AS RemainingQty, unit_cost AS UnitCost, currency AS Currency
                FROM inventory_cost_layers
                WHERE tenant_id = @TenantId
                  AND warehouse_id = @WarehouseId
                  AND bin_id = @BinId
                  AND sku_id = @SkuId
                  AND remaining_qty > 0
                {layerOrderSql}
                FOR UPDATE;
                """,
                new { TenantId = command.TenantId.Value, command.WarehouseId, command.BinId, command.SkuId },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false)).ToArray();

        var remainingToPick = command.Quantity;
        var consumed = new List<(Guid LayerId, long Qty, decimal UnitCost, string Currency)>();

        foreach (var layer in layers)
        {
            if (remainingToPick == 0)
            {
                break;
            }

            var take = Math.Min(remainingToPick, layer.RemainingQty);
            consumed.Add((layer.LayerId, take, layer.UnitCost, layer.Currency));
            remainingToPick -= take;
        }

        if (remainingToPick > 0)
        {
            throw new InvalidOperationException(
                $"Insufficient physical cost layers in bin {command.BinId} for SKU {command.SkuId}; short by {remainingToPick}.");
        }

        var updatedBalance = await tx.Connection.QuerySingleAsync<BalanceRow>(
            new CommandDefinition(
                """
                WITH consumed AS (
                    SELECT layer_id, qty, unit_cost, currency, ledger_id
                    FROM unnest(@LayerIds::uuid[], @TakeQtys::bigint[], @UnitCosts::numeric[], @Currencies::char(3)[], @LedgerIds::uuid[])
                        AS t(layer_id, qty, unit_cost, currency, ledger_id)
                ),
                upd_layers AS (
                    UPDATE inventory_cost_layers cl
                    SET remaining_qty = cl.remaining_qty - c.qty
                    FROM consumed c
                    WHERE cl.layer_id = c.layer_id
                      AND cl.tenant_id = @TenantId
                ),
                upd_res AS (
                    UPDATE inventory_reservations
                    SET fulfilled_qty = fulfilled_qty + @TotalQty,
                        status = CASE
                            WHEN fulfilled_qty + @TotalQty = reserved_qty THEN 'FULFILLED'::reservation_status
                            ELSE status
                        END,
                        updated_at = @Now
                    WHERE tenant_id = @TenantId
                      AND order_id = @OrderId
                      AND warehouse_id = @WarehouseId
                      AND sku_id = @SkuId
                ),
                upd_bal AS (
                    UPDATE inventory_balances
                    SET on_hand_qty = on_hand_qty - @TotalQty,
                        reserved_qty = reserved_qty - @TotalQty,
                        version = version + 1,
                        updated_at = @Now
                    WHERE tenant_id = @TenantId
                      AND warehouse_id = @WarehouseId
                      AND sku_id = @SkuId
                    RETURNING warehouse_id, sku_id, on_hand_qty, reserved_qty, available_qty, version
                ),
                ins_led AS (
                    INSERT INTO inventory_ledger (
                        ledger_id, tenant_id, warehouse_id, bin_id, sku_id, layer_id, movement_type,
                        on_hand_delta, reserved_delta, unit_cost, currency, reference_type, reference_id,
                        idempotency_key, created_at,
                        actor_type, actor_id, on_behalf_of_user_id, correlation_id, reason_ref
                    )
                    SELECT c.ledger_id, @TenantId, @WarehouseId, @BinId, @SkuId, c.layer_id, 'PICK_COMMIT'::inventory_movement_type,
                           -c.qty, -c.qty, c.unit_cost, c.currency, 'ORDER', @OrderId, @IdempotencyKey, @Now,
                           @ActorType, @ActorId, @OnBehalfOfUserId, @CorrelationId, @ReasonRef
                    FROM consumed c
                )
                SELECT warehouse_id AS WarehouseId, sku_id AS SkuId, on_hand_qty AS OnHandQty,
                       reserved_qty AS ReservedQty, available_qty AS AvailableQty, version AS Version
                FROM upd_bal;
                """,
                new
                {
                    TenantId = command.TenantId.Value,
                    command.OrderId,
                    command.WarehouseId,
                    command.BinId,
                    command.SkuId,
                    TotalQty = command.Quantity,
                    LayerIds = consumed.Select(c => c.LayerId).ToArray(),
                    TakeQtys = consumed.Select(c => c.Qty).ToArray(),
                    UnitCosts = consumed.Select(c => c.UnitCost).ToArray(),
                    Currencies = consumed.Select(c => c.Currency).ToArray(),
                    LedgerIds = consumed.Select(_ => Guid.CreateVersion7()).ToArray(),
                    command.IdempotencyKey,
                    Now = now,
                    ActorType = ActorTypeToken,
                    ActorId,
                    OnBehalfOfUserId,
                    CorrelationId,
                    ReasonRef = NormalizeReasonRef(),
                },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        await InsertStockChangedOutboxAsync(tx, command.TenantId, updatedBalance, "PICK_COMMIT", now, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new PickCommitResult(AlreadyCommitted: false);
    }

    public async Task AdjustAsync(AdjustInventoryCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ValidateTenantAndKey(command.TenantId, command.IdempotencyKey);

        if (command.DeltaQuantity == 0 || command.DeltaQuantity == long.MinValue)
        {
            throw new ArgumentOutOfRangeException(nameof(command), "Adjustment delta must be a non-zero finite quantity.");
        }

        var now = timeProvider.GetUtcNow();
        await using var tx = await dbRouter.BeginTransactionAsync(command.TenantId, ct).ConfigureAwait(false);

        if (!await TryClaimIdempotencyKeyAsync(tx, command.TenantId, "ADJUST", command.IdempotencyKey, now, ct).ConfigureAwait(false))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return;
        }

        // Global lock hierarchy Step 2: lock/update inventory_balances.
        // Positive adjustments may upsert a new balance row; negative adjustments must lock & validate
        // available_qty >= -delta first so oversell/underflow surfaces as a clean non-retryable 409 conflict
        // rather than a raw PostgreSQL CHECK violation (500 INTERNAL_ERROR).
        BalanceRow balance;
        if (command.DeltaQuantity > 0)
        {
            balance = await tx.Connection.QuerySingleAsync<BalanceRow>(
                new CommandDefinition(
                    """
                    INSERT INTO inventory_balances (tenant_id, warehouse_id, sku_id, on_hand_qty, reserved_qty, version, updated_at)
                    VALUES (@TenantId, @WarehouseId, @SkuId, @Delta, 0, 1, @Now)
                    ON CONFLICT (tenant_id, warehouse_id, sku_id)
                    DO UPDATE SET
                        on_hand_qty = inventory_balances.on_hand_qty + @Delta,
                        version = inventory_balances.version + 1,
                        updated_at = @Now
                    RETURNING warehouse_id AS WarehouseId, sku_id AS SkuId, on_hand_qty AS OnHandQty,
                              reserved_qty AS ReservedQty, available_qty AS AvailableQty, version AS Version;
                    """,
                    new
                    {
                        TenantId = command.TenantId.Value,
                        command.WarehouseId,
                        command.SkuId,
                        Delta = command.DeltaQuantity,
                        Now = now,
                    },
                    tx.Transaction,
                    cancellationToken: ct)).ConfigureAwait(false);
        }
        else
        {
            var current = await tx.Connection.QuerySingleOrDefaultAsync<BalanceRow>(
                new CommandDefinition(
                    """
                    SELECT warehouse_id AS WarehouseId, sku_id AS SkuId, on_hand_qty AS OnHandQty,
                           reserved_qty AS ReservedQty, available_qty AS AvailableQty, version AS Version
                    FROM inventory_balances
                    WHERE tenant_id = @TenantId
                      AND warehouse_id = @WarehouseId
                      AND sku_id = @SkuId
                    FOR UPDATE;
                    """,
                    new
                    {
                        TenantId = command.TenantId.Value,
                        command.WarehouseId,
                        command.SkuId,
                    },
                    tx.Transaction,
                    cancellationToken: ct)).ConfigureAwait(false);

            if (current is null)
            {
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                throw new DomainOperationException(
                    OmniHubErrorCodes.Conflict,
                    "No inventory balance exists for this SKU in the target warehouse.",
                    suggestedHttpStatus: 409,
                    retryable: false,
                    suggestedAction: "receive_stock_first");
            }

            var reduction = -command.DeltaQuantity;
            if (current.AvailableQty < reduction)
            {
                await tx.RollbackAsync(ct).ConfigureAwait(false);
                throw new DomainOperationException(
                    OmniHubErrorCodes.Conflict,
                    "Adjustment exceeds available unreserved stock.",
                    suggestedHttpStatus: 409,
                    retryable: false,
                    suggestedAction: "release_reservations_or_reduce_delta");
            }

            balance = await tx.Connection.QuerySingleAsync<BalanceRow>(
                new CommandDefinition(
                    """
                    UPDATE inventory_balances
                    SET on_hand_qty = on_hand_qty + @Delta,
                        version = version + 1,
                        updated_at = @Now
                    WHERE tenant_id = @TenantId
                      AND warehouse_id = @WarehouseId
                      AND sku_id = @SkuId
                    RETURNING warehouse_id AS WarehouseId, sku_id AS SkuId, on_hand_qty AS OnHandQty,
                              reserved_qty AS ReservedQty, available_qty AS AvailableQty, version AS Version;
                    """,
                    new
                    {
                        TenantId = command.TenantId.Value,
                        command.WarehouseId,
                        command.SkuId,
                        Delta = command.DeltaQuantity,
                        Now = now,
                    },
                    tx.Transaction,
                    cancellationToken: ct)).ConfigureAwait(false);
        }

        var ledgerId = Guid.CreateVersion7();
        var adjustmentBinId = command.BinId is { } bid && bid != Guid.Empty
            ? bid
            : Guid.Parse("00000000-0000-0000-0000-000000000001");
        var currency = !string.IsNullOrWhiteSpace(command.Currency) && command.Currency.Trim().Length == 3
            ? command.Currency.Trim().ToUpperInvariant()
            : "USD";

        // Keep inventory_cost_layers aligned with inventory_balances (Global Lock Hierarchy Step 4).
        Guid? adjustedLayerId = null;
        if (command.DeltaQuantity > 0)
        {
            adjustedLayerId = Guid.CreateVersion7();
            await tx.Connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO inventory_cost_layers (
                        layer_id, tenant_id, warehouse_id, bin_id, sku_id, batch_number, expiry_date,
                        received_at, initial_qty, remaining_qty, unit_cost, currency, po_id, created_at
                    )
                    VALUES (
                        @LayerId, @TenantId, @WarehouseId, @BinId, @SkuId, 'ADJUST', NULL,
                        @Now, @Qty, @Qty, @UnitCost, @Currency, NULL, @Now
                    );
                    """,
                    new
                    {
                        LayerId = adjustedLayerId.Value,
                        TenantId = command.TenantId.Value,
                        command.WarehouseId,
                        BinId = adjustmentBinId,
                        command.SkuId,
                        Qty = command.DeltaQuantity,
                        UnitCost = Math.Max(0m, command.UnitCost),
                        Currency = currency,
                        Now = now,
                    },
                    tx.Transaction,
                    cancellationToken: ct)).ConfigureAwait(false);
        }
        else
        {
            var layers = (await tx.Connection.QueryAsync<CostLayerRow>(
                new CommandDefinition(
                    """
                    SELECT layer_id AS LayerId, remaining_qty AS RemainingQty, unit_cost AS UnitCost, currency AS Currency
                    FROM inventory_cost_layers
                    WHERE tenant_id = @TenantId
                      AND warehouse_id = @WarehouseId
                      AND sku_id = @SkuId
                      AND remaining_qty > 0
                    ORDER BY received_at ASC, layer_id ASC
                    FOR UPDATE;
                    """,
                    new { TenantId = command.TenantId.Value, command.WarehouseId, command.SkuId },
                    tx.Transaction,
                    cancellationToken: ct)).ConfigureAwait(false)).ToArray();

            var toDeduct = Math.Abs(command.DeltaQuantity);
            var layerIds = new List<Guid>();
            var deductQtys = new List<long>();

            foreach (var layer in layers)
            {
                if (toDeduct == 0)
                {
                    break;
                }

                var take = Math.Min(toDeduct, layer.RemainingQty);
                layerIds.Add(layer.LayerId);
                deductQtys.Add(take);
                toDeduct -= take;
            }

            if (layerIds.Count > 0)
            {
                await tx.Connection.ExecuteAsync(
                    new CommandDefinition(
                        """
                        UPDATE inventory_cost_layers cl
                        SET remaining_qty = cl.remaining_qty - d.qty
                        FROM unnest(@LayerIds::uuid[], @DeductQtys::bigint[]) AS d(layer_id, qty)
                        WHERE cl.layer_id = d.layer_id
                          AND cl.tenant_id = @TenantId;
                        """,
                        new
                        {
                            TenantId = command.TenantId.Value,
                            LayerIds = layerIds.ToArray(),
                            DeductQtys = deductQtys.ToArray(),
                        },
                        tx.Transaction,
                        cancellationToken: ct)).ConfigureAwait(false);
            }
        }

        await tx.Connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO inventory_ledger (
                    ledger_id, tenant_id, warehouse_id, bin_id, sku_id, layer_id, movement_type,
                    on_hand_delta, reserved_delta, unit_cost, currency, reference_type, reference_id,
                    idempotency_key, created_at,
                    actor_type, actor_id, on_behalf_of_user_id, correlation_id, reason_ref
                )
                VALUES (
                    @LedgerId, @TenantId, @WarehouseId, @BinId, @SkuId, @LayerId, 'ADJUST'::inventory_movement_type,
                    @Delta, 0, NULL, NULL, 'ADJUSTMENT', @LedgerId,
                    @IdempotencyKey, @Now,
                    @ActorType, @ActorId, @OnBehalfOfUserId, @CorrelationId, @ReasonRef
                );
                """,
                new
                {
                    LedgerId = ledgerId,
                    TenantId = command.TenantId.Value,
                    command.WarehouseId,
                    BinId = command.DeltaQuantity > 0 ? adjustmentBinId : (Guid?)null,
                    command.SkuId,
                    LayerId = adjustedLayerId,
                    Delta = command.DeltaQuantity,
                    command.IdempotencyKey,
                    Now = now,
                    ActorType = ActorTypeToken,
                    ActorId,
                    OnBehalfOfUserId,
                    CorrelationId,
                    ReasonRef = NormalizeReasonRef(command.Reason),
                },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        await InsertStockChangedOutboxAsync(tx, command.TenantId, balance, "ADJUST", now, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<RestockReturnResult> RestockReturnAsync(RestockReturnCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ValidateTenantAndKey(command.TenantId, command.IdempotencyKey);

        if (command.Quantity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(command), "Return quantity must be positive.");
        }

        if (command.UnitCost < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(command), "Unit cost cannot be negative.");
        }

        if (string.IsNullOrWhiteSpace(command.Currency) || command.Currency.Length != 3)
        {
            throw new ArgumentException("Currency must be a 3-letter ISO code.", nameof(command));
        }

        var now = timeProvider.GetUtcNow();
        await using var tx = await dbRouter.BeginTransactionAsync(command.TenantId, ct).ConfigureAwait(false);

        if (!await TryClaimIdempotencyKeyAsync(tx, command.TenantId, "RETURN", command.IdempotencyKey, now, ct).ConfigureAwait(false))
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new RestockReturnResult(AlreadyProcessed: true, RestockedToSellable: command.Condition == ReturnCondition.Sellable);
        }

        // Damaged returns are quarantined and never inflate sellable on-hand stock.
        if (command.Condition == ReturnCondition.Damaged)
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new RestockReturnResult(AlreadyProcessed: false, RestockedToSellable: false);
        }

        var balance = await tx.Connection.QuerySingleAsync<BalanceRow>(
            new CommandDefinition(
                """
                INSERT INTO inventory_balances (tenant_id, warehouse_id, sku_id, on_hand_qty, reserved_qty, version, updated_at)
                VALUES (@TenantId, @WarehouseId, @SkuId, @Qty, 0, 1, @Now)
                ON CONFLICT (tenant_id, warehouse_id, sku_id)
                DO UPDATE SET
                    on_hand_qty = inventory_balances.on_hand_qty + @Qty,
                    version = inventory_balances.version + 1,
                    updated_at = @Now
                RETURNING warehouse_id AS WarehouseId, sku_id AS SkuId, on_hand_qty AS OnHandQty,
                          reserved_qty AS ReservedQty, available_qty AS AvailableQty, version AS Version;
                """,
                new
                {
                    TenantId = command.TenantId.Value,
                    command.WarehouseId,
                    command.SkuId,
                    Qty = command.Quantity,
                    Now = now,
                },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        var layerId = Guid.CreateVersion7();
        var ledgerId = Guid.CreateVersion7();

        await tx.Connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO inventory_cost_layers (
                    layer_id, tenant_id, warehouse_id, bin_id, sku_id, batch_number, expiry_date,
                    received_at, initial_qty, remaining_qty, unit_cost, currency, po_id, created_at
                )
                VALUES (
                    @LayerId, @TenantId, @WarehouseId, @BinId, @SkuId, 'RMA', NULL,
                    @Now, @Qty, @Qty, @UnitCost, @Currency, NULL, @Now
                );

                INSERT INTO inventory_ledger (
                    ledger_id, tenant_id, warehouse_id, bin_id, sku_id, layer_id, movement_type,
                    on_hand_delta, reserved_delta, unit_cost, currency, reference_type, reference_id,
                    idempotency_key, created_at,
                    actor_type, actor_id, on_behalf_of_user_id, correlation_id, reason_ref
                )
                VALUES (
                    @LedgerId, @TenantId, @WarehouseId, @BinId, @SkuId, @LayerId, 'RETURN'::inventory_movement_type,
                    @Qty, 0, @UnitCost, @Currency, 'RETURN', @OrderId,
                    @IdempotencyKey, @Now,
                    @ActorType, @ActorId, @OnBehalfOfUserId, @CorrelationId, @ReasonRef
                );
                """,
                new
                {
                    LayerId = layerId,
                    LedgerId = ledgerId,
                    TenantId = command.TenantId.Value,
                    command.WarehouseId,
                    command.BinId,
                    command.SkuId,
                    Qty = command.Quantity,
                    command.UnitCost,
                    Currency = command.Currency.ToUpperInvariant(),
                    command.OrderId,
                    command.IdempotencyKey,
                    Now = now,
                    ActorType = ActorTypeToken,
                    ActorId,
                    OnBehalfOfUserId,
                    CorrelationId,
                    ReasonRef = NormalizeReasonRef(),
                },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        await InsertStockChangedOutboxAsync(tx, command.TenantId, balance, "RETURN", now, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);
        return new RestockReturnResult(AlreadyProcessed: false, RestockedToSellable: true);
    }

    public async Task<InventoryBalanceSnapshot?> GetBalanceAsync(
        TenantId tenantId,
        Guid warehouseId,
        Guid skuId,
        CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        await using DbConnection conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);

        var row = await conn.QuerySingleOrDefaultAsync<BalanceRow>(
            new CommandDefinition(
                """
                SELECT warehouse_id AS WarehouseId, sku_id AS SkuId, on_hand_qty AS OnHandQty,
                       reserved_qty AS ReservedQty, available_qty AS AvailableQty, version AS Version
                FROM inventory_balances
                WHERE tenant_id = @TenantId
                  AND warehouse_id = @WarehouseId
                  AND sku_id = @SkuId;
                """,
                new { TenantId = tenantId.Value, WarehouseId = warehouseId, SkuId = skuId },
                cancellationToken: ct)).ConfigureAwait(false);

        return row is null
            ? null
            : new InventoryBalanceSnapshot(
                tenantId,
                row.WarehouseId,
                row.SkuId,
                row.OnHandQty,
                row.ReservedQty,
                row.AvailableQty,
                row.Version);
    }

    public async Task<ReconcileExternalStockResult> ReconcileExternalStockAsync(
        ReconcileExternalStockCommand command,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ValidateTenantAndKey(command.TenantId, command.IdempotencyKey);

        if (command.ExternalAvailableQty < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(command), "ExternalAvailableQty cannot be negative.");
        }

        var now = timeProvider.GetUtcNow();
        await using var tx = await dbRouter.BeginTransactionAsync(command.TenantId, ct).ConfigureAwait(false);

        // Lock Hierarchy Step 1: idempotency_keys
        if (!await TryClaimIdempotencyKeyAsync(tx, command.TenantId, "RECONCILE_EXTERNAL_STOCK", command.IdempotencyKey, now, ct).ConfigureAwait(false))
        {
            var existing = await tx.Connection.QuerySingleOrDefaultAsync<BalanceRow>(
                new CommandDefinition(
                    """
                    SELECT warehouse_id AS WarehouseId, sku_id AS SkuId,
                           on_hand_qty AS OnHandQty, reserved_qty AS ReservedQty,
                           available_qty AS AvailableQty, version AS Version
                    FROM inventory_balances
                    WHERE tenant_id = @TenantId AND warehouse_id = @WarehouseId AND sku_id = @SkuId;
                    """,
                    new { TenantId = command.TenantId.Value, command.WarehouseId, command.SkuId },
                    tx.Transaction,
                    cancellationToken: ct)).ConfigureAwait(false);

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new ReconcileExternalStockResult(false, 0, existing?.OnHandQty ?? 0, existing?.AvailableQty ?? 0);
        }

        // Lock Hierarchy Step 2: ensure balance row exists and lock FOR UPDATE
        await tx.Connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO inventory_balances (tenant_id, warehouse_id, sku_id, on_hand_qty, reserved_qty, version, updated_at)
                VALUES (@TenantId, @WarehouseId, @SkuId, 0, 0, 0, @Now)
                ON CONFLICT (tenant_id, warehouse_id, sku_id) DO NOTHING;
                """,
                new { TenantId = command.TenantId.Value, command.WarehouseId, command.SkuId, Now = now },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        var current = await tx.Connection.QuerySingleAsync<BalanceRow>(
            new CommandDefinition(
                """
                SELECT warehouse_id AS WarehouseId, sku_id AS SkuId,
                       on_hand_qty AS OnHandQty, reserved_qty AS ReservedQty,
                       available_qty AS AvailableQty, version AS Version
                FROM inventory_balances
                WHERE tenant_id = @TenantId AND warehouse_id = @WarehouseId AND sku_id = @SkuId
                FOR UPDATE;
                """,
                new { TenantId = command.TenantId.Value, command.WarehouseId, command.SkuId },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        // Preserve active OmniHub reservations so CHECK (on_hand_qty >= reserved_qty) is never violated.
        var desiredOnHand = command.ExternalAvailableQty + current.ReservedQty;
        var delta = desiredOnHand - current.OnHandQty;

        if (delta == 0)
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return new ReconcileExternalStockResult(false, 0, current.OnHandQty, current.AvailableQty);
        }

        var updated = await tx.Connection.QuerySingleAsync<BalanceRow>(
            new CommandDefinition(
                """
                UPDATE inventory_balances
                SET on_hand_qty = @DesiredOnHand,
                    version = version + 1,
                    updated_at = @Now
                WHERE tenant_id = @TenantId AND warehouse_id = @WarehouseId AND sku_id = @SkuId
                RETURNING warehouse_id AS WarehouseId, sku_id AS SkuId,
                          on_hand_qty AS OnHandQty, reserved_qty AS ReservedQty,
                          available_qty AS AvailableQty, version AS Version;
                """,
                new
                {
                    TenantId = command.TenantId.Value,
                    command.WarehouseId,
                    command.SkuId,
                    DesiredOnHand = desiredOnHand,
                    Now = now,
                },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        await tx.Connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO inventory_ledger (
                    ledger_id, tenant_id, warehouse_id, sku_id, movement_type,
                    on_hand_delta, reserved_delta, reference_type, reference_id, idempotency_key, created_at,
                    actor_type, actor_id, on_behalf_of_user_id, correlation_id, reason_ref
                )
                VALUES (
                    @LedgerId, @TenantId, @WarehouseId, @SkuId, 'ADJUST',
                    @Delta, 0, @RefType, @ReferenceId, @IdempotencyKey, @Now,
                    @ActorType, @ActorId, @OnBehalfOfUserId, @CorrelationId, @ReasonRef
                );
                """,
                new
                {
                    LedgerId = Guid.CreateVersion7(),
                    TenantId = command.TenantId.Value,
                    command.WarehouseId,
                    command.SkuId,
                    Delta = delta,
                    RefType = $"EXT_STOCK:{command.SourceChannelId}:{command.SourceAccountId}",
                    ReferenceId = command.SkuId,
                    command.IdempotencyKey,
                    Now = now,
                    ActorType = ActorTypeToken,
                    ActorId,
                    OnBehalfOfUserId,
                    CorrelationId,
                    ReasonRef = NormalizeReasonRef(),
                },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        await InsertStockChangedOutboxAsync(tx, command.TenantId, updated, "ADJUST", now, ct).ConfigureAwait(false);
        await tx.CommitAsync(ct).ConfigureAwait(false);

        return new ReconcileExternalStockResult(true, delta, updated.OnHandQty, updated.AvailableQty);
    }

    public async Task<InventorySummaryDto> GetSummaryAsync(TenantId tenantId, CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        var row = await conn.QuerySingleAsync<InventorySummaryDto>(
            new CommandDefinition(
                """
                SELECT
                    COUNT(*)::bigint AS TotalSkus,
                    COALESCE(SUM(on_hand_qty), 0)::bigint AS TotalOnHand,
                    COALESCE(SUM(reserved_qty), 0)::bigint AS TotalReserved,
                    COALESCE(SUM(available_qty), 0)::bigint AS TotalAvailable,
                    COUNT(*) FILTER (WHERE available_qty > 0 AND available_qty <= 5)::bigint AS LowStockSkus,
                    COUNT(*) FILTER (WHERE available_qty = 0)::bigint AS OutOfStockSkus
                FROM inventory_balances
                WHERE tenant_id = @TenantId;
                """,
                new { TenantId = tenantId.Value },
                cancellationToken: ct)).ConfigureAwait(false);

        return row;
    }

    public async Task<IReadOnlyList<InventoryBalanceSnapshot>> ListBalancesAsync(
        TenantId tenantId,
        string? filter = null,
        int limit = 100,
        int offset = 0,
        CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        var clampedLimit = Math.Clamp(limit, 1, 200);
        var clampedOffset = Math.Max(0, offset);

        // Strict allowlist for filter clauses (zero SQL interpolation of untrusted tokens).
        var filterClause = (filter?.Trim().ToLowerInvariant()) switch
        {
            "reserved" => "AND reserved_qty > 0",
            "low" => "AND available_qty > 0 AND available_qty <= 5",
            "out_of_stock" => "AND available_qty = 0",
            "in_stock" => "AND available_qty > 0",
            _ => string.Empty,
        };

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<BalanceRow>(
            new CommandDefinition(
                $"""
                SELECT warehouse_id AS WarehouseId, sku_id AS SkuId,
                       on_hand_qty AS OnHandQty, reserved_qty AS ReservedQty,
                       available_qty AS AvailableQty, version AS Version
                FROM inventory_balances
                WHERE tenant_id = @TenantId
                  {filterClause}
                ORDER BY reserved_qty DESC, updated_at DESC, sku_id ASC
                LIMIT @Limit OFFSET @Offset;
                """,
                new { TenantId = tenantId.Value, Limit = clampedLimit, Offset = clampedOffset },
                cancellationToken: ct)).ConfigureAwait(false);

        return rows.Select(r => new InventoryBalanceSnapshot(
            tenantId, r.WarehouseId, r.SkuId, r.OnHandQty, r.ReservedQty, r.AvailableQty, r.Version)).ToArray();
    }

    public async Task<IReadOnlyList<InventoryLedgerEntryDto>> ListLedgerEntriesAsync(
        TenantId tenantId,
        Guid? skuId = null,
        int limit = 100,
        Guid? referenceId = null,
        CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        var clampedLimit = Math.Clamp(limit, 1, 200);
        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);

        const string selectCols = """
            SELECT ledger_id AS LedgerId, warehouse_id AS WarehouseId, bin_id AS BinId,
                   sku_id AS SkuId, movement_type::text AS MovementType,
                   on_hand_delta AS OnHandDelta, reserved_delta AS ReservedDelta,
                   unit_cost AS UnitCost, currency AS Currency,
                   reference_type AS ReferenceType, reference_id AS ReferenceId,
                   created_at AS CreatedAt,
                   actor_type AS ActorType, actor_id AS ActorId,
                   on_behalf_of_user_id AS OnBehalfOfUserId,
                   correlation_id AS CorrelationId, reason_ref AS ReasonRef
            FROM inventory_ledger
            """;

        var whereClause = (skuId.HasValue, referenceId.HasValue) switch
        {
            (true, true) => "WHERE tenant_id = @TenantId AND sku_id = @SkuId AND reference_id = @ReferenceId",
            (true, false) => "WHERE tenant_id = @TenantId AND sku_id = @SkuId",
            (false, true) => "WHERE tenant_id = @TenantId AND reference_id = @ReferenceId",
            (false, false) => "WHERE tenant_id = @TenantId",
        };

        var sql = $"""
            {selectCols}
            {whereClause}
            ORDER BY created_at DESC
            LIMIT @Limit;
            """;

        var rows = await conn.QueryAsync<LedgerEntryRow>(
            new CommandDefinition(
                sql,
                new { TenantId = tenantId.Value, SkuId = skuId, ReferenceId = referenceId, Limit = clampedLimit },
                cancellationToken: ct))
            .ConfigureAwait(false);

        return rows.Select(r => new InventoryLedgerEntryDto(
            r.LedgerId,
            r.WarehouseId,
            r.BinId,
            r.SkuId,
            r.MovementType,
            r.OnHandDelta,
            r.ReservedDelta,
            r.UnitCost,
            r.Currency,
            r.ReferenceType,
            r.ReferenceId,
            new DateTimeOffset(DateTime.SpecifyKind(r.CreatedAt, DateTimeKind.Utc)),
            r.ActorType,
            r.ActorId,
            r.OnBehalfOfUserId,
            r.CorrelationId,
            r.ReasonRef)).ToArray();
    }

    private static async Task<bool> TryClaimIdempotencyKeyAsync(
        ITenantDbTransaction tx,
        TenantId tenantId,
        string operationType,
        string idempotencyKey,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var claimed = await tx.Connection.QuerySingleOrDefaultAsync<int?>(
            new CommandDefinition(
                """
                INSERT INTO idempotency_keys (tenant_id, operation_type, idempotency_key, response_payload, created_at, expires_at)
                VALUES (@TenantId, @OperationType, @IdempotencyKey, '{}'::jsonb, @Now, @ExpiresAt)
                ON CONFLICT (tenant_id, operation_type, idempotency_key) DO NOTHING
                RETURNING 1;
                """,
                new
                {
                    TenantId = tenantId.Value,
                    OperationType = operationType,
                    IdempotencyKey = idempotencyKey,
                    Now = now,
                    ExpiresAt = now.Add(IdempotencyTtl),
                },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        return claimed == 1;
    }

    private Task<int> InsertStockChangedOutboxAsync(
        ITenantDbTransaction tx,
        TenantId tenantId,
        BalanceRow balance,
        string movementType,
        DateTimeOffset now,
        CancellationToken ct) =>
        InsertStockChangedOutboxBatchAsync(tx, tenantId, [balance], movementType, now, ct);

    private Task<int> InsertStockChangedOutboxBatchAsync(
        ITenantDbTransaction tx,
        TenantId tenantId,
        IReadOnlyList<BalanceRow> balances,
        string movementType,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var eventIds = new Guid[balances.Count];
        var aggregateIds = new Guid[balances.Count];
        var coalesceKeys = new string[balances.Count];
        var payloads = new string[balances.Count];

        for (var i = 0; i < balances.Count; i++)
        {
            var b = balances[i];
            eventIds[i] = Guid.CreateVersion7();
            aggregateIds[i] = b.SkuId;
            coalesceKeys[i] = $"stock:{tenantId}:{b.WarehouseId}:{b.SkuId}";
            payloads[i] = JsonSerializer.Serialize(
                new StockChangedEventPayload(
                    tenantId.Value,
                    b.WarehouseId,
                    b.SkuId,
                    b.OnHandQty,
                    b.ReservedQty,
                    b.AvailableQty,
                    b.Version,
                    movementType),
                InventoryJsonContext.Default.StockChangedEventPayload);
        }

        return tx.Connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO outbox_events (
                    event_id, tenant_id, aggregate_type, aggregate_id, event_type,
                    schema_version, coalesce_key, payload, created_at,
                    actor_type, actor_id, correlation_id, causation_id
                )
                SELECT e.event_id, @TenantId, 'InventoryBalance', e.aggregate_id, 'StockChanged',
                       1, e.coalesce_key, e.payload::jsonb, @Now,
                       @ActorType, @ActorId, @CorrelationId, @CausationId
                FROM unnest(@EventIds::uuid[], @AggregateIds::uuid[], @CoalesceKeys::text[], @Payloads::text[])
                    AS e(event_id, aggregate_id, coalesce_key, payload);
                """,
                new
                {
                    TenantId = tenantId.Value,
                    EventIds = eventIds,
                    AggregateIds = aggregateIds,
                    CoalesceKeys = coalesceKeys,
                    Payloads = payloads,
                    Now = now,
                    ActorType = ActorTypeToken,
                    ActorId,
                    CorrelationId,
                    CausationId,
                },
                tx.Transaction,
                cancellationToken: ct));
    }

    private string ActorTypeToken => operationContext.CaptureProvenance().ActorType;
    private Guid? ActorId => operationContext.CaptureProvenance().ActorId;
    private Guid? OnBehalfOfUserId => operationContext.CaptureProvenance().OnBehalfOfUserId;
    private string? CorrelationId => operationContext.CaptureProvenance().CorrelationId;
    private string? CausationId => operationContext.CaptureProvenance().CausationId;

    private string? NormalizeReasonRef(string? explicitReason = null) =>
        operationContext.CaptureProvenance(explicitReason: explicitReason).ReasonRef;

    private static void ValidateTenantAndKey(TenantId tenantId, string idempotencyKey)
    {
        if (tenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(tenantId));
        }

        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            throw new ArgumentException("IdempotencyKey is required.", nameof(idempotencyKey));
        }
    }

    private sealed record BalanceRow(
        Guid WarehouseId,
        Guid SkuId,
        long OnHandQty,
        long ReservedQty,
        long AvailableQty,
        long Version);

    private sealed record BalanceKeyRow(Guid WarehouseId, Guid SkuId);

    private sealed record ActiveReservationRow(Guid WarehouseId, Guid SkuId, long UnfulfilledQty);

    private sealed record ReservationRow(long ReservedQty, long FulfilledQty, string Status);

    private sealed record CostLayerRow(Guid LayerId, long RemainingQty, decimal UnitCost, string Currency);

    private sealed class LedgerEntryRow
    {
        public Guid LedgerId { get; init; }
        public Guid WarehouseId { get; init; }
        public Guid? BinId { get; init; }
        public Guid SkuId { get; init; }
        public string MovementType { get; init; } = string.Empty;
        public long OnHandDelta { get; init; }
        public long ReservedDelta { get; init; }
        public decimal? UnitCost { get; init; }
        public string? Currency { get; init; }
        public string ReferenceType { get; init; } = string.Empty;
        public Guid? ReferenceId { get; init; }
        public DateTime CreatedAt { get; init; }
        public string ActorType { get; init; } = ActorTypes.System;
        public Guid? ActorId { get; init; }
        public Guid? OnBehalfOfUserId { get; init; }
        public string? CorrelationId { get; init; }
        public string? ReasonRef { get; init; }
    }
}
