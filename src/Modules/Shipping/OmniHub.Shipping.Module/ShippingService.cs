using System.Text.Json;
using Dapper;
using OmniHub.Orders.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;
using OmniHub.Shipping.Contracts;

namespace OmniHub.Shipping.Module;

internal sealed class ShippingService(
    ITenantDbRouter dbRouter,
    ITenantObjectStorage objectStorage,
    IOrderIntake orderIntake,
    TimeProvider timeProvider) : IShippingService, IShipmentWorkerStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly HashSet<string> AllowedOrderStatuses = new(StringComparer.OrdinalIgnoreCase)
    {
        "RESERVED",
        "PACKED",
        "SHIPPED",
    };

    private static readonly HashSet<string> AllowedLabelFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "PDF",
        "ZPL",
    };

    private static readonly HashSet<string> AllowedPaperSizes = new(StringComparer.OrdinalIgnoreCase)
    {
        "A6",
        "A4",
    };

    public async Task<ShipmentDto> CreateShipmentAsync(CreateShipmentCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.TenantId.IsEmpty)
        {
            throw new UnauthorizedAccessException("TenantId is required.");
        }

        if (command.OrderId == Guid.Empty)
        {
            throw new ArgumentException("OrderId is required.", nameof(command));
        }

        if (string.IsNullOrWhiteSpace(command.CarrierCode))
        {
            throw new ArgumentException("CarrierCode is required.", nameof(command));
        }

        if (string.IsNullOrWhiteSpace(command.IdempotencyKey))
        {
            throw new ArgumentException("IdempotencyKey is required.", nameof(command));
        }

        var labelFormat = AllowedLabelFormats.Contains(command.LabelFormat)
            ? command.LabelFormat.Trim().ToUpperInvariant()
            : "PDF";

        var paperSize = AllowedPaperSizes.Contains(command.LabelPaperSize)
            ? command.LabelPaperSize.Trim().ToUpperInvariant()
            : "A6";

        var serviceCode = string.IsNullOrWhiteSpace(command.ServiceCode)
            ? "STANDARD"
            : command.ServiceCode.Trim().ToUpperInvariant();

        var order = await orderIntake.GetOrderAsync(command.TenantId, command.OrderId, ct).ConfigureAwait(false)
            ?? throw new ArgumentException($"Order '{command.OrderId}' was not found.");

        if (!AllowedOrderStatuses.Contains(order.Status))
        {
            throw new InvalidOperationException(
                $"Cannot create shipment for order in status '{order.Status}'. Order must be RESERVED, PACKED, or SHIPPED.");
        }

        var addr = order.ShippingAddress;
        var recipientName = FirstNonEmpty(addr?.RecipientName, order.CustomerName, "Recipient");
        var street = FirstNonEmpty(
            string.Join(", ", new[] { addr?.Address1, addr?.Address2 }.Where(s => !string.IsNullOrWhiteSpace(s))),
            "Unspecified Street");
        var city = FirstNonEmpty(addr?.City, "Bucharest");
        var county = addr?.Province;
        var postalCode = FirstNonEmpty(addr?.PostalCode, "010011");
        var country = FirstNonEmpty(addr?.Country, "RO");
        var phone = FirstNonEmpty(addr?.Phone, order.CustomerPhone, null);

        var codAmount = command.CashOnDeliveryAmount
            ?? (order.IsCashOnDelivery ? order.TotalAmount : 0m);
        if (codAmount < 0)
        {
            throw new ArgumentException("CashOnDeliveryAmount cannot be negative.", nameof(command));
        }

        var currency = FirstNonEmpty(command.Currency, order.Currency, "RON")!.ToUpperInvariant();

        var parcels = command.Parcels is { Count: > 0 }
            ? command.Parcels
            : [new ShipmentParcelInput(WeightKg: 1.0m)];

        foreach (var parcel in parcels)
        {
            if (parcel.WeightKg <= 0)
            {
                throw new ArgumentException("Parcel weight must be greater than zero.", nameof(command));
            }
        }

        var totalWeight = parcels.Sum(p => p.WeightKg);
        var shipmentId = Guid.CreateVersion7();
        var now = timeProvider.GetUtcNow();
        var senderOverrideJson = command.SenderOverride is null
            ? null
            : JsonSerializer.Serialize(command.SenderOverride, JsonOptions);

        await using var tx = await dbRouter.BeginTransactionAsync(command.TenantId, ct).ConfigureAwait(false);

        const string insertSql = """
            INSERT INTO shipments (
                shipment_id, tenant_id, order_id, carrier_code, channel_account_id,
                service_code, status, idempotency_key, label_format, label_paper_size,
                weight_kg, cod_amount, currency, pickup_point_id,
                recipient_name, recipient_street, recipient_city, recipient_county,
                recipient_postal_code, recipient_country, recipient_phone, recipient_email,
                channel_id, external_order_id, order_channel_account_id,
                notes, sender_override_json, next_attempt_at, created_at, updated_at
            )
            VALUES (
                @ShipmentId, @TenantId, @OrderId, @CarrierCode, @ChannelAccountId,
                @ServiceCode, 'PENDING', @IdempotencyKey, @LabelFormat, @LabelPaperSize,
                @WeightKg, @CodAmount, @Currency, @PickupPointId,
                @RecipientName, @RecipientStreet, @RecipientCity, @RecipientCounty,
                @RecipientPostalCode, @RecipientCountry, @RecipientPhone, @RecipientEmail,
                @ChannelId, @ExternalOrderId, @OrderChannelAccountId,
                @Notes, CAST(@SenderOverrideJson AS JSONB), @Now, @Now, @Now
            )
            ON CONFLICT (tenant_id, idempotency_key) DO NOTHING
            RETURNING shipment_id;
            """;

        var insertedId = await tx.Connection.QuerySingleOrDefaultAsync<Guid?>(
            new CommandDefinition(insertSql, new
            {
                ShipmentId = shipmentId,
                TenantId = command.TenantId.Value,
                command.OrderId,
                CarrierCode = command.CarrierCode.Trim().ToLowerInvariant(),
                ChannelAccountId = string.IsNullOrWhiteSpace(command.ChannelAccountId) ? "default" : command.ChannelAccountId.Trim(),
                ServiceCode = serviceCode,
                IdempotencyKey = command.IdempotencyKey.Trim(),
                LabelFormat = labelFormat,
                LabelPaperSize = paperSize,
                WeightKg = totalWeight,
                CodAmount = codAmount,
                Currency = currency,
                PickupPointId = string.IsNullOrWhiteSpace(command.PickupPointId) ? null : command.PickupPointId.Trim(),
                RecipientName = recipientName,
                RecipientStreet = street,
                RecipientCity = city,
                RecipientCounty = county,
                RecipientPostalCode = postalCode,
                RecipientCountry = country,
                RecipientPhone = phone,
                RecipientEmail = order.CustomerEmail,
                ChannelId = order.ChannelId,
                ExternalOrderId = order.ExternalOrderId,
                OrderChannelAccountId = order.ChannelAccountId,
                command.Notes,
                SenderOverrideJson = senderOverrideJson,
                Now = now,
            }, tx.Transaction, cancellationToken: ct)).ConfigureAwait(false);

        if (insertedId.HasValue)
        {
            const string parcelSql = """
                INSERT INTO shipment_parcels (
                    parcel_id, tenant_id, shipment_id, sequence_number,
                    weight_kg, length_cm, width_cm, height_cm, contents, created_at
                )
                VALUES (
                    @ParcelId, @TenantId, @ShipmentId, @SequenceNumber,
                    @WeightKg, @LengthCm, @WidthCm, @HeightCm, @Contents, @Now
                );
                """;

            for (var i = 0; i < parcels.Count; i++)
            {
                var p = parcels[i];
                await tx.Connection.ExecuteAsync(
                    new CommandDefinition(parcelSql, new
                    {
                        ParcelId = Guid.CreateVersion7(),
                        TenantId = command.TenantId.Value,
                        ShipmentId = insertedId.Value,
                        SequenceNumber = i + 1,
                        p.WeightKg,
                        p.LengthCm,
                        p.WidthCm,
                        p.HeightCm,
                        p.Contents,
                        Now = now,
                    }, tx.Transaction, cancellationToken: ct)).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return (await GetShipmentAsync(command.TenantId, insertedId.Value, ct).ConfigureAwait(false))!;
        }

        await tx.RollbackAsync(ct).ConfigureAwait(false);

        // Idempotent replay: return the existing shipment for (tenant_id, idempotency_key)
        await using var conn = await dbRouter.OpenConnectionAsync(command.TenantId, ct).ConfigureAwait(false);
        var existingId = await conn.QuerySingleAsync<Guid>(
            new CommandDefinition(
                "SELECT shipment_id FROM shipments WHERE tenant_id = @TenantId AND idempotency_key = @IdempotencyKey;",
                new { TenantId = command.TenantId.Value, IdempotencyKey = command.IdempotencyKey.Trim() },
                cancellationToken: ct)).ConfigureAwait(false);

        return (await GetShipmentAsync(command.TenantId, existingId, ct).ConfigureAwait(false))!;
    }

    public async Task<ShipmentDto?> GetShipmentAsync(TenantId tenantId, Guid shipmentId, CancellationToken ct = default)
    {
        if (tenantId.IsEmpty || shipmentId == Guid.Empty)
        {
            return null;
        }

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);

        const string sql = """
            SELECT
                shipment_id, order_id, carrier_code, channel_account_id, service_code, status,
                idempotency_key, tracking_number, carrier_ref, label_format, label_paper_size,
                label_storage_key, weight_kg, cod_amount, currency, pickup_point_id,
                channel_id, external_order_id, order_channel_account_id, channel_notified_at,
                safe_error_message, attempt_count, created_at, updated_at
            FROM shipments
            WHERE tenant_id = @TenantId AND shipment_id = @ShipmentId;
            """;

        var row = await conn.QuerySingleOrDefaultAsync<ShipmentRow>(
            new CommandDefinition(sql, new { TenantId = tenantId.Value, ShipmentId = shipmentId }, cancellationToken: ct))
            .ConfigureAwait(false);

        if (row is null)
        {
            return null;
        }

        var parcels = await LoadParcelsAsync(conn, tenantId, [shipmentId], ct).ConfigureAwait(false);
        return ToDto(row, parcels.GetValueOrDefault(shipmentId, []));
    }

    public async Task<IReadOnlyList<ShipmentDto>> ListShipmentsAsync(TenantId tenantId, Guid? orderId = null, CancellationToken ct = default)
    {
        if (tenantId.IsEmpty)
        {
            return [];
        }

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);

        var sql = orderId.HasValue
            ? """
              SELECT
                  shipment_id, order_id, carrier_code, channel_account_id, service_code, status,
                  idempotency_key, tracking_number, carrier_ref, label_format, label_paper_size,
                  label_storage_key, weight_kg, cod_amount, currency, pickup_point_id,
                  channel_id, external_order_id, order_channel_account_id, channel_notified_at,
                  safe_error_message, attempt_count, created_at, updated_at
              FROM shipments
              WHERE tenant_id = @TenantId AND order_id = @OrderId
              ORDER BY created_at DESC
              LIMIT 200;
              """
            : """
              SELECT
                  shipment_id, order_id, carrier_code, channel_account_id, service_code, status,
                  idempotency_key, tracking_number, carrier_ref, label_format, label_paper_size,
                  label_storage_key, weight_kg, cod_amount, currency, pickup_point_id,
                  channel_id, external_order_id, order_channel_account_id, channel_notified_at,
                  safe_error_message, attempt_count, created_at, updated_at
              FROM shipments
              WHERE tenant_id = @TenantId
              ORDER BY created_at DESC
              LIMIT 200;
              """;

        var rows = (await conn.QueryAsync<ShipmentRow>(
            new CommandDefinition(sql, new { TenantId = tenantId.Value, OrderId = orderId }, cancellationToken: ct))
            .ConfigureAwait(false)).AsList();

        if (rows.Count == 0)
        {
            return [];
        }

        var ids = rows.Select(r => r.shipment_id).ToArray();
        var parcelsByShipment = await LoadParcelsAsync(conn, tenantId, ids, ct).ConfigureAwait(false);

        return rows.Select(r => ToDto(r, parcelsByShipment.GetValueOrDefault(r.shipment_id, []))).ToArray();
    }

    public async Task<ShipmentDto?> RequestCancellationAsync(TenantId tenantId, Guid shipmentId, CancellationToken ct = default)
    {
        if (tenantId.IsEmpty || shipmentId == Guid.Empty)
        {
            return null;
        }

        var now = timeProvider.GetUtcNow();
        await using var tx = await dbRouter.BeginTransactionAsync(tenantId, ct).ConfigureAwait(false);

        const string selectSql = """
            SELECT status, tracking_number
            FROM shipments
            WHERE tenant_id = @TenantId AND shipment_id = @ShipmentId
            FOR UPDATE;
            """;

        var current = await tx.Connection.QuerySingleOrDefaultAsync<(string Status, string? TrackingNumber)?>(
            new CommandDefinition(selectSql, new { TenantId = tenantId.Value, ShipmentId = shipmentId }, tx.Transaction, cancellationToken: ct))
            .ConfigureAwait(false);

        if (current is null)
        {
            return null;
        }

        var nextStatus = current.Value.Status switch
        {
            "PENDING" or "RETRY_SCHEDULED" or "FAILED_PERMANENT" => "CANCELLED",
            "CREATED" when !string.IsNullOrWhiteSpace(current.Value.TrackingNumber) => "CANCEL_PENDING",
            "CANCELLED" or "CANCEL_PENDING" => current.Value.Status,
            _ => throw new InvalidOperationException($"Shipment in status '{current.Value.Status}' cannot be cancelled right now."),
        };

        const string updateSql = """
            UPDATE shipments
            SET status = @NextStatus,
                next_attempt_at = @Now,
                updated_at = @Now
            WHERE tenant_id = @TenantId AND shipment_id = @ShipmentId;
            """;

        await tx.Connection.ExecuteAsync(
            new CommandDefinition(updateSql, new
            {
                TenantId = tenantId.Value,
                ShipmentId = shipmentId,
                NextStatus = nextStatus,
                Now = now,
            }, tx.Transaction, cancellationToken: ct)).ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return await GetShipmentAsync(tenantId, shipmentId, ct).ConfigureAwait(false);
    }

    public async Task<ShipmentLabelFile?> GetLabelFileAsync(TenantId tenantId, Guid shipmentId, CancellationToken ct = default)
    {
        if (tenantId.IsEmpty || shipmentId == Guid.Empty)
        {
            return null;
        }

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);

        const string sql = """
            SELECT label_storage_key, label_format, tracking_number
            FROM shipments
            WHERE tenant_id = @TenantId AND shipment_id = @ShipmentId;
            """;

        var row = await conn.QuerySingleOrDefaultAsync<(string? StorageKey, string LabelFormat, string? TrackingNumber)?>(
            new CommandDefinition(sql, new { TenantId = tenantId.Value, ShipmentId = shipmentId }, cancellationToken: ct))
            .ConfigureAwait(false);

        if (row is null || string.IsNullOrWhiteSpace(row.Value.StorageKey))
        {
            return null;
        }

        var bytes = await objectStorage.ReadAsync(tenantId, row.Value.StorageKey, ct).ConfigureAwait(false);
        if (bytes is null)
        {
            return null;
        }

        var isZpl = string.Equals(row.Value.LabelFormat, "ZPL", StringComparison.OrdinalIgnoreCase);
        var ext = isZpl ? "zpl" : "pdf";
        var contentType = isZpl ? "application/octet-stream" : "application/pdf";
        var safeTracking = string.IsNullOrWhiteSpace(row.Value.TrackingNumber)
            ? shipmentId.ToString("N")
            : row.Value.TrackingNumber;

        return new ShipmentLabelFile($"label-{safeTracking}.{ext}", contentType, bytes);
    }

    // -------------------------------------------------------------------------
    // Worker Store Operations (called via OmniHub.Api /internal/worker/shipments/*)
    // -------------------------------------------------------------------------

    public Task<ClaimedShipmentDto?> ClaimNextPendingShipmentAsync(string cellId, CancellationToken ct = default) =>
        ClaimByStatusAsync(cellId, ["PENDING", "RETRY_SCHEDULED"], "DISPATCHING", ct);

    public Task<ClaimedShipmentDto?> ClaimNextReconciliationShipmentAsync(string cellId, CancellationToken ct = default) =>
        ClaimByStatusAsync(cellId, ["RECONCILING"], "RECONCILING_ACTIVE", ct);

    public Task<ClaimedShipmentDto?> ClaimNextCancellationShipmentAsync(string cellId, CancellationToken ct = default) =>
        ClaimByStatusAsync(cellId, ["CANCEL_PENDING"], "CANCELLING", ct);

    private async Task<ClaimedShipmentDto?> ClaimByStatusAsync(
        string cellId,
        string[] sourceStatuses,
        string targetStatus,
        CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow();
        await using var conn = await dbRouter.OpenCellConnectionAsync(cellId, ct).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

        const string claimSql = """
            WITH candidate AS (
                SELECT shipment_id
                FROM shipments
                WHERE status = ANY(@SourceStatuses)
                  AND next_attempt_at <= @Now
                ORDER BY next_attempt_at ASC, created_at ASC
                LIMIT 1
                FOR UPDATE SKIP LOCKED
            )
            UPDATE shipments s
            SET status = @TargetStatus,
                attempt_count = s.attempt_count + 1,
                updated_at = @Now
            FROM candidate c
            WHERE s.shipment_id = c.shipment_id
            RETURNING
                s.shipment_id, s.tenant_id, s.order_id, s.carrier_code, s.channel_account_id,
                s.service_code, s.status, s.idempotency_key, s.tracking_number,
                s.label_format, s.label_paper_size, s.weight_kg, s.cod_amount, s.currency,
                s.pickup_point_id, s.recipient_name, s.recipient_street, s.recipient_city,
                s.recipient_county, s.recipient_postal_code, s.recipient_country,
                s.recipient_phone, s.recipient_email, s.channel_id, s.external_order_id,
                s.order_channel_account_id, s.notes, s.sender_override_json::TEXT AS sender_override_json;
            """;

        var row = await conn.QuerySingleOrDefaultAsync<ClaimedShipmentRow>(
            new CommandDefinition(claimSql, new
            {
                SourceStatuses = sourceStatuses,
                TargetStatus = targetStatus,
                Now = now,
            }, tx, cancellationToken: ct)).ConfigureAwait(false);

        if (row is null)
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return null;
        }

        const string parcelSummarySql = """
            SELECT
                COUNT(*)::INT AS parcel_count,
                MAX(length_cm) AS length_cm,
                MAX(width_cm) AS width_cm,
                MAX(height_cm) AS height_cm,
                STRING_AGG(contents, ', ') AS contents
            FROM shipment_parcels
            WHERE tenant_id = @TenantId AND shipment_id = @ShipmentId;
            """;

        var parcelSummary = await conn.QuerySingleAsync<(int ParcelCount, decimal? LengthCm, decimal? WidthCm, decimal? HeightCm, string? Contents)>(
            new CommandDefinition(parcelSummarySql, new { TenantId = row.tenant_id, ShipmentId = row.shipment_id }, tx, cancellationToken: ct))
            .ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);

        return new ClaimedShipmentDto(
            row.shipment_id,
            new TenantId(row.tenant_id),
            row.order_id,
            row.carrier_code,
            row.channel_account_id,
            row.service_code,
            row.status,
            row.idempotency_key,
            row.tracking_number,
            row.label_format,
            row.label_paper_size,
            row.weight_kg,
            Math.Max(1, parcelSummary.ParcelCount),
            parcelSummary.LengthCm,
            parcelSummary.WidthCm,
            parcelSummary.HeightCm,
            parcelSummary.Contents,
            row.cod_amount,
            row.currency,
            row.pickup_point_id,
            row.recipient_name,
            row.recipient_street,
            row.recipient_city,
            row.recipient_county,
            row.recipient_postal_code,
            row.recipient_country,
            row.recipient_phone,
            row.recipient_email,
            row.channel_id,
            row.external_order_id,
            row.order_channel_account_id,
            row.notes,
            row.sender_override_json);
    }

    public async Task<ShipmentDto?> CompleteShipmentAsync(CompleteShipmentCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.TenantId.IsEmpty)
        {
            throw new UnauthorizedAccessException("TenantId is required.");
        }

        string? storageKey = null;
        if (command.LabelBytes is { Length: > 0 })
        {
            var isZpl = string.Equals(command.LabelFormat, "ZPL", StringComparison.OrdinalIgnoreCase);
            var ext = isZpl ? "zpl" : "pdf";
            var contentType = isZpl ? "application/octet-stream" : "application/pdf";
            storageKey = await objectStorage.SaveAsync(
                command.TenantId,
                $"labels/{command.ShipmentId:D}.{ext}",
                command.LabelBytes,
                contentType,
                ct).ConfigureAwait(false);
        }

        var now = timeProvider.GetUtcNow();
        await using var tx = await dbRouter.BeginTransactionAsync(command.TenantId, ct).ConfigureAwait(false);

        const string updateSql = """
            UPDATE shipments
            SET status = 'CREATED',
                tracking_number = @TrackingNumber,
                carrier_ref = @CarrierRef,
                label_format = @LabelFormat,
                label_storage_key = COALESCE(@StorageKey, label_storage_key),
                channel_notified_at = CASE WHEN @ChannelNotified THEN @Now ELSE channel_notified_at END,
                safe_error_message = NULL,
                updated_at = @Now
            WHERE tenant_id = @TenantId AND shipment_id = @ShipmentId
            RETURNING order_id, carrier_code;
            """;

        var updated = await tx.Connection.QuerySingleOrDefaultAsync<(Guid OrderId, string CarrierCode)?>(
            new CommandDefinition(updateSql, new
            {
                TenantId = command.TenantId.Value,
                command.ShipmentId,
                command.TrackingNumber,
                command.CarrierRef,
                LabelFormat = command.LabelFormat.Trim().ToUpperInvariant(),
                StorageKey = storageKey,
                command.ChannelNotified,
                Now = now,
            }, tx.Transaction, cancellationToken: ct)).ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);

        if (updated is null)
        {
            return null;
        }

        await orderIntake.AttachShipmentAsync(
            command.TenantId,
            updated.Value.OrderId,
            updated.Value.CarrierCode,
            command.TrackingNumber,
            ct).ConfigureAwait(false);

        return await GetShipmentAsync(command.TenantId, command.ShipmentId, ct).ConfigureAwait(false);
    }

    public async Task<ShipmentDto?> MarkReconcilingAsync(
        TenantId tenantId,
        Guid shipmentId,
        string diagnosticReason,
        CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow();
        var nextCheck = now.AddSeconds(5);

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        await conn.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE shipments
                SET status = 'RECONCILING',
                    safe_error_message = @Reason,
                    next_attempt_at = @NextCheck,
                    updated_at = @Now
                WHERE tenant_id = @TenantId AND shipment_id = @ShipmentId;
                """,
                new
                {
                    TenantId = tenantId.Value,
                    ShipmentId = shipmentId,
                    Reason = Truncate(diagnosticReason, 300),
                    NextCheck = nextCheck,
                    Now = now,
                }, cancellationToken: ct)).ConfigureAwait(false);

        return await GetShipmentAsync(tenantId, shipmentId, ct).ConfigureAwait(false);
    }

    public async Task<ShipmentDto?> MarkRetryScheduledAsync(
        TenantId tenantId,
        Guid shipmentId,
        TimeSpan retryAfter,
        string reason,
        CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow();
        var clampedDelay = retryAfter < TimeSpan.FromSeconds(2) ? TimeSpan.FromSeconds(2) : retryAfter;
        var nextAttempt = now.Add(clampedDelay);

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        await conn.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE shipments
                SET status = 'RETRY_SCHEDULED',
                    safe_error_message = @Reason,
                    next_attempt_at = @NextAttempt,
                    updated_at = @Now
                WHERE tenant_id = @TenantId AND shipment_id = @ShipmentId;
                """,
                new
                {
                    TenantId = tenantId.Value,
                    ShipmentId = shipmentId,
                    Reason = Truncate(reason, 300),
                    NextAttempt = nextAttempt,
                    Now = now,
                }, cancellationToken: ct)).ConfigureAwait(false);

        return await GetShipmentAsync(tenantId, shipmentId, ct).ConfigureAwait(false);
    }

    public async Task<ShipmentDto?> MarkFailedPermanentAsync(
        TenantId tenantId,
        Guid shipmentId,
        string safeErrorMessage,
        CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow();

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        await conn.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE shipments
                SET status = 'FAILED_PERMANENT',
                    safe_error_message = @SafeErrorMessage,
                    updated_at = @Now
                WHERE tenant_id = @TenantId AND shipment_id = @ShipmentId;
                """,
                new
                {
                    TenantId = tenantId.Value,
                    ShipmentId = shipmentId,
                    SafeErrorMessage = Truncate(safeErrorMessage, 300),
                    Now = now,
                }, cancellationToken: ct)).ConfigureAwait(false);

        return await GetShipmentAsync(tenantId, shipmentId, ct).ConfigureAwait(false);
    }

    public async Task<ShipmentDto?> CompleteCancellationAsync(
        TenantId tenantId,
        Guid shipmentId,
        bool cancelled,
        string? safeErrorMessage,
        CancellationToken ct = default)
    {
        var now = timeProvider.GetUtcNow();
        var nextStatus = cancelled ? "CANCELLED" : "CREATED";

        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        await conn.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE shipments
                SET status = @NextStatus,
                    safe_error_message = @SafeErrorMessage,
                    updated_at = @Now
                WHERE tenant_id = @TenantId AND shipment_id = @ShipmentId;
                """,
                new
                {
                    TenantId = tenantId.Value,
                    ShipmentId = shipmentId,
                    NextStatus = nextStatus,
                    SafeErrorMessage = safeErrorMessage is null ? null : Truncate(safeErrorMessage, 300),
                    Now = now,
                }, cancellationToken: ct)).ConfigureAwait(false);

        return await GetShipmentAsync(tenantId, shipmentId, ct).ConfigureAwait(false);
    }

    private static async Task<Dictionary<Guid, IReadOnlyList<ShipmentParcelDto>>> LoadParcelsAsync(
        System.Data.Common.DbConnection conn,
        TenantId tenantId,
        Guid[] shipmentIds,
        CancellationToken ct)
    {
        const string sql = """
            SELECT parcel_id, shipment_id, sequence_number, weight_kg, length_cm, width_cm, height_cm, contents
            FROM shipment_parcels
            WHERE tenant_id = @TenantId AND shipment_id = ANY(@ShipmentIds)
            ORDER BY sequence_number ASC;
            """;

        var rows = await conn.QueryAsync<ParcelRow>(
            new CommandDefinition(sql, new { TenantId = tenantId.Value, ShipmentIds = shipmentIds }, cancellationToken: ct))
            .ConfigureAwait(false);

        return rows
            .GroupBy(r => r.shipment_id)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<ShipmentParcelDto>)g
                    .Select(r => new ShipmentParcelDto(
                        r.parcel_id,
                        r.sequence_number,
                        r.weight_kg,
                        r.length_cm,
                        r.width_cm,
                        r.height_cm,
                        r.contents))
                    .ToArray());
    }

    private static ShipmentDto ToDto(ShipmentRow r, IReadOnlyList<ShipmentParcelDto> parcels)
    {
        var hasLabel = !string.IsNullOrWhiteSpace(r.label_storage_key);
        return new(
            r.shipment_id,
            r.order_id,
            r.carrier_code,
            r.channel_account_id,
            r.service_code,
            r.status,
            r.idempotency_key,
            r.tracking_number,
            r.carrier_ref,
            r.label_format,
            r.label_paper_size,
            hasLabel,
            r.weight_kg,
            r.cod_amount,
            r.currency,
            r.pickup_point_id,
            r.channel_id,
            r.external_order_id,
            r.order_channel_account_id,
            r.channel_notified_at.HasValue,
            r.safe_error_message,
            r.attempt_count,
            r.created_at,
            r.updated_at,
            parcels,
            ComputeAllowedActions(r.status, hasLabel, r.tracking_number));
    }

    private static IReadOnlyList<OperationalAffordance> ComputeAllowedActions(
        string status,
        bool hasLabel,
        string? trackingNumber) => status switch
    {
        "PENDING" or "RETRY_SCHEDULED" =>
        [
            new("wait_dispatch", "Shipment is queued for asynchronous carrier label creation."),
            new("cancel_shipment", "Cancel shipment before label creation completes."),
        ],
        "DISPATCHING" =>
        [
            new("wait_dispatch", "Carrier booking is currently in progress; do not create a duplicate shipment.", Blocked: true, BlockedReason: "Carrier request in flight."),
        ],
        "RECONCILING" or "RECONCILING_ACTIVE" =>
        [
            new("wait_reconciliation", "Carrier timed out; reconciling by idempotency key. Never create a duplicate shipment.", Blocked: true, BlockedReason: "UncertainTimeout reconciliation active (ADR-003)."),
        ],
        "CREATED" =>
        [
            .. (hasLabel ? [new OperationalAffordance("download_label", "Download the generated PDF/ZPL shipping label.")] : Array.Empty<OperationalAffordance>()),
            .. (!string.IsNullOrWhiteSpace(trackingNumber) ? [new OperationalAffordance("cancel_shipment", "Request carrier label cancellation.")] : Array.Empty<OperationalAffordance>()),
        ],
        "CANCEL_PENDING" or "CANCELLING" =>
        [
            new("wait_cancellation", "Carrier label cancellation is in progress.", Blocked: true, BlockedReason: "Cancellation request in flight."),
        ],
        "FAILED_PERMANENT" =>
        [
            new("fix_and_recreate_shipment", "Inspect safeErrorMessage, fix recipient/parcel fields, and submit a new shipment with a new idempotencyKey."),
            new("cancel_shipment", "Archive this failed shipment."),
        ],
        _ => [],
    };

    private static string? FirstNonEmpty(params string?[] candidates) =>
        candidates.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))?.Trim();

    private static string Truncate(string value, int maxLen) =>
        DiagnosticSanitizer.SanitizeDiagnosticText(value, maxLen);

    private sealed class ShipmentRow
    {
        public Guid shipment_id { get; init; }
        public Guid order_id { get; init; }
        public string carrier_code { get; init; } = string.Empty;
        public string channel_account_id { get; init; } = string.Empty;
        public string service_code { get; init; } = string.Empty;
        public string status { get; init; } = string.Empty;
        public string idempotency_key { get; init; } = string.Empty;
        public string? tracking_number { get; init; }
        public string? carrier_ref { get; init; }
        public string label_format { get; init; } = "PDF";
        public string label_paper_size { get; init; } = "A6";
        public string? label_storage_key { get; init; }
        public decimal weight_kg { get; init; }
        public decimal cod_amount { get; init; }
        public string currency { get; init; } = "RON";
        public string? pickup_point_id { get; init; }
        public string? channel_id { get; init; }
        public string? external_order_id { get; init; }
        public string? order_channel_account_id { get; init; }
        public DateTimeOffset? channel_notified_at { get; init; }
        public string? safe_error_message { get; init; }
        public int attempt_count { get; init; }
        public DateTimeOffset created_at { get; init; }
        public DateTimeOffset updated_at { get; init; }
    }

    private sealed class ClaimedShipmentRow
    {
        public Guid shipment_id { get; init; }
        public Guid tenant_id { get; init; }
        public Guid order_id { get; init; }
        public string carrier_code { get; init; } = string.Empty;
        public string channel_account_id { get; init; } = string.Empty;
        public string service_code { get; init; } = string.Empty;
        public string status { get; init; } = string.Empty;
        public string idempotency_key { get; init; } = string.Empty;
        public string? tracking_number { get; init; }
        public string label_format { get; init; } = "PDF";
        public string label_paper_size { get; init; } = "A6";
        public decimal weight_kg { get; init; }
        public decimal cod_amount { get; init; }
        public string currency { get; init; } = "RON";
        public string? pickup_point_id { get; init; }
        public string recipient_name { get; init; } = string.Empty;
        public string recipient_street { get; init; } = string.Empty;
        public string recipient_city { get; init; } = string.Empty;
        public string? recipient_county { get; init; }
        public string recipient_postal_code { get; init; } = string.Empty;
        public string recipient_country { get; init; } = "RO";
        public string? recipient_phone { get; init; }
        public string? recipient_email { get; init; }
        public string? channel_id { get; init; }
        public string? external_order_id { get; init; }
        public string? order_channel_account_id { get; init; }
        public string? notes { get; init; }
        public string? sender_override_json { get; init; }
    }

    private sealed class ParcelRow
    {
        public Guid parcel_id { get; init; }
        public Guid shipment_id { get; init; }
        public int sequence_number { get; init; }
        public decimal weight_kg { get; init; }
        public decimal? length_cm { get; init; }
        public decimal? width_cm { get; init; }
        public decimal? height_cm { get; init; }
        public string? contents { get; init; }
    }
}
