import { Component, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';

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
          <p class="subtitle">Keyboard/scanner-first fulfillment with explicit carrier timeout reconciliation (ADR-003).</p>
        </div>
      </header>

      <div class="card stack">
        <label class="field">
          <span>Scan SKU Barcode</span>
          <input
            type="text"
            name="barcode"
            placeholder="Scan or type barcode and press Enter..."
            [(ngModel)]="barcodeInput"
            (keyup.enter)="recordScan()" />
        </label>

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

        <div class="actions">
          <button
            type="button"
            class="btn primary"
            [disabled]="labelState() === 'CREATING' || labelState() === 'UNCERTAIN_TIMEOUT'"
            (click)="createShippingLabel(false)">
            Create Shipping Label
          </button>

          <button
            type="button"
            class="btn secondary"
            [disabled]="labelState() === 'CREATING' || labelState() === 'UNCERTAIN_TIMEOUT'"
            (click)="createShippingLabel(true)">
            Simulate Carrier Timeout
          </button>
        </div>

        @if (labelState() === 'UNCERTAIN_TIMEOUT') {
          <div class="alert warning" role="status" aria-live="polite">
            <strong>Reconciling with carrier…</strong>
            <p>Carrier timed out after dispatch. Duplicate label creation is locked while reconciling key <code>{{ lastIdempotencyKey() }}</code>.</p>
            <button type="button" class="btn secondary" (click)="resolveReconciliation()">
              Mark Reconciled (Label Found)
            </button>
          </div>
        }

        @if (labelState() === 'CREATED') {
          <div class="alert success" role="status">
            <strong>Label Ready:</strong> Tracking <code>{{ trackingNumber() }}</code>
          </div>
        }
      </div>
    </section>
  `,
})
export class PackingStationPageComponent {
  barcodeInput = '';
  readonly scannedBarcodes = signal<string[]>([]);
  readonly labelState = signal<LabelState>('IDLE');
  readonly lastIdempotencyKey = signal<string>('');
  readonly trackingNumber = signal<string>('');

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

    if (simulateTimeout) {
      this.labelState.set('UNCERTAIN_TIMEOUT');
      return;
    }

    this.trackingNumber.set(`SBX-${Math.floor(100000 + Math.random() * 900000)}`);
    this.labelState.set('CREATED');
  }

  resolveReconciliation(): void {
    this.trackingNumber.set(`SBX-RECONCILED-${this.lastIdempotencyKey().slice(-4)}`);
    this.labelState.set('CREATED');
  }
}
