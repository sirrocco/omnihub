import { Component, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import {
  ChannelAccountSummaryDto,
  ChannelDescriptorDto,
  ListingSyncJobSnapshot,
  OmniHubApiClient,
  SkuDto,
  UnmatchedChannelListingDto,
} from '../../core/omnihub-api.client';

@Component({
  selector: 'app-integrations-page',
  standalone: true,
  imports: [CommonModule, FormsModule],
  template: `
    <section class="page">
      <header class="page-header">
        <div>
          <h1>Integrations</h1>
          <p class="subtitle">Connect webstores, marketplaces, and shipping couriers with encrypted credentials and schema-driven settings (ADR-003).</p>
        </div>
        <div class="sync-options stack" style="gap: 0.35rem;">
          <label class="checkbox-label">
            <input type="checkbox" [(ngModel)]="createMissingSkus" name="createMissingSkus" />
            Create missing warehouse SKUs on sync
          </label>
          <label class="checkbox-label">
            <input type="checkbox" [(ngModel)]="importInitialStock" name="importInitialStock" />
            Import initial stock (for SKUs with 0 balance)
          </label>
        </div>
      </header>

      @if (feedbackMessage()) {
        <div class="alert" [class.warning]="feedbackError()" [class.success]="!feedbackError()">
          {{ feedbackMessage() }}
        </div>
      }

      @if (activeSyncJob(); as job) {
        <div class="card stack">
          <div style="display: flex; justify-content: space-between; align-items: center; gap: 1rem;">
            <strong>
              Catalog Sync: {{ job.channelId }} / {{ job.accountId }}
              <span class="badge" style="margin-left: 0.5rem;">{{ job.status }}</span>
            </strong>
            <span class="muted">
              Page {{ job.pagesProcessed }} &middot; {{ job.fetchedCount }} fetched &middot; {{ job.linkedCount }} linked
              @if (job.createdSkusCount > 0) { &middot; {{ job.createdSkusCount }} new SKUs }
              @if (job.stockSeededCount > 0) { &middot; {{ job.stockSeededCount }} stock seeded }
              @if (job.unmatchedCount > 0) { &middot; {{ job.unmatchedCount }} unmatched }
            </span>
          </div>
          <div class="progress-track" role="progressbar" [attr.aria-busy]="job.status === 'Running'">
            <div
              class="progress-bar"
              [class.running]="job.status === 'Running'"
              [class.completed]="job.status === 'Completed'"
              [class.failed]="job.status === 'Failed'"></div>
          </div>
          @if (job.errorMessage) {
            <p class="muted" style="color: #b91c1c; margin: 0;">{{ job.errorMessage }}</p>
          }
        </div>
      }

      <div class="card">
        <h2>Sales Channels &amp; Webstores</h2>
        <table>
          <thead>
            <tr>
              <th>Channel</th>
              <th>Type</th>
              <th>Connected Stores</th>
              <th>Actions</th>
            </tr>
          </thead>
          <tbody>
            @for (ch of storeDescriptors(); track ch.channelId) {
              <tr>
                <td><strong>{{ ch.displayName }}</strong></td>
                <td>{{ ch.kind }}</td>
                <td>
                  @let chAccounts = accountsForChannel(ch.channelId);
                  @if (chAccounts.length === 0) {
                    <span class="muted">Not configured</span>
                  } @else {
                    <span class="badge">{{ chAccounts.length }} connected</span>
                  }
                </td>
                <td>
                  <button type="button" class="btn secondary" (click)="openNewAccountForm(ch)">
                    + Connect Store
                  </button>
                </td>
              </tr>
            }
          </tbody>
        </table>
      </div>

      <div class="card" style="margin-top: 1.5rem;">
        <h2>Shipping Couriers</h2>
        <table>
          <thead>
            <tr>
              <th>Courier</th>
              <th>Type</th>
              <th>Connected Accounts</th>
              <th>Actions</th>
            </tr>
          </thead>
          <tbody>
            @for (ch of courierDescriptors(); track ch.channelId) {
              <tr>
                <td><strong>{{ ch.displayName }}</strong></td>
                <td>{{ ch.kind }}</td>
                <td>
                  @let chAccounts = accountsForChannel(ch.channelId);
                  @if (chAccounts.length === 0) {
                    <span class="muted">Not configured</span>
                  } @else {
                    <span class="badge">{{ chAccounts.length }} connected</span>
                  }
                </td>
                <td>
                  <button type="button" class="btn secondary" (click)="openNewAccountForm(ch)">
                    + Connect Courier
                  </button>
                </td>
              </tr>
            }
          </tbody>
        </table>
      </div>

      @if (accounts().length > 0) {
        <div class="card" style="margin-top: 1.5rem;">
          <h2>Connected Accounts</h2>
          <table>
            <thead>
              <tr>
                <th>Provider</th>
                <th>Account ID</th>
                <th>Store / API URL</th>
                <th>Secrets</th>
                <th>Actions</th>
              </tr>
            </thead>
            <tbody>
              @for (acc of accounts(); track acc.channelId + ':' + acc.accountId) {
                <tr>
                  <td><strong>{{ acc.channelId }}</strong></td>
                  <td>
                    <code>{{ acc.accountId }}</code>
                    @if (acc.displayName && acc.displayName !== acc.accountId) {
                      <span class="muted"> ({{ acc.displayName }})</span>
                    }
                  </td>
                  <td><code>{{ acc.baseUrl }}</code></td>
                  <td>
                    @if (acc.configuredSecrets.length === 0) {
                      <span class="muted">None</span>
                    } @else {
                      <span class="badge">{{ acc.configuredSecrets.length }} encrypted</span>
                    }
                  </td>
                  <td class="actions">
                    <button type="button" class="btn secondary" (click)="openEditAccountForm(acc)">
                      Edit
                    </button>
                    @if (channelSupportsSync(acc.channelId)) {
                      <button
                        type="button"
                        class="btn primary"
                        [disabled]="syncingKey() === acc.channelId + ':' + acc.accountId"
                        (click)="syncListings(acc.channelId, acc.accountId)">
                        {{ syncingKey() === acc.channelId + ':' + acc.accountId ? 'Syncing...' : 'Sync Listings' }}
                      </button>
                      <button
                        type="button"
                        class="btn secondary"
                        [disabled]="syncingOrdersKey() === acc.channelId + ':' + acc.accountId"
                        (click)="syncOrders(acc.channelId, acc.accountId)">
                        {{ syncingOrdersKey() === acc.channelId + ':' + acc.accountId ? 'Pulling...' : 'Sync Orders' }}
                      </button>
                    }
                    <button type="button" class="btn secondary" (click)="deleteAccount(acc)">
                      Remove
                    </button>
                  </td>
                </tr>
              }
            </tbody>
          </table>
        </div>
      }

      @if (editingChannel(); as ch) {
        <div class="card">
          <h2 style="margin-top: 0;">
            Configure {{ ch.displayName }}
            @if (isEditingExisting()) {
              <code style="font-size: 0.85rem; margin-left: 0.5rem;">{{ formAccountId }}</code>
            }
          </h2>
          <p class="subtitle">Secrets are encrypted at rest and never returned to the browser. Leave saved secret fields blank to keep existing tokens.</p>

          <form (ngSubmit)="saveAccount()" class="stack" style="margin-top: 1.25rem; max-width: 720px;">
            <label class="field">
              <span>{{ ch.kind === 'Courier' ? 'Courier Account Name' : 'Store Name' }} <strong>*</strong></span>
              <input
                type="text"
                [(ngModel)]="formDisplayName"
                name="displayName"
                [placeholder]="ch.kind === 'Courier' ? 'e.g. FAN Courier Bucharest Warehouse' : 'e.g. EU Flagship Store'"
                required />
              @if (!isEditingExisting()) {
                <small class="muted">
                  Auto-generated unique ID: <code>{{ previewSlug() }}</code>
                </small>
              }
            </label>

            @for (field of ch.configFields; track field.key) {
              <label class="field">
                <span>
                  {{ field.label }}
                  @if (field.required) { <strong>*</strong> }
                  @if (field.kind === 'secret' && editingConfiguredSecrets().includes(field.key)) {
                    <span class="badge" style="margin-left: 0.4rem;">Saved ••••</span>
                  }
                </span>

                @if (field.kind === 'select' && field.options?.length) {
                  <select
                    [ngModel]="formFields()[field.key] || ''"
                    (ngModelChange)="setFormField(field.key, $event)"
                    [name]="'field-' + field.key">
                    <option value="">Select...</option>
                    @for (opt of field.options; track opt) {
                      <option [value]="opt">{{ opt }}</option>
                    }
                  </select>
                } @else {
                  <input
                    [type]="field.kind === 'secret' ? 'password' : field.kind === 'url' ? 'url' : field.kind === 'number' ? 'number' : 'text'"
                    [ngModel]="formFields()[field.key] || ''"
                    (ngModelChange)="setFormField(field.key, $event)"
                    [name]="'field-' + field.key"
                    [placeholder]="field.kind === 'secret' && editingConfiguredSecrets().includes(field.key) ? 'Leave blank to keep saved secret' : (field.placeholder || '')"
                    [required]="field.required && !(field.kind === 'secret' && editingConfiguredSecrets().includes(field.key))" />
                }

                @if (field.helpText) {
                  <small class="muted">{{ field.helpText }}</small>
                }
              </label>
            }

            <div class="actions" style="margin-top: 0.5rem;">
              <button type="submit" class="btn primary" [disabled]="savingAccount()">
                {{ savingAccount() ? 'Saving...' : (ch.kind === 'Courier' ? 'Save Courier Configuration' : 'Save Store Configuration') }}
              </button>
              <button type="button" class="btn secondary" (click)="closeForm()">Cancel</button>
            </div>
          </form>
        </div>
      }

      @if (activeSyncJob(); as sync) {
        @if (sync.status === 'Completed' && sync.unmatchedListings.length > 0) {
          <div class="card" style="margin-top: 1.5rem;">
            <h2>Unmatched {{ sync.channelId }} Listings ({{ sync.unmatchedCount }})</h2>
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
                        class="btn primary"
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
export class IntegrationsPageComponent implements OnInit, OnDestroy {
  private readonly api = inject(OmniHubApiClient);
  private pollTimer: ReturnType<typeof setInterval> | null = null;

  readonly descriptors = signal<ChannelDescriptorDto[]>([]);
  readonly storeDescriptors = computed(() =>
    this.descriptors().filter((d) => d.kind !== 'Courier')
  );
  readonly courierDescriptors = computed(() =>
    this.descriptors().filter((d) => d.kind === 'Courier')
  );
  readonly accounts = signal<ChannelAccountSummaryDto[]>([]);
  readonly skus = signal<SkuDto[]>([]);

  readonly editingChannel = signal<ChannelDescriptorDto | null>(null);
  readonly isEditingExisting = signal<boolean>(false);
  readonly editingConfiguredSecrets = signal<string[]>([]);
  readonly formFields = signal<Record<string, string>>({});
  readonly savingAccount = signal<boolean>(false);

  readonly syncingKey = signal<string | null>(null);
  readonly syncingOrdersKey = signal<string | null>(null);
  readonly feedbackMessage = signal<string>('');
  readonly feedbackError = signal<boolean>(false);
  readonly activeSyncJob = signal<ListingSyncJobSnapshot | null>(null);
  readonly selectedSkuByListing = signal<Record<string, string>>({});
  readonly packByListing = signal<Record<string, number>>({});

  formAccountId = 'default';
  formDisplayName = '';
  createMissingSkus = false;
  importInitialStock = false;

  ngOnDestroy(): void {
    this.stopPolling();
  }

  private stopPolling(): void {
    if (this.pollTimer !== null) {
      clearInterval(this.pollTimer);
      this.pollTimer = null;
    }
  }

  ngOnInit(): void {
    this.api.listChannelDescriptors().subscribe({
      next: (items) => this.descriptors.set(items),
      error: () => {},
    });
    this.loadAccounts();
    this.api.listSkus().subscribe({
      next: (items) => this.skus.set(items),
      error: () => {},
    });
  }

  loadAccounts(): void {
    this.api.listChannelAccounts().subscribe({
      next: (items) => this.accounts.set(items),
      error: () => {},
    });
  }

  accountsForChannel(channelId: string): ChannelAccountSummaryDto[] {
    return this.accounts().filter((a) => a.channelId === channelId);
  }

  channelSupportsSync(channelId: string): boolean {
    return this.descriptors().some((d) => d.channelId === channelId && d.supportsListingSync);
  }

  openNewAccountForm(channel: ChannelDescriptorDto): void {
    this.editingChannel.set(channel);
    this.isEditingExisting.set(false);
    this.editingConfiguredSecrets.set([]);
    this.formAccountId = '';
    this.formDisplayName = '';
    this.formFields.set({});
    this.feedbackMessage.set('');
  }

  previewSlug(): string {
    const ch = this.editingChannel();
    const fallback = ch?.channelId || 'store';
    const base =
      this.formDisplayName
        .toLowerCase()
        .replace(/[^a-z0-9]+/g, '-')
        .replace(/^-+|-+$/g, '')
        .slice(0, 40) || fallback;

    const existing = new Set(
      this.accountsForChannel(fallback).map((a) => a.accountId)
    );
    if (!existing.has(base)) {
      return base;
    }

    let suffix = 2;
    while (existing.has(`${base}-${suffix}`)) {
      suffix++;
    }
    return `${base}-${suffix}`;
  }

  openEditAccountForm(account: ChannelAccountSummaryDto): void {
    const descriptor = this.descriptors().find((d) => d.channelId === account.channelId);
    if (!descriptor) {
      return;
    }

    this.editingChannel.set(descriptor);
    this.isEditingExisting.set(true);
    this.editingConfiguredSecrets.set(account.configuredSecrets);
    this.formAccountId = account.accountId;
    this.formDisplayName = account.displayName;
    this.formFields.set({ baseUrl: account.baseUrl, ...account.settings });
    this.feedbackMessage.set('');
  }

  closeForm(): void {
    this.editingChannel.set(null);
  }

  setFormField(key: string, value: string): void {
    this.formFields.update((cur) => ({ ...cur, [key]: value }));
  }

  saveAccount(): void {
    const ch = this.editingChannel();
    if (!ch || !this.formDisplayName.trim()) {
      return;
    }

    this.savingAccount.set(true);
    this.feedbackMessage.set('');
    this.feedbackError.set(false);

    const request$ = this.isEditingExisting()
      ? this.api.saveChannelAccount(ch.channelId, this.formAccountId.trim(), {
          displayName: this.formDisplayName.trim(),
          fields: this.formFields(),
          enabled: true,
        })
      : this.api.createChannelAccount(ch.channelId, {
          displayName: this.formDisplayName.trim(),
          fields: this.formFields(),
          enabled: true,
        });

    request$.subscribe({
        next: (saved) => {
          this.savingAccount.set(false);
          this.editingChannel.set(null);
          this.loadAccounts();
          this.feedbackError.set(false);
          this.feedbackMessage.set(
            `Saved ${saved.channelId}/${saved.accountId} (${saved.configuredSecrets.length} secret(s) encrypted).`
          );
        },
        error: (err) => {
          this.savingAccount.set(false);
          this.feedbackError.set(true);
          this.feedbackMessage.set(
            err?.error?.error || err?.error?.title || 'Failed to save store configuration.'
          );
        },
      });
  }

  deleteAccount(account: ChannelAccountSummaryDto): void {
    this.api.deleteChannelAccount(account.channelId, account.accountId).subscribe({
      next: () => {
        this.loadAccounts();
        this.feedbackError.set(false);
        this.feedbackMessage.set(`Removed ${account.channelId}/${account.accountId}.`);
      },
      error: () => {
        this.feedbackError.set(true);
        this.feedbackMessage.set(`Failed to remove ${account.channelId}/${account.accountId}.`);
      },
    });
  }

  syncListings(channelId: string, accountId: string): void {
    const key = `${channelId}:${accountId}`;
    this.stopPolling();
    this.syncingKey.set(key);
    this.feedbackMessage.set('');
    this.feedbackError.set(false);

    this.api
      .syncChannelListings(channelId, {
        channelAccountId: accountId,
        createMissingSkus: this.createMissingSkus,
        importInitialStock: this.importInitialStock,
        retryUnmappedOrders: true,
      })
      .subscribe({
        next: (job) => {
          this.activeSyncJob.set(job);
          if (job.status === 'Pending' || job.status === 'Running') {
            this.pollTimer = setInterval(() => this.pollSyncJob(job.jobId, 'listings'), 600);
          } else {
            this.finishSyncJob(job, 'listings');
          }
        },
        error: (err) => {
          this.syncingKey.set(null);
          this.feedbackError.set(true);
          this.feedbackMessage.set(
            err?.error?.title || err?.error?.error || `Failed to start listing sync for ${channelId}/${accountId}.`
          );
        },
      });
  }

  private pollSyncJob(jobId: string, kind: 'listings' | 'orders'): void {
    this.api.getListingSyncJob(jobId).subscribe({
      next: (job) => {
        this.activeSyncJob.set(job);
        if (job.status !== 'Pending' && job.status !== 'Running') {
          this.finishSyncJob(job, kind);
        }
      },
      error: () => {
        this.stopPolling();
        this.syncingKey.set(null);
        this.syncingOrdersKey.set(null);
      },
    });
  }

  private finishSyncJob(job: ListingSyncJobSnapshot, kind: 'listings' | 'orders'): void {
    this.stopPolling();
    this.syncingKey.set(null);
    this.syncingOrdersKey.set(null);

    if (job.status === 'Failed') {
      this.feedbackError.set(true);
      this.feedbackMessage.set(
        job.errorMessage || `${kind === 'orders' ? 'Order' : 'Listing'} sync failed for ${job.channelId}/${job.accountId}.`
      );
      return;
    }

    this.feedbackError.set(false);
    if (kind === 'orders') {
      this.feedbackMessage.set(
        `Synced orders from ${job.channelId}/${job.accountId}: ${job.fetchedCount} fetched across ${job.pagesProcessed} page(s), ${job.linkedCount} processed` +
          (job.allocatedOrdersCount > 0 ? `, ${job.allocatedOrdersCount} reserved` : '') +
          '.'
      );
      return;
    }

    this.feedbackMessage.set(
      `Synced ${job.channelId}/${job.accountId}: ${job.fetchedCount} fetched across ${job.pagesProcessed} page(s), ${job.linkedCount} linked` +
        (job.createdSkusCount > 0 ? `, ${job.createdSkusCount} new SKUs created` : '') +
        (job.stockSeededCount > 0 ? `, ${job.stockSeededCount} SKUs stock seeded` : '') +
        (job.unmatchedCount > 0 ? `, ${job.unmatchedCount} unmatched` : '') +
        (job.retriedOrdersCount > 0
          ? `, ${job.allocatedOrdersCount}/${job.retriedOrdersCount} orders allocated`
          : '') +
        '.'
    );
    if (job.createdSkusCount > 0) {
      this.api.listSkus().subscribe((items) => this.skus.set(items));
    }
  }

  syncOrders(channelId: string, accountId: string): void {
    const key = `${channelId}:${accountId}`;
    this.stopPolling();
    this.syncingOrdersKey.set(key);
    this.feedbackMessage.set('');
    this.feedbackError.set(false);

    this.api
      .syncChannelOrders(channelId, { channelAccountId: accountId })
      .subscribe({
        next: (job) => {
          this.activeSyncJob.set(job);
          if (job.status === 'Pending' || job.status === 'Running') {
            this.pollTimer = setInterval(() => this.pollSyncJob(job.jobId, 'orders'), 600);
          } else {
            this.finishSyncJob(job, 'orders');
          }
        },
        error: (err) => {
          this.syncingOrdersKey.set(null);
          this.feedbackError.set(true);
          this.feedbackMessage.set(
            err?.error?.title || err?.error?.error || `Failed to pull orders from ${channelId}/${accountId}.`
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
          this.activeSyncJob.update((cur) =>
            cur
              ? {
                  ...cur,
                  linkedCount: cur.linkedCount + 1,
                  unmatchedCount: Math.max(0, cur.unmatchedCount - 1),
                  unmatchedListings: cur.unmatchedListings.filter(
                    (u) => u.externalListingId !== item.externalListingId
                  ),
                }
              : null
          );
          this.feedbackError.set(false);
          this.feedbackMessage.set(`Mapped ${item.externalSku} (${item.externalListingId}) with pack ×${packMultiplier}.`);
        },
        error: () => {
          this.feedbackError.set(true);
          this.feedbackMessage.set(`Failed to map ${item.externalSku}.`);
        },
      });
  }
}
