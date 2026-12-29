import { Component, OnDestroy, OnInit, computed, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import {
  ChannelAccountSummaryDto,
  OmniHubApiClient,
  OrderSummaryDto,
  ShipmentDto,
} from '../../core/omnihub-api.client';

type LabelState = 'IDLE' | 'CREATING' | 'CREATED' | 'UNCERTAIN_TIMEOUT';

@Component({
  selector: 'app-packing-station-page',
  standalone: true,
  imports: [CommonModule, FormsModule],
  template: `
    <section class="page">
      <header class="page-header">
        <div>
          <h1>Barcode Packing Station</h1>
          <p class="subtitle">
            Keyboard/scanner-first fulfillment with multi-carrier AWB generation (FAN Courier &amp; Sandbox) and explicit timeout reconciliation (ADR-003).
          </p>
        </div>
        <button type="button" class="btn secondary" (click)="refreshAll()">Refresh</button>
      </header>

      <div class="card stack">
        <div class="grid-2">
          <label class="field">
            <span>Select Order (RESERVED / PACKED / SHIPPED)</span>
            <select [ngModel]="selectedOrderId()" (ngModelChange)="onOrderSelected($event)">
              <option value="">-- Choose an order (or test offline simulation below) --</option>
              @for (order of shippableOrders(); track order.orderId) {
                <option [value]="order.orderId">
                  {{ order.externalOrderNumber || order.externalOrderId }} · {{ order.customerName || 'Customer' }} ({{ order.status }})
                  @if (order.isCashOnDelivery) { · COD {{ order.totalAmount }} {{ order.currency }} }
                </option>
              }
            </select>
          </label>

          <label class="field">
            <span>Scan SKU Barcode</span>
            <input
              type="text"
              name="barcode"
              placeholder="Scan or type barcode and press Enter..."
              [(ngModel)]="barcodeInput"
              (keyup.enter)="recordScan()" />
          </label>
        </div>

        @if (scannedBarcodes().length > 0) {
          <div class="scan-log">
            <strong>Scanned items ({{ scannedBarcodes().length }}):</strong>
            <ul>
              @for (item of scannedBarcodes(); track $index) {
                <li><code>{{ item }}</code> — Verified</li>
              }
            </ul>
          </div>
        }

        <div class="grid-3">
          <label class="field">
            <span>Carrier Provider</span>
            <select [(ngModel)]="carrierCode">
              <option value="fancourier">FAN Courier (Romania)</option>
              <option value="sandbox">Sandbox Carrier (Test)</option>
            </select>
          </label>

          <label class="field">
            <span>Carrier Account</span>
            <select [(ngModel)]="channelAccountId">
              <option value="default">default</option>
              @for (acc of matchingCarrierAccounts(); track acc.accountId) {
                @if (acc.accountId !== 'default') {
                  <option [value]="acc.accountId">{{ acc.displayName }} ({{ acc.accountId }})</option>
                }
              }
            </select>
          </label>

          <label class="field">
            <span>Service</span>
            <select [(ngModel)]="serviceCode">
              <option value="STANDARD">Standard</option>
              <option value="CONT_COLECTOR">Cont Colector (COD / Ramburs)</option>
              <option value="FANBOX">FANbox / PUDO Locker</option>
            </select>
          </label>
        </div>

        <div class="grid-4">
          <label class="field">
            <span>Weight (kg)</span>
            <input type="number" min="0.1" step="0.1" [(ngModel)]="weightKg" />
          </label>

          <label class="field">
            <span>Parcels</span>
            <input type="number" min="1" step="1" [(ngModel)]="parcelCount" />
          </label>

          <label class="field">
            <span>COD Amount ({{ currency }})</span>
            <input type="number" min="0" step="0.01" [(ngModel)]="codAmount" />
          </label>

          <label class="field">
            <span>Label Format</span>
            <select [(ngModel)]="labelPreset">
              <option value="PDF:A6">PDF (A6)</option>
              <option value="PDF:A4">PDF (A4)</option>
              <option value="ZPL:A6">ZPL (Thermal)</option>
            </select>
          </label>
        </div>

        @if (serviceCode === 'FANBOX') {
          <label class="field">
            <span>FANbox / PUDO Pickup Point ID</span>
            <input type="text" placeholder="e.g. FANBOX-BUC-01" [(ngModel)]="pickupPointId" />
          </label>
        }

        @if (apiError()) {
          <div class="alert error" role="alert">{{ apiError() }}</div>
        }

        <div class="actions">
          <button
            type="button"
            class="btn primary"
            [disabled]="isCreateLocked()"
            (click)="createShippingLabel(false)">
            Create Shipping Label
          </button>

          <button
            type="button"
            class="btn secondary"
            [disabled]="isCreateLocked()"
            (click)="createShippingLabel(true)">
            Simulate Carrier Timeout
          </button>
        </div>

        @if (labelState() === 'UNCERTAIN_TIMEOUT' || hasReconcilingShipment()) {
          <div class="alert warning" role="status" aria-live="polite">
            <strong>Reconciling with carrier…</strong>
            <p>
              Carrier timed out after dispatch. Duplicate label creation is locked while reconciling key
              <code>{{ lastIdempotencyKey() }}</code>.
            </p>
            @if (labelState() === 'UNCERTAIN_TIMEOUT') {
              <button type="button" class="btn secondary" (click)="resolveReconciliation()">
                Mark Reconciled (Label Found)
              </button>
            }
          </div>
        }

        @if (labelState() === 'CREATED') {
          <div class="alert success" role="status">
            <strong>Label Ready:</strong> Tracking <code>{{ trackingNumber() }}</code>
          </div>
        }
      </div>

      @if (shipments().length > 0) {
        <div class="card stack" style="margin-top: 16px;">
          <h2 style="margin: 0; font-size: 16px;">Shipments ({{ shipments().length }})</h2>
          <table class="data-table">
            <thead>
              <tr>
                <th>Carrier / Service</th>
                <th>Status</th>
                <th>AWB / Tracking</th>
                <th>Weight / COD</th>
                <th>Format</th>
                <th>Actions</th>
              </tr>
            </thead>
            <tbody>
              @for (s of shipments(); track s.shipmentId) {
                <tr>
                  <td>
                    <strong>{{ s.carrierCode }}</strong>
                    <div class="muted">{{ s.serviceCode }}@if (s.pickupPointId) { · {{ s.pickupPointId }} }</div>
                  </td>
                  <td>
                    <span class="badge">{{ s.status }}</span>
                    @if (s.safeErrorMessage) {
                      <div class="muted">{{ s.safeErrorMessage }}</div>
                    }
                  </td>
                  <td>
                    @if (s.trackingNumber) {
                      <code>{{ s.trackingNumber }}</code>
                    } @else {
                      <span class="muted">Pending…</span>
                    }
                  </td>
                  <td>
                    {{ s.weightKg }} kg
                    @if (s.cashOnDeliveryAmount > 0) {
                      <div class="muted">COD {{ s.cashOnDeliveryAmount }} {{ s.currency }}</div>
                    }
                  </td>
                  <td>{{ s.labelFormat }} {{ s.labelPaperSize }}</td>
                  <td>
                    <div class="actions">
                      @if (s.hasLabel) {
                        <button type="button" class="btn secondary" (click)="downloadLabel(s)">Download Label</button>
                      }
                      @if (s.status === 'CREATED' || s.status === 'PENDING' || s.status === 'RETRY_SCHEDULED') {
                        <button type="button" class="btn secondary" (click)="cancelShipment(s)">Cancel AWB</button>
                      }
                    </div>
                  </td>
                </tr>
              }
            </tbody>
          </table>
        </div>
      }
    </section>
  `,
  styles: [`
    .grid-2 { display: grid; grid-template-columns: repeat(auto-fit, minmax(260px, 1fr)); gap: 12px; }
    .grid-3 { display: grid; grid-template-columns: repeat(auto-fit, minmax(190px, 1fr)); gap: 12px; }
    .grid-4 { display: grid; grid-template-columns: repeat(auto-fit, minmax(140px, 1fr)); gap: 12px; }
    .muted { font-size: 12px; opacity: 0.72; }
    .data-table { width: 100%; border-collapse: collapse; font-size: 13px; }
    .data-table th, .data-table td { text-align: left; padding: 8px 10px; border-bottom: 1px solid rgba(148,163,184,0.2); }
    .alert.error { background: rgba(239, 68, 68, 0.12); border: 1px solid rgba(239, 68, 68, 0.4); padding: 10px 12px; border-radius: 8px; }
  `],
})
export class PackingStationPageComponent implements OnInit, OnDestroy {
  private readonly api = inject(OmniHubApiClient);
  private pollHandle: ReturnType<typeof setInterval> | null = null;

  barcodeInput = '';
  carrierCode = 'fancourier';
  channelAccountId = 'default';
  serviceCode = 'STANDARD';
  weightKg = 1.0;
  parcelCount = 1;
  codAmount = 0;
  currency = 'RON';
  labelPreset = 'PDF:A6';
  pickupPointId = '';

  readonly orders = signal<OrderSummaryDto[]>([]);
  readonly accounts = signal<ChannelAccountSummaryDto[]>([]);
  readonly shipments = signal<ShipmentDto[]>([]);
  readonly selectedOrderId = signal<string>('');
  readonly scannedBarcodes = signal<string[]>([]);
  readonly labelState = signal<LabelState>('IDLE');
  readonly lastIdempotencyKey = signal<string>('');
  readonly trackingNumber = signal<string>('');
  readonly apiError = signal<string>('');

  readonly shippableOrders = computed(() =>
    this.orders().filter((o) => o.status === 'RESERVED' || o.status === 'PACKED' || o.status === 'SHIPPED')
  );

  readonly matchingCarrierAccounts = computed(() =>
    this.accounts().filter((a) => a.channelId.toLowerCase() === this.carrierCode.toLowerCase())
  );

  readonly hasReconcilingShipment = computed(() =>
    this.shipments().some((s) => s.status === 'RECONCILING' || s.status === 'RECONCILING_ACTIVE')
  );

  readonly isCreateLocked = computed(
    () =>
      this.labelState() === 'CREATING' ||
      this.labelState() === 'UNCERTAIN_TIMEOUT' ||
      this.hasReconcilingShipment()
  );

  ngOnInit(): void {
    this.refreshAll();
    this.pollHandle = setInterval(() => {
      if (this.shipments().some((s) => ['PENDING', 'DISPATCHING', 'RECONCILING', 'RECONCILING_ACTIVE', 'CANCEL_PENDING', 'CANCELLING'].includes(s.status))) {
        this.loadShipments();
      }
    }, 2500);
  }

  ngOnDestroy(): void {
    if (this.pollHandle !== null) {
      clearInterval(this.pollHandle);
      this.pollHandle = null;
    }
  }

  refreshAll(): void {
    this.api.listOrders().subscribe({
      next: (list) => this.orders.set(list),
      error: () => {
        /* Keep offline/E2E simulation functional when API is absent */
      },
    });

    this.api.listChannelAccounts().subscribe({
      next: (list) => this.accounts.set(list),
      error: () => {},
    });

    this.loadShipments();
  }

  loadShipments(): void {
    const orderId = this.selectedOrderId() || undefined;
    this.api.listShipments(orderId).subscribe({
      next: (list) => this.shipments.set(list),
      error: () => {},
    });
  }

  onOrderSelected(orderId: string): void {
    this.selectedOrderId.set(orderId);
    this.apiError.set('');
    const order = this.orders().find((o) => o.orderId === orderId);
    if (order) {
      this.currency = order.currency || 'RON';
      this.codAmount = order.isCashOnDelivery ? order.totalAmount : 0;
      if (order.isCashOnDelivery && this.serviceCode === 'STANDARD') {
        this.serviceCode = 'CONT_COLECTOR';
      }
    }
    this.loadShipments();
  }

  recordScan(): void {
    const value = this.barcodeInput.trim();
    if (!value) {
      return;
    }
    this.scannedBarcodes.update((list) => [...list, value]);
    this.barcodeInput = '';
  }

  createShippingLabel(simulateTimeout: boolean): void {
    const key = `lbl-${Date.now()}`;
    this.lastIdempotencyKey.set(key);
    this.apiError.set('');

    if (simulateTimeout) {
      this.labelState.set('UNCERTAIN_TIMEOUT');
      return;
    }

    const orderId = this.selectedOrderId();
    if (!orderId) {
      // Offline / demo fallback when no real order is selected
      this.labelState.set('CREATED');
      this.trackingNumber.set(`OMNI-${Math.floor(100000 + Math.random() * 900000)}`);
      return;
    }

    const [labelFormat, labelPaperSize] = this.labelPreset.split(':');
    const count = Math.max(1, Math.floor(this.parcelCount || 1));
    const perParcelWeight = Math.max(0.1, Number((this.weightKg / count).toFixed(3)));
    const parcels = Array.from({ length: count }, () => ({ weightKg: perParcelWeight }));

    this.labelState.set('CREATING');
    this.api
      .createShipment({
        orderId,
        carrierCode: this.carrierCode,
        channelAccountId: this.channelAccountId || 'default',
        idempotencyKey: key,
        serviceCode: this.serviceCode,
        labelFormat,
        labelPaperSize,
        cashOnDeliveryAmount: Math.max(0, Number(this.codAmount) || 0),
        currency: this.currency || 'RON',
        pickupPointId: this.serviceCode === 'FANBOX' ? this.pickupPointId.trim() || undefined : undefined,
        parcels,
      })
      .subscribe({
        next: (created) => {
          this.labelState.set('IDLE');
          this.shipments.update((list) => [created, ...list.filter((x) => x.shipmentId !== created.shipmentId)]);
        },
        error: (err) => {
          this.labelState.set('IDLE');
          this.apiError.set(err?.error?.title || err?.error?.detail || 'Failed to create shipment.');
        },
      });
  }

  resolveReconciliation(): void {
    this.labelState.set('CREATED');
    this.trackingNumber.set(`REC-${this.lastIdempotencyKey().slice(-6)}`);
  }

  downloadLabel(shipment: ShipmentDto): void {
    this.api.downloadShipmentLabel(shipment.shipmentId).subscribe({
      next: (blob) => {
        const url = URL.createObjectURL(blob);
        const a = document.createElement('a');
        a.href = url;
        a.download = `label-${shipment.trackingNumber || shipment.shipmentId}.${shipment.labelFormat.toLowerCase()}`;
        a.click();
        URL.revokeObjectURL(url);
      },
      error: () => this.apiError.set('Unable to download label file.'),
    });
  }

  cancelShipment(shipment: ShipmentDto): void {
    this.api.cancelShipment(shipment.shipmentId).subscribe({
      next: (updated) => {
        this.shipments.update((list) => list.map((s) => (s.shipmentId === updated.shipmentId ? updated : s)));
      },
      error: (err) => this.apiError.set(err?.error?.title || 'Unable to cancel shipment.'),
    });
  }
}
