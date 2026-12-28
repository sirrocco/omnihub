import { Component, OnInit, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { OmniHubApiClient, OrderDetailDto, OrderSummaryDto } from '../../core/omnihub-api.client';

@Component({
  selector: 'app-orders-page',
  standalone: true,
  imports: [CommonModule],
  template: `
    <section class="page">
      <header class="page-header">
        <div>
          <h1>Orders Inbox</h1>
          <p class="subtitle">Unified multi-channel orders with primary-DB read-your-writes detail.</p>
        </div>
        <div class="filters" role="group" aria-label="Order status filters">
          @for (status of statuses; track status) {
            <button
              type="button"
              class="chip"
              [class.active]="selectedStatus() === status"
              (click)="selectStatus(status)">
              {{ status }}
            </button>
          }
        </div>
      </header>

      <div class="split-layout">
        <div class="card">
          <table>
            <thead>
              <tr>
                <th>Order</th>
                <th>Customer</th>
                <th>Total</th>
                <th>Status</th>
                <th>Placed</th>
                <th>Tracking</th>
              </tr>
            </thead>
            <tbody>
              @for (order of orders(); track order.orderId) {
                <tr (click)="openOrder(order.orderId)" [class.selected]="selectedOrder()?.orderId === order.orderId">
                  <td>
                    <strong>{{ order.externalOrderNumber || order.externalOrderId }}</strong>
                    <div class="muted" style="font-size: 0.75rem;">{{ order.channelId }}</div>
                  </td>
                  <td>{{ order.customerName || '—' }}</td>
                  <td>
                    @if (order.totalAmount > 0) {
                      <strong>{{ order.totalAmount | number:'1.2-2' }} {{ order.currency }}</strong>
                    } @else {
                      <span class="muted">—</span>
                    }
                    @if (order.isCashOnDelivery) {
                      <div><span class="badge" style="background: #fef3c7; color: #92400e;">COD</span></div>
                    }
                  </td>
                  <td><span class="badge" [attr.data-status]="order.status">{{ order.status }}</span></td>
                  <td class="muted">{{ (order.placedAt || order.createdAt) | date:'yyyy-MM-dd HH:mm' }}</td>
                  <td>{{ order.trackingNumber ?? '—' }}</td>
                </tr>
              } @empty {
                <tr><td colspan="6" class="muted">No orders in this status.</td></tr>
              }
            </tbody>
          </table>
        </div>

        <aside class="card detail-panel stack">
          @if (selectedOrder(); as detail) {
            <div>
              <h2 style="margin: 0;">Order {{ detail.externalOrderNumber || detail.externalOrderId }}</h2>
              @if (detail.externalOrderNumber) {
                <small class="muted">External ID: <code>{{ detail.externalOrderId }}</code></small>
              }
            </div>

            <div class="actions" style="align-items: center;">
              <span class="badge" [attr.data-status]="detail.status">{{ detail.status }}</span>
              @if (detail.financialStatus) {
                <span class="badge">{{ detail.financialStatus }}</span>
              }
              @if (detail.isCashOnDelivery) {
                <span class="badge" style="background: #fef3c7; color: #92400e;">Cash on Delivery (COD)</span>
              }
              @if (detail.totalAmount > 0) {
                <strong>{{ detail.totalAmount | number:'1.2-2' }} {{ detail.currency }}</strong>
              }
            </div>

            <p class="muted" style="margin: 0;">
              Placed {{ (detail.placedAt || detail.createdAt) | date:'yyyy-MM-dd HH:mm:ss' }}
              @if (detail.paymentMethod) { &middot; {{ detail.paymentMethod }} }
            </p>

            @if (detail.customerName || detail.shippingAddress) {
              <div style="padding: 0.75rem; background: #f8fafc; border-radius: 0.375rem; font-size: 0.875rem;">
                @if (detail.customerName) {
                  <div><strong>{{ detail.customerName }}</strong></div>
                }
                @if (detail.customerPhone || detail.customerEmail) {
                  <div class="muted">
                    {{ detail.customerPhone || '' }}
                    @if (detail.customerPhone && detail.customerEmail) { &middot; }
                    {{ detail.customerEmail || '' }}
                  </div>
                }
                @if (detail.shippingAddress; as addr) {
                  <div style="margin-top: 0.35rem;">
                    @if (addr.company) { <div>{{ addr.company }}</div> }
                    <div>{{ addr.address1 }} @if (addr.address2) { , {{ addr.address2 }} }</div>
                    <div>{{ addr.postalCode }} {{ addr.city }}@if (addr.province) {, {{ addr.province }}}@if (addr.country) {, {{ addr.country }}}</div>
                  </div>
                }
              </div>
            }

            @if (detail.customerNote) {
              <p class="alert" style="margin: 0;"><strong>Note:</strong> {{ detail.customerNote }}</p>
            }

            @if (detail.trackingNumber) {
              <p class="muted" style="margin: 0;">
                Shipment: <strong>{{ detail.carrierCode || detail.channelId }}</strong> &middot; <code>{{ detail.trackingNumber }}</code>
              </p>
            }
            @if (detail.statusReason) {
              <p class="alert warning">{{ detail.statusReason }}</p>
            }

            <div class="actions">
              @if (detail.status === 'UNMAPPED' || detail.status === 'BACKORDERED') {
                <button
                  type="button"
                  class="btn primary"
                  [disabled]="busy()"
                  (click)="retryAllocation(detail.orderId)">
                  Retry Allocation
                </button>
              }
              @if (detail.status === 'RESERVED') {
                <button
                  type="button"
                  class="btn secondary"
                  [disabled]="busy()"
                  (click)="cancelOrder(detail.orderId)">
                  Cancel &amp; Release Stock
                </button>
              }
            </div>

            @if (actionMessage()) {
              <p class="muted">{{ actionMessage() }}</p>
            }

            <h3>Resolved Fulfillment Lines</h3>
            <ul>
              @for (line of detail.resolvedLines; track line.skuId) {
                <li>
                  <strong>{{ line.productName || line.skuCode || line.skuId }}</strong>
                  @if (line.skuCode) {
                    <code style="margin-left: 0.4rem;">{{ line.skuCode }}</code>
                  }
                  — Picked {{ line.pickedQty }} / {{ line.quantity }}
                </li>
              } @empty {
                <li class="muted">No resolved leaf SKUs yet. Map missing SKUs in Catalog, then click Retry Allocation.</li>
              }
            </ul>
          } @else {
            <p class="muted">Select an order to inspect live reservations and fulfillment lines.</p>
          }
        </aside>
      </div>
    </section>
  `,
})
export class OrdersPageComponent implements OnInit {
  private readonly api = inject(OmniHubApiClient);

  readonly statuses = ['ALL', 'RESERVED', 'UNMAPPED', 'BACKORDERED', 'PACKED', 'SHIPPED', 'CANCELLED'];
  readonly selectedStatus = signal('ALL');
  readonly orders = signal<OrderSummaryDto[]>([]);
  readonly selectedOrder = signal<OrderDetailDto | null>(null);
  readonly busy = signal(false);
  readonly actionMessage = signal('');

  ngOnInit(): void {
    this.loadOrders();
  }

  selectStatus(status: string): void {
    this.selectedStatus.set(status);
    this.loadOrders();
  }

  openOrder(orderId: string): void {
    this.actionMessage.set('');
    this.api.getOrder(orderId).subscribe({
      next: (detail) => this.selectedOrder.set(detail),
      error: () => this.selectedOrder.set(null),
    });
  }

  retryAllocation(orderId: string): void {
    this.busy.set(true);
    this.actionMessage.set('');
    this.api.retryAllocation(orderId).subscribe({
      next: (res) => {
        this.busy.set(false);
        this.actionMessage.set(
          res.status === 'RESERVED'
            ? 'Stock allocated! Order is now RESERVED.'
            : `Allocation checked: still ${res.status}${res.statusReason ? ` (${res.statusReason})` : ''}.`
        );
        this.loadOrders();
        this.openOrder(orderId);
      },
      error: () => {
        this.busy.set(false);
        this.actionMessage.set('Failed to retry allocation.');
      },
    });
  }

  cancelOrder(orderId: string): void {
    this.busy.set(true);
    this.actionMessage.set('');
    this.api.cancelOrder(orderId, `ui-cancel-${orderId}`).subscribe({
      next: () => {
        this.busy.set(false);
        this.actionMessage.set('Order cancelled and reserved stock released.');
        this.loadOrders();
        this.openOrder(orderId);
      },
      error: () => {
        this.busy.set(false);
        this.actionMessage.set('Failed to cancel order.');
      },
    });
  }

  private loadOrders(): void {
    this.api.listOrders(this.selectedStatus()).subscribe({
      next: (list) => this.orders.set(list),
      error: () => this.orders.set([]),
    });
  }
}
