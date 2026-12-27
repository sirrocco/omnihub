import { Component, OnInit, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import {
  OmniHubApiClient,
  SkuDto,
  SyncListingsResponse,
  UnmatchedChannelListingDto,
} from '../../core/omnihub-api.client';

interface ChannelIntegration {
  id: string;
  name: string;
  kind: 'Webstore' | 'Marketplace' | 'Courier';
  status: 'Connected' | 'Ready';
  syncLag: string;
  dlqCount: number;
  supportsListingSync: boolean;
}

@Component({
  selector: 'app-integrations-page',
  standalone: true,
  imports: [CommonModule, FormsModule],
  template: `
    <section class="page">
      <header class="page-header">
        <div>
          <h1>Integrations &amp; Sync Health</h1>
          <p class="subtitle">Isolated marketplace, webstore, and courier connectors with per-tenant rate limits, listing sync, and DLQ visibility (ADR-003).</p>
        </div>
        <div class="sync-options">
          <label class="checkbox-label">
            <input type="checkbox" [(ngModel)]="createMissingSkus" name="createMissingSkus" />
            Create missing warehouse SKUs on sync
          </label>
        </div>
      </header>

      @if (syncMessage()) {
        <p class="feedback" [class.error]="syncError()">{{ syncMessage() }}</p>
      }

      <div class="card">
        <table>
          <thead>
            <tr>
              <th>Connector</th>
              <th>Type</th>
              <th>Status</th>
              <th>Sync Lag</th>
              <th>DLQ Messages</th>
              <th>Catalog Sync</th>
            </tr>
          </thead>
          <tbody>
            @for (ch of channels(); track ch.id) {
              <tr>
                <td><strong>{{ ch.name }}</strong></td>
                <td>{{ ch.kind }}</td>
                <td><span class="badge">{{ ch.status }}</span></td>
                <td>{{ ch.syncLag }}</td>
                <td>{{ ch.dlqCount }}</td>
                <td>
                  @if (ch.supportsListingSync) {
                    <button
                      type="button"
                      class="btn-secondary"
                      [disabled]="syncingChannel() === ch.id"
                      (click)="syncListings(ch.id)">
                      {{ syncingChannel() === ch.id ? 'Syncing...' : 'Sync Listings' }}
                    </button>
                  } @else {
                    <span class="muted">N/A</span>
                  }
                </td>
              </tr>
            }
          </tbody>
        </table>
      </div>

      @if (lastSync(); as sync) {
        @if (sync.unmatchedListings.length > 0) {
          <div class="card" style="margin-top: 1.5rem;">
            <h2>Unmatched {{ sync.channelId }} Listings ({{ sync.unmatchedListings.length }})</h2>
            <p class="subtitle">Map these channel listings to an internal warehouse SKU without typing external IDs by hand.</p>
            <table>
              <thead>
                <tr>
                  <th>External SKU</th>
                  <th>External Listing ID</th>
                  <th>Title</th>
                  <th>Price</th>
                  <th>Internal SKU</th>
                  <th>Pack ×</th>
                  <th>Action</th>
                </tr>
              </thead>
              <tbody>
                @for (item of sync.unmatchedListings; track item.externalListingId) {
                  <tr>
                    <td><code>{{ item.externalSku }}</code></td>
                    <td><code>{{ item.externalListingId }}</code></td>
                    <td>{{ item.title }}</td>
                    <td>{{ item.price | number:'1.2-2' }} {{ item.currency }}</td>
                    <td>
                      <select
                        [ngModel]="selectedSkuByListing()[item.externalListingId] || ''"
                        (ngModelChange)="setSelectedSku(item.externalListingId, $event)"
                        [name]="'sku-' + item.externalListingId">
                        <option value="" disabled>Select SKU...</option>
                        @for (sku of skus(); track sku.skuId) {
                          <option [value]="sku.skuId">{{ sku.skuCode }} — {{ sku.name }}</option>
                        }
                      </select>
                    </td>
                    <td>
                      <input
                        type="number"
                        min="1"
                        style="width: 4.5rem;"
                        [ngModel]="packByListing()[item.externalListingId] || 1"
                        (ngModelChange)="setPackMultiplier(item.externalListingId, $event)"
                        [name]="'pack-' + item.externalListingId" />
                    </td>
                    <td>
                      <button
                        type="button"
                        class="btn-primary"
                        [disabled]="!selectedSkuByListing()[item.externalListingId]"
                        (click)="mapUnmatched(sync.channelId, item)">
                        Map
                      </button>
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
        }
      }
    </section>
  `,
})
export class IntegrationsPageComponent implements OnInit {
  private readonly api = inject(OmniHubApiClient);

  readonly channels = signal<ChannelIntegration[]>([
    {
      id: 'shopify',
      name: 'Shopify Admin API (REST + Webhooks)',
      kind: 'Webstore',
      status: 'Ready',
      syncLag: '< 2s (coalesced)',
      dlqCount: 0,
      supportsListingSync: true,
    },
    {
      id: 'vendure',
      name: 'Vendure Webstore (GraphQL)',
      kind: 'Webstore',
      status: 'Connected',
      syncLag: '< 2s (coalesced)',
      dlqCount: 0,
      supportsListingSync: true,
    },
    {
      id: 'sandbox-marketplace',
      name: 'Sandbox Marketplace',
      kind: 'Marketplace',
      status: 'Connected',
      syncLag: '< 2s (coalesced)',
      dlqCount: 0,
      supportsListingSync: false,
    },
    {
      id: 'sandbox-courier',
      name: 'Sandbox Courier (Zero-Retry SideEffect)',
      kind: 'Courier',
      status: 'Ready',
      syncLag: 'Real-time + Reconciler',
      dlqCount: 0,
      supportsListingSync: false,
    },
  ]);

  readonly skus = signal<SkuDto[]>([]);
  readonly syncingChannel = signal<string | null>(null);
  readonly syncMessage = signal<string>('');
  readonly syncError = signal<boolean>(false);
  readonly lastSync = signal<SyncListingsResponse | null>(null);
  readonly selectedSkuByListing = signal<Record<string, string>>({});
  readonly packByListing = signal<Record<string, number>>({});

  createMissingSkus = false;

  ngOnInit(): void {
    this.api.listSkus().subscribe({
      next: (items) => this.skus.set(items),
      error: () => {},
    });
  }

  syncListings(channelId: string): void {
    this.syncingChannel.set(channelId);
    this.syncMessage.set('');
    this.syncError.set(false);

    this.api
      .syncChannelListings(channelId, {
        createMissingSkus: this.createMissingSkus,
        retryUnmappedOrders: true,
      })
      .subscribe({
        next: (res) => {
          this.syncingChannel.set(null);
          this.lastSync.set(res);
          this.syncMessage.set(
            `Synced ${res.channelId}: ${res.fetchedCount} fetched, ${res.linkedCount} linked` +
              (res.createdSkusCount > 0 ? `, ${res.createdSkusCount} new SKUs created` : '') +
              (res.unmatchedListings.length > 0 ? `, ${res.unmatchedListings.length} unmatched` : '') +
              (res.retriedOrdersCount > 0
                ? `, ${res.allocatedOrdersCount}/${res.retriedOrdersCount} unmapped orders allocated`
                : '') +
              '.'
          );
          if (res.createdSkusCount > 0) {
            this.api.listSkus().subscribe((items) => this.skus.set(items));
          }
        },
        error: (err) => {
          this.syncingChannel.set(null);
          this.syncError.set(true);
          this.syncMessage.set(
            err?.error?.title || err?.error?.error || `Failed to sync listings from ${channelId}.`
          );
        },
      });
  }

  setSelectedSku(listingId: string, skuId: string): void {
    this.selectedSkuByListing.update((cur) => ({ ...cur, [listingId]: skuId }));
  }

  setPackMultiplier(listingId: string, pack: number): void {
    this.packByListing.update((cur) => ({ ...cur, [listingId]: Number(pack) || 1 }));
  }

  mapUnmatched(channelId: string, item: UnmatchedChannelListingDto): void {
    const skuId = this.selectedSkuByListing()[item.externalListingId];
    if (!skuId) {
      return;
    }

    const packMultiplier = this.packByListing()[item.externalListingId] || 1;
    this.api
      .upsertListing({
        channelId,
        externalListingId: item.externalListingId,
        externalSku: item.externalSku,
        skuId,
        packMultiplier,
        price: item.price,
        currency: item.currency,
      })
      .subscribe({
        next: () => {
          this.lastSync.update((cur) =>
            cur
              ? {
                  ...cur,
                  linkedCount: cur.linkedCount + 1,
                  unmatchedListings: cur.unmatchedListings.filter(
                    (u) => u.externalListingId !== item.externalListingId
                  ),
                }
              : null
          );
          this.syncError.set(false);
          this.syncMessage.set(`Mapped ${item.externalSku} (${item.externalListingId}) with pack ×${packMultiplier}.`);
        },
        error: () => {
          this.syncError.set(true);
          this.syncMessage.set(`Failed to map ${item.externalSku}.`);
        },
      });
  }
}
