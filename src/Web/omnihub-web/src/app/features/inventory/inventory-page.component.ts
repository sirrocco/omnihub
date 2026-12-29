import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import {
  InventoryBalanceSnapshot,
  InventoryLedgerEntryDto,
  InventorySummaryDto,
  OmniHubApiClient,
  SkuDto,
} from '../../core/omnihub-api.client';

const DEFAULT_WAREHOUSE_ID = '00000000-0000-0000-0000-000000000001';
const DEFAULT_BIN_ID = '00000000-0000-0000-0000-000000000001';

@Component({
  selector: 'app-inventory-page',
  standalone: true,
  imports: [CommonModule, FormsModule],
  template: `
    <section class="page">
      <header class="page-header">
        <div>
          <h1>Inventory &amp; Ledger</h1>
          <p class="subtitle">Live warehouse balances, FIFO/FEFO stock receiving, adjustments, and immutable audit ledger (ADR-002).</p>
        </div>
        <button type="button" class="btn secondary" (click)="refreshAll()">Refresh</button>
      </header>

      @if (summary(); as s) {
        <div class="kpi-grid">
          <div class="card kpi">
            <span class="kpi-label">Tracked SKUs</span>
            <strong class="kpi-val">{{ s.totalSkus | number }}</strong>
          </div>
          <div class="card kpi">
            <span class="kpi-label">Total On Hand</span>
            <strong class="kpi-val">{{ s.totalOnHand | number }}</strong>
          </div>
          <div class="card kpi">
            <span class="kpi-label">Reserved</span>
            <strong class="kpi-val" style="color: #b45309;">{{ s.totalReserved | number }}</strong>
          </div>
          <div class="card kpi">
            <span class="kpi-label">Available</span>
            <strong class="kpi-val" style="color: #15803d;">{{ s.totalAvailable | number }}</strong>
          </div>
          <div class="card kpi">
            <span class="kpi-label">Low Stock (&le;5)</span>
            <strong class="kpi-val">{{ s.lowStockSkus | number }}</strong>
          </div>
          <div class="card kpi">
            <span class="kpi-label">Out of Stock</span>
            <strong class="kpi-val" style="color: #b91c1c;">{{ s.outOfStockSkus | number }}</strong>
          </div>
        </div>
      }

      <div class="split-layout">
        <div class="card stack">
          <div class="toolbar">
            <div class="filters" role="group" aria-label="Stock balance filters">
              @for (f of filterOptions; track f.id) {
                <button
                  type="button"
                  class="chip"
                  [class.active]="activeFilter() === f.id"
                  (click)="selectFilter(f.id)">
                  {{ f.label }}
                </button>
              }
            </div>
            <input
              type="search"
              class="search-box"
              placeholder="Filter loaded SKUs by code or name..."
              [ngModel]="searchTerm()"
              (ngModelChange)="searchTerm.set($event)" />
          </div>

          <table>
            <thead>
              <tr>
                <th>SKU / Product</th>
                <th>On Hand</th>
                <th>Reserved</th>
                <th>Available</th>
                <th>Ver</th>
              </tr>
            </thead>
            <tbody>
              @for (row of filteredBalances(); track row.warehouseId + ':' + row.skuId) {
                <tr
                  (click)="selectBalance(row)"
                  [class.selected]="selectedBalance()?.skuId === row.skuId && selectedBalance()?.warehouseId === row.warehouseId"
                  style="cursor: pointer;">
                  <td>
                    @let sku = skuLookup().get(row.skuId);
                    <div><strong>{{ sku?.skuCode || row.skuId }}</strong></div>
                    @if (sku?.name) {
                      <div class="muted" style="font-size: 0.78rem; max-width: 340px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis;">
                        {{ sku!.name }}
                      </div>
                    }
                  </td>
                  <td>{{ row.onHandQty }}</td>
                  <td>
                    @if (row.reservedQty > 0) {
                      <span class="badge" style="background: #fef3c7; color: #92400e;">{{ row.reservedQty }}</span>
                    } @else {
                      <span class="muted">0</span>
                    }
                  </td>
                  <td>
                    <strong [style.color]="row.availableQty === 0 ? '#b91c1c' : row.availableQty <= 5 ? '#b45309' : '#15803d'">
                      {{ row.availableQty }}
                    </strong>
                  </td>
                  <td class="muted">v{{ row.version }}</td>
                </tr>
              } @empty {
                <tr><td colspan="5" class="muted">No stock balances match this filter.</td></tr>
              }
            </tbody>
          </table>

          <div class="actions" style="justify-content: space-between; align-items: center;">
            <span class="muted" style="font-size: 0.8rem;">
              Showing {{ offset() + 1 }}–{{ offset() + balances().length }} (page size {{ pageSize }})
            </span>
            <div class="actions">
              <button type="button" class="btn secondary" [disabled]="offset() === 0" (click)="prevPage()">← Prev</button>
              <button type="button" class="btn secondary" [disabled]="balances().length < pageSize" (click)="nextPage()">Next →</button>
            </div>
          </div>
        </div>

        <aside class="card detail-panel stack">
          @if (selectedBalance(); as b) {
            @let selSku = skuLookup().get(b.skuId);
            <div>
              <h2 style="margin: 0;">{{ selSku?.skuCode || 'Selected SKU' }}</h2>
              @if (selSku?.name) {
                <p class="muted" style="margin: 0.2rem 0 0; font-size: 0.85rem;">{{ selSku!.name }}</p>
              }
              <small class="muted">SKU ID: <code>{{ b.skuId }}</code></small>
            </div>

            <dl class="metrics">
              <div><dt>On Hand</dt><dd>{{ b.onHandQty }}</dd></div>
              <div><dt>Reserved</dt><dd>{{ b.reservedQty }}</dd></div>
              <div><dt>Available</dt><dd>{{ b.availableQty }}</dd></div>
              <div><dt>Version</dt><dd>v{{ b.version }}</dd></div>
            </dl>
          } @else {
            <div>
              <h2 style="margin: 0;">Stock Actions &amp; Ledger</h2>
              <p class="muted" style="margin: 0.25rem 0 0; font-size: 0.85rem;">
                Click any SKU row to inspect its immutable ledger trail and pre-fill Receive / Adjust forms.
              </p>
            </div>
          }

          <div class="tabs-inline">
            <button type="button" class="chip" [class.active]="actionTab() === 'ledger'" (click)="actionTab.set('ledger')">
              Audit Ledger ({{ ledgerEntries().length }})
            </button>
            <button type="button" class="chip" [class.active]="actionTab() === 'receive'" (click)="actionTab.set('receive')">
              + Receive Stock
            </button>
            <button type="button" class="chip" [class.active]="actionTab() === 'adjust'" (click)="actionTab.set('adjust')">
              ± Adjust Stock
            </button>
          </div>

          @if (statusMessage()) {
            <p class="alert" [class.warning]="statusError()" style="margin: 0;">{{ statusMessage() }}</p>
          }

          @if (actionTab() === 'ledger') {
            <div class="stack" style="gap: 0.5rem;">
              @for (entry of ledgerEntries(); track entry.ledgerId) {
                <div class="ledger-row">
                  <div style="display: flex; justify-content: space-between; align-items: center; gap: 0.5rem;">
                    <span class="badge">{{ entry.movementType }}</span>
                    <small class="muted">{{ entry.createdAt | date:'yyyy-MM-dd HH:mm:ss' }}</small>
                  </div>
                  <div style="font-size: 0.85rem; margin-top: 0.25rem;">
                    On Hand: <strong>{{ entry.onHandDelta >= 0 ? '+' + entry.onHandDelta : entry.onHandDelta }}</strong>
                    &middot; Reserved: <strong>{{ entry.reservedDelta >= 0 ? '+' + entry.reservedDelta : entry.reservedDelta }}</strong>
                    @if (entry.unitCost !== null && entry.unitCost !== undefined) {
                      &middot; {{ entry.unitCost | number:'1.2-2' }} {{ entry.currency }}
                    }
                  </div>
                  <small class="muted">
                    {{ entry.referenceType }}
                    @if (entry.referenceId) { · <code>{{ entry.referenceId }}</code> }
                  </small>
                </div>
              } @empty {
                <p class="muted">No ledger movements recorded yet.</p>
              }
            </div>
          }

          @if (actionTab() === 'receive') {
            <form class="stack" (ngSubmit)="submitReceive()">
              <label class="field">
                <span>SKU ID</span>
                <input name="skuId" [(ngModel)]="skuId" placeholder="Click a SKU row or paste SKU UUID" required />
              </label>
              <div class="row">
                <label class="field">
                  <span>Quantity</span>
                  <input type="number" name="quantity" [(ngModel)]="quantity" min="1" required />
                </label>
                <label class="field">
                  <span>Unit Cost</span>
                  <input type="number" name="unitCost" [(ngModel)]="unitCost" min="0" step="0.01" required />
                </label>
              </div>
              <div class="row">
                <label class="field">
                  <span>Currency</span>
                  <input name="currency" [(ngModel)]="currency" maxlength="3" required />
                </label>
                <label class="field">
                  <span>Warehouse ID</span>
                  <input name="warehouseId" [(ngModel)]="warehouseId" required />
                </label>
              </div>
              <button type="submit" class="btn primary">Receive Into Ledger</button>
            </form>
          }

          @if (actionTab() === 'adjust') {
            <form class="stack" (ngSubmit)="submitAdjust()">
              <label class="field">
                <span>SKU ID</span>
                <input name="adjustSkuId" [(ngModel)]="skuId" placeholder="Click a SKU row or paste SKU UUID" required />
              </label>
              <div class="row">
                <label class="field">
                  <span>Delta (+/- Qty)</span>
                  <input type="number" name="deltaQuantity" [(ngModel)]="deltaQuantity" required />
                </label>
                <label class="field">
                  <span>Reason</span>
                  <input name="adjustReason" [(ngModel)]="adjustReason" placeholder="Cycle count" required />
                </label>
              </div>
              <button type="submit" class="btn primary">Record Adjustment</button>
            </form>
          }
        </aside>
      </div>
    </section>
  `,
  styles: [`
    .kpi-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(140px, 1fr)); gap: 0.75rem; }
    .kpi { display: flex; flex-direction: column; gap: 0.25rem; padding: 0.9rem 1rem; }
    .kpi-label { font-size: 0.75rem; color: #64748b; text-transform: uppercase; letter-spacing: 0.04em; }
    .kpi-val { font-size: 1.35rem; }
    .toolbar { display: flex; flex-wrap: wrap; justify-content: space-between; gap: 0.75rem; align-items: center; }
    .search-box { padding: 0.4rem 0.65rem; border: 1px solid #cbd5e1; border-radius: 0.375rem; font-size: 0.85rem; min-width: 220px; }
    .tabs-inline { display: flex; gap: 0.4rem; flex-wrap: wrap; }
    .ledger-row { padding: 0.6rem 0.75rem; background: #f8fafc; border: 1px solid #e2e8f0; border-radius: 0.375rem; }
  `],
})
export class InventoryPageComponent implements OnInit {
  private readonly api = inject(OmniHubApiClient);

  readonly pageSize = 50;
  readonly filterOptions = [
    { id: 'all', label: 'All' },
    { id: 'reserved', label: 'Reserved' },
    { id: 'low', label: 'Low Stock' },
    { id: 'out_of_stock', label: 'Out of Stock' },
    { id: 'in_stock', label: 'In Stock' },
  ] as const;

  warehouseId = DEFAULT_WAREHOUSE_ID;
  binId = DEFAULT_BIN_ID;
  skuId = '';
  quantity = 10;
  unitCost = 10.0;
  currency = 'RON';
  deltaQuantity = 1;
  adjustReason = 'Cycle count';

  readonly summary = signal<InventorySummaryDto | null>(null);
  readonly balances = signal<InventoryBalanceSnapshot[]>([]);
  readonly skus = signal<SkuDto[]>([]);
  readonly selectedBalance = signal<InventoryBalanceSnapshot | null>(null);
  readonly ledgerEntries = signal<InventoryLedgerEntryDto[]>([]);
  readonly activeFilter = signal<string>('all');
  readonly offset = signal<number>(0);
  readonly searchTerm = signal<string>('');
  readonly actionTab = signal<'ledger' | 'receive' | 'adjust'>('ledger');
  readonly statusMessage = signal<string>('');
  readonly statusError = signal<boolean>(false);

  readonly skuLookup = computed(() => {
    const map = new Map<string, SkuDto>();
    for (const s of this.skus()) {
      map.set(s.skuId, s);
    }
    return map;
  });

  readonly filteredBalances = computed(() => {
    const q = this.searchTerm().trim().toLowerCase();
    if (!q) {
      return this.balances();
    }
    const lookup = this.skuLookup();
    return this.balances().filter((b) => {
      const sku = lookup.get(b.skuId);
      return (
        b.skuId.toLowerCase().includes(q) ||
        (sku?.skuCode?.toLowerCase().includes(q) ?? false) ||
        (sku?.name?.toLowerCase().includes(q) ?? false)
      );
    });
  });

  ngOnInit(): void {
    this.api.listSkus().subscribe({
      next: (items) => this.skus.set(items),
      error: () => {},
    });
    this.refreshAll();
  }

  refreshAll(): void {
    this.api.getInventorySummary().subscribe({
      next: (s) => this.summary.set(s),
      error: () => {},
    });
    this.loadBalances();
    this.loadLedger(this.selectedBalance()?.skuId);
  }

  loadBalances(): void {
    this.api.listInventoryBalances(this.activeFilter(), this.pageSize, this.offset()).subscribe({
      next: (rows) => this.balances.set(rows),
      error: () => {},
    });
  }

  loadLedger(skuId?: string): void {
    this.api.listInventoryLedger(skuId, 50).subscribe({
      next: (rows) => this.ledgerEntries.set(rows),
      error: () => {},
    });
  }

  selectFilter(filter: string): void {
    this.activeFilter.set(filter);
    this.offset.set(0);
    this.loadBalances();
  }

  prevPage(): void {
    const nextOffset = Math.max(0, this.offset() - this.pageSize);
    this.offset.set(nextOffset);
    this.loadBalances();
  }

  nextPage(): void {
    this.offset.set(this.offset() + this.pageSize);
    this.loadBalances();
  }

  selectBalance(row: InventoryBalanceSnapshot): void {
    this.selectedBalance.set(row);
    this.warehouseId = row.warehouseId;
    this.skuId = row.skuId;
    this.statusMessage.set('');
    this.loadLedger(row.skuId);
  }

  submitReceive(): void {
    const key = `ui-recv-${Date.now()}`;
    this.statusError.set(false);
    this.api
      .receiveStock({
        warehouseId: this.warehouseId || DEFAULT_WAREHOUSE_ID,
        binId: this.binId || DEFAULT_BIN_ID,
        skuId: this.skuId.trim(),
        quantity: this.quantity,
        unitCost: this.unitCost,
        currency: (this.currency || 'RON').toUpperCase(),
        idempotencyKey: key,
      })
      .subscribe({
        next: () => {
          this.statusMessage.set(`Received +${this.quantity} into ledger.`);
          this.refreshAll();
          this.api.getBalance(this.warehouseId || DEFAULT_WAREHOUSE_ID, this.skuId.trim()).subscribe({
            next: (b) => this.selectedBalance.set(b),
          });
        },
        error: () => {
          this.statusError.set(true);
          this.statusMessage.set('Failed to receive stock (verify SKU UUID & quantity).');
        },
      });
  }

  submitAdjust(): void {
    if (!this.deltaQuantity) {
      return;
    }
    const key = `ui-adj-${Date.now()}`;
    this.statusError.set(false);
    this.api
      .adjustStock({
        warehouseId: this.warehouseId || DEFAULT_WAREHOUSE_ID,
        skuId: this.skuId.trim(),
        deltaQuantity: this.deltaQuantity,
        reason: this.adjustReason.trim() || 'Manual adjustment',
        idempotencyKey: key,
      })
      .subscribe({
        next: () => {
          this.statusMessage.set(`Recorded adjustment (${this.deltaQuantity >= 0 ? '+' : ''}${this.deltaQuantity}).`);
          this.refreshAll();
          this.api.getBalance(this.warehouseId || DEFAULT_WAREHOUSE_ID, this.skuId.trim()).subscribe({
            next: (b) => this.selectedBalance.set(b),
          });
        },
        error: () => {
          this.statusError.set(true);
          this.statusMessage.set('Failed to record adjustment (check available stock / SKU UUID).');
        },
      });
  }
}
