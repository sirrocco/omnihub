---
trigger: model_decision
description: "Apply whenever designing, writing, reviewing, or testing inventory stock, reservations, FIFO/FEFO batches, PostgreSQL migrations, outbox events, or Dapper SQL CTEs."
---

# InventoryLedger & PostgreSQL Rules (ADR-002)

1. **Global Lock Hierarchy (Deadlock Prevention):**
   Every transactional write must acquire locks in this exact order:
   1) `idempotency_keys` (`INSERT ... ON CONFLICT DO NOTHING`)
   2) `inventory_balances` (`SELECT ... FOR UPDATE`, strictly ordered by `warehouse_id ASC, sku_id ASC`)
   3) `inventory_reservations`
   4) `inventory_cost_layers` (FIFO: `received_at ASC, layer_id ASC`; FEFO: `expiry_date ASC NULLS LAST, received_at ASC, layer_id ASC`)

2. **Append-Only Truth:**
   - Never mutate `inventory_balances` without writing matching `on_hand_delta` / `reserved_delta` rows to `inventory_ledger` and a `StockChanged` event (with `coalesce_key`) to `outbox_events` in the same ACID commit.
   - Keep `CHECK (on_hand_qty >= 0 AND reserved_qty >= 0 AND on_hand_qty >= reserved_qty)` and the immutability trigger on `inventory_ledger`.

3. **Zero External I/O Under Lock:**
   - Never make HTTP calls or publish directly to message brokers inside an open PostgreSQL transaction. Keep lock hold times under 5 ms using set-based SQL CTEs (1–2 round trips max).

4. **Define Errors Out of Existence (APOSD):**
   - `ReleaseAsync()` on an already-released order and duplicate `CommitPickAsync()` scanner retries (same `idempotency_key`) must return a clean idempotent result—never throw exceptions up to callers.

5. **Real-DB Tests Required:**
   - All SQL queries and concurrency paths must be verified with `Testcontainers` against PostgreSQL, including concurrent multi-SKU reservation deadlock tests.
