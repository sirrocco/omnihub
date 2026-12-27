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
  readonly skus = signal<SkuDto[]>([]);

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

  private refresh(): void {
    this.api.listSkus().subscribe({
      next: (items) => this.skus.set(items),
      error: () => this.skus.set([]),
    });
  }
}
