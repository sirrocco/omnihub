import { Component, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { InventoryBalanceSnapshot, OmniHubApiClient } from '../../core/omnihub-api.client';

@Component({
  selector: 'app-inventory-page',
  standalone: true,
  imports: [CommonModule, FormsModule],
  template: `
    <section class="page">
      <header class="page-header">
        <div>
          <h1>Inventory &amp; Ledger</h1>
          <p class="subtitle">Append-only stock receiving with FIFO/FEFO cost layers and live balances (ADR-002).</p>
        </div>
      </header>

      <div class="split-layout">
        <form class="card stack" (ngSubmit)="submitReceive()">
          <h2>Receive Stock</h2>
          <label class="field">
            <span>Warehouse ID</span>
            <input name="warehouseId" [(ngModel)]="warehouseId" required />
          </label>
          <label class="field">
            <span>Bin ID</span>
            <input name="binId" [(ngModel)]="binId" required />
          </label>
          <label class="field">
            <span>SKU ID</span>
            <input name="skuId" [(ngModel)]="skuId" required />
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
          <button type="submit" class="btn primary">Receive Into Ledger</button>
          @if (statusMessage()) {
            <p class="muted">{{ statusMessage() }}</p>
          }
        </form>

        <div class="card stack">
          <h2>Live Balance</h2>
          @if (balance(); as b) {
            <dl class="metrics">
              <div><dt>On Hand</dt><dd>{{ b.onHandQty }}</dd></div>
              <div><dt>Reserved</dt><dd>{{ b.reservedQty }}</dd></div>
              <div><dt>Available</dt><dd>{{ b.availableQty }}</dd></div>
              <div><dt>Version</dt><dd>v{{ b.version }}</dd></div>
            </dl>
          } @else {
            <p class="muted">Receive stock or look up a (warehouse, SKU) pair to inspect live balance.</p>
          }
        </div>
      </div>
    </section>
  `,
})
export class InventoryPageComponent {
  private readonly api = inject(OmniHubApiClient);

  warehouseId = '';
  binId = '';
  skuId = '';
  quantity = 10;
  unitCost = 9.99;

  readonly balance = signal<InventoryBalanceSnapshot | null>(null);
  readonly statusMessage = signal('');

  submitReceive(): void {
    const key = `ui-recv-${Date.now()}`;
    this.api.receiveStock({
      warehouseId: this.warehouseId,
      binId: this.binId,
      skuId: this.skuId,
      quantity: this.quantity,
      unitCost: this.unitCost,
      currency: 'USD',
      idempotencyKey: key,
    }).subscribe({
      next: () => {
        this.statusMessage.set('Received into ledger.');
        this.api.getBalance(this.warehouseId, this.skuId).subscribe({
          next: (b) => this.balance.set(b),
        });
      },
      error: () => this.statusMessage.set('Failed to receive stock (verify tenant & UUIDs).'),
    });
  }
}
