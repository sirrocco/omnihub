import { Component, OnInit, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { OmniHubApiClient, SkuDto } from '../../core/omnihub-api.client';

@Component({
  selector: 'app-catalog-page',
  standalone: true,
  imports: [CommonModule, FormsModule],
  template: `
    <section class="page">
      <header class="page-header">
        <div>
          <h1>Catalog &amp; Channel Listing Map</h1>
          <p class="subtitle">Central PIM SKUs, bundles, and multi-channel offer mappings.</p>
        </div>
      </header>

      <div class="split-layout">
        <div class="stack">
          <form class="card stack" (ngSubmit)="createSku()">
            <h2>Add / Update SKU</h2>
            <label class="field">
              <span>SKU Code</span>
              <input name="skuCode" [(ngModel)]="skuCode" placeholder="e.g. MUG-RED-01" required />
            </label>
            <label class="field">
              <span>Name</span>
              <input name="name" [(ngModel)]="name" placeholder="Ceramic Red Mug" required />
            </label>
            <label class="field">
              <span>Barcode</span>
              <input name="barcode" [(ngModel)]="barcode" placeholder="5901234567890" />
            </label>
            <button type="submit" class="btn primary">Save SKU</button>
          </form>

          <form class="card stack" (ngSubmit)="mapListing()">
            <h2>Map Channel Listing</h2>
            <div class="row">
              <label class="field">
                <span>Channel</span>
                <select name="channelId" [(ngModel)]="channelId">
                  <option value="shopify">shopify</option>
                  <option value="vendure">vendure</option>
                  <option value="allegro">allegro</option>
                  <option value="sandbox-marketplace">sandbox-marketplace</option>
                </select>
              </label>
              <label class="field">
                <span>Pack Multiplier</span>
                <input type="number" name="packMultiplier" [(ngModel)]="packMultiplier" min="1" required />
              </label>
            </div>
            <label class="field">
              <span>External SKU (from marketplace order)</span>
              <input name="externalSku" [(ngModel)]="externalSku" placeholder="e.g. UNKNOWN-ITEM-99" required />
            </label>
            <label class="field">
              <span>External Listing / Offer ID</span>
              <input name="externalListingId" [(ngModel)]="externalListingId" placeholder="e.g. SHP-LIST-99" required />
            </label>
            <label class="field">
              <span>Internal Warehouse SKU</span>
              <select name="targetSkuId" [(ngModel)]="targetSkuId" required>
                <option value="">Select internal SKU…</option>
                @for (sku of skus(); track sku.skuId) {
                  <option [value]="sku.skuId">{{ sku.skuCode }} — {{ sku.name }}</option>
                }
              </select>
            </label>
            <button type="submit" class="btn primary">Save Channel Mapping</button>
            @if (mappingStatus()) {
              <p class="muted">{{ mappingStatus() }}</p>
            }
          </form>
        </div>

        <div class="card">
          <h2>SKUs ({{ skus().length }})</h2>
          <table>
            <thead>
              <tr>
                <th>Code</th>
                <th>Name</th>
                <th>Barcode</th>
                <th>Type</th>
              </tr>
            </thead>
            <tbody>
              @for (sku of skus(); track sku.skuId) {
                <tr>
                  <td><code>{{ sku.skuCode }}</code></td>
                  <td>{{ sku.name }}</td>
                  <td>{{ sku.barcode ?? '—' }}</td>
                  <td>{{ sku.isBundle ? 'Bundle' : 'Leaf SKU' }}</td>
                </tr>
              } @empty {
                <tr><td colspan="4" class="muted">No SKUs yet.</td></tr>
              }
            </tbody>
          </table>
        </div>
      </div>
    </section>
  `,
})
export class CatalogPageComponent implements OnInit {
  private readonly api = inject(OmniHubApiClient);

  skuCode = '';
  name = '';
  barcode = '';

  channelId = 'shopify';
  externalSku = '';
  externalListingId = '';
  targetSkuId = '';
  packMultiplier = 1;

  readonly skus = signal<SkuDto[]>([]);
  readonly mappingStatus = signal('');

  ngOnInit(): void {
    this.refresh();
  }

  createSku(): void {
    if (!this.skuCode.trim() || !this.name.trim()) {
      return;
    }

    this.api.upsertSku({
      skuCode: this.skuCode.trim(),
      name: this.name.trim(),
      barcode: this.barcode.trim() || undefined,
    }).subscribe({
      next: () => {
        this.skuCode = '';
        this.name = '';
        this.barcode = '';
        this.refresh();
      },
    });
  }

  mapListing(): void {
    if (!this.externalSku.trim() || !this.externalListingId.trim() || !this.targetSkuId) {
      return;
    }

    this.api.upsertListing({
      channelId: this.channelId,
      externalListingId: this.externalListingId.trim(),
      externalSku: this.externalSku.trim(),
      skuId: this.targetSkuId,
      packMultiplier: this.packMultiplier,
      price: 0,
      currency: 'USD',
    }).subscribe({
      next: (listing) => {
        this.mappingStatus.set(`Mapped ${listing.channelId}:${listing.externalSku} (×${listing.packMultiplier}). Go to Orders and click Retry Allocation!`);
        this.externalSku = '';
        this.externalListingId = '';
      },
      error: () => this.mappingStatus.set('Failed to save channel mapping.'),
    });
  }

  private refresh(): void {
    this.api.listSkus().subscribe({
      next: (items) => this.skus.set(items),
      error: () => this.skus.set([]),
    });
  }
}
