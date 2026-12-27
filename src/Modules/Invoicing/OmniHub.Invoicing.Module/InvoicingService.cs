using Dapper;
using OmniHub.Invoicing.Contracts;
using OmniHub.Platform.Abstractions;
using OmniHub.Platform.Data;

namespace OmniHub.Invoicing.Module;

internal sealed class InvoicingService(
    ITenantDbRouter dbRouter,
    TimeProvider timeProvider) : IInvoicingService
{
    public async Task<InvoiceDto> IssueInvoiceAsync(IssueInvoiceCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.TenantId.IsEmpty)
        {
            throw new ArgumentException("TenantId cannot be empty.", nameof(command));
        }

        if (string.IsNullOrWhiteSpace(command.Series) || command.Series.Trim().Length > 16 || string.IsNullOrWhiteSpace(command.IdempotencyKey))
        {
            throw new ArgumentException("Series (1-16 chars) and IdempotencyKey are required.", nameof(command));
        }

        if (string.IsNullOrWhiteSpace(command.Currency) || command.Currency.Trim().Length != 3)
        {
            throw new ArgumentException("Currency must be a 3-letter ISO code.", nameof(command));
        }

        if (command.NetTotal < 0 || command.VatRate < 0 || command.VatRate > 1)
        {
            throw new ArgumentOutOfRangeException(nameof(command), "Invalid net total or VAT rate.");
        }

        var series = command.Series.Trim().ToUpperInvariant();
        var currency = command.Currency.Trim().ToUpperInvariant();
        var now = timeProvider.GetUtcNow();
        var fiscalYear = now.Year;

        await using var tx = await dbRouter.BeginTransactionAsync(command.TenantId, ct).ConfigureAwait(false);

        // Lock per-tenant counter row FIRST so concurrent retries and parallel invoices serialize without sequence gaps.
        var existing = await tx.Connection.QuerySingleOrDefaultAsync<InvoiceRow>(
            new CommandDefinition(
                """
                SELECT invoice_id AS InvoiceId, order_id AS OrderId, invoice_number AS InvoiceNumber,
                       sequence_number AS SequenceNumber, net_total AS NetTotal, vat_rate AS VatRate,
                       vat_total AS VatTotal, gross_total AS GrossTotal, currency AS Currency, issued_at AS IssuedAt
                FROM invoicing_invoices
                WHERE tenant_id = @TenantId AND idempotency_key = @IdempotencyKey;
                """,
                new { TenantId = command.TenantId.Value, command.IdempotencyKey },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        if (existing is not null)
        {
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return Map(existing);
        }

        var nextSeq = await tx.Connection.QuerySingleAsync<long>(
            new CommandDefinition(
                """
                INSERT INTO invoicing_counters (tenant_id, series, fiscal_year, last_number)
                VALUES (@TenantId, @Series, @FiscalYear, 1)
                ON CONFLICT (tenant_id, series, fiscal_year)
                DO UPDATE SET last_number = invoicing_counters.last_number + 1
                RETURNING last_number;
                """,
                new { TenantId = command.TenantId.Value, Series = series, FiscalYear = fiscalYear },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        // Re-check idempotency after acquiring the counter lock in case a concurrent duplicate raced ahead.
        var raced = await tx.Connection.QuerySingleOrDefaultAsync<InvoiceRow>(
            new CommandDefinition(
                """
                SELECT invoice_id AS InvoiceId, order_id AS OrderId, invoice_number AS InvoiceNumber,
                       sequence_number AS SequenceNumber, net_total AS NetTotal, vat_rate AS VatRate,
                       vat_total AS VatTotal, gross_total AS GrossTotal, currency AS Currency, issued_at AS IssuedAt
                FROM invoicing_invoices
                WHERE tenant_id = @TenantId AND idempotency_key = @IdempotencyKey;
                """,
                new { TenantId = command.TenantId.Value, command.IdempotencyKey },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        if (raced is not null)
        {
            await tx.RollbackAsync(ct).ConfigureAwait(false);
            return Map(raced);
        }

        var vatTotal = Math.Round(command.NetTotal * command.VatRate, 4, MidpointRounding.AwayFromZero);
        var grossTotal = command.NetTotal + vatTotal;
        var invoiceNumber = $"{series}/{fiscalYear}/{nextSeq:D6}";
        var invoiceId = Guid.CreateVersion7();

        var inserted = await tx.Connection.QuerySingleAsync<InvoiceRow>(
            new CommandDefinition(
                """
                INSERT INTO invoicing_invoices (
                    invoice_id, tenant_id, order_id, series, fiscal_year, sequence_number,
                    invoice_number, net_total, vat_rate, vat_total, gross_total, currency,
                    idempotency_key, issued_at
                )
                VALUES (
                    @InvoiceId, @TenantId, @OrderId, @Series, @FiscalYear, @SequenceNumber,
                    @InvoiceNumber, @NetTotal, @VatRate, @VatTotal, @GrossTotal, @Currency,
                    @IdempotencyKey, @IssuedAt
                )
                RETURNING invoice_id AS InvoiceId, order_id AS OrderId, invoice_number AS InvoiceNumber,
                          sequence_number AS SequenceNumber, net_total AS NetTotal, vat_rate AS VatRate,
                          vat_total AS VatTotal, gross_total AS GrossTotal, currency AS Currency, issued_at AS IssuedAt;
                """,
                new
                {
                    InvoiceId = invoiceId,
                    TenantId = command.TenantId.Value,
                    command.OrderId,
                    Series = series,
                    FiscalYear = fiscalYear,
                    SequenceNumber = nextSeq,
                    InvoiceNumber = invoiceNumber,
                    command.NetTotal,
                    command.VatRate,
                    VatTotal = vatTotal,
                    GrossTotal = grossTotal,
                    Currency = currency,
                    command.IdempotencyKey,
                    IssuedAt = now,
                },
                tx.Transaction,
                cancellationToken: ct)).ConfigureAwait(false);

        await tx.CommitAsync(ct).ConfigureAwait(false);
        return Map(inserted);
    }

    public async Task<IReadOnlyList<InvoiceDto>> ListInvoicesAsync(TenantId tenantId, CancellationToken ct = default)
    {
        await using var conn = await dbRouter.OpenConnectionAsync(tenantId, ct).ConfigureAwait(false);
        var rows = await conn.QueryAsync<InvoiceRow>(
            new CommandDefinition(
                """
                SELECT invoice_id AS InvoiceId, order_id AS OrderId, invoice_number AS InvoiceNumber,
                       sequence_number AS SequenceNumber, net_total AS NetTotal, vat_rate AS VatRate,
                       vat_total AS VatTotal, gross_total AS GrossTotal, currency AS Currency, issued_at AS IssuedAt
                FROM invoicing_invoices
                WHERE tenant_id = @TenantId
                ORDER BY issued_at DESC
                LIMIT 200;
                """,
                new { TenantId = tenantId.Value },
                cancellationToken: ct)).ConfigureAwait(false);

        return rows.Select(Map).ToArray();
    }

    private static InvoiceDto Map(InvoiceRow r) => new(
        r.InvoiceId,
        r.OrderId,
        r.InvoiceNumber,
        r.SequenceNumber,
        r.NetTotal,
        r.VatRate,
        r.VatTotal,
        r.GrossTotal,
        r.Currency,
        new DateTimeOffset(DateTime.SpecifyKind(r.IssuedAt, DateTimeKind.Utc)));

    private sealed record InvoiceRow(
        Guid InvoiceId,
        Guid OrderId,
        string InvoiceNumber,
        long SequenceNumber,
        decimal NetTotal,
        decimal VatRate,
        decimal VatTotal,
        decimal GrossTotal,
        string Currency,
        DateTime IssuedAt);
}
