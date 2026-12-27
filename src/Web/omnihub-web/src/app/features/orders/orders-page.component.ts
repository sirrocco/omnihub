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
                <th>External Order</th>
                <th>Channel</th>
                <th>Status</th>
                <th>Tracking</th>
              </tr>
            </thead>
            <tbody>
              @for (order of orders(); track order.orderId) {
                <tr (click)="openOrder(order.orderId)" [class.selected]="selectedOrder()?.orderId === order.orderId">
                  <td><code>{{ order.externalOrderId }}</code></td>
                  <td>{{ order.channelId }}</td>
                  <td><span class="badge" [attr.data-status]="order.status">{{ order.status }}</span></td>
                  <td>{{ order.trackingNumber ?? '—' }}</td>
                </tr>
              } @empty {
                <tr><td colspan="4" class="muted">No orders in this status.</td></tr>
              }
            </tbody>
          </table>
        </div>

        <aside class="card detail-panel">
          @if (selectedOrder(); as detail) {
            <h2>Order {{ detail.externalOrderId }}</h2>
            <p><span class="badge" [attr.data-status]="detail.status">{{ detail.status }}</span></p>
            @if (detail.statusReason) {
              <p class="alert">{{ detail.statusReason }}</p>
            }
            <h3>Resolved Fulfillment Lines</h3>
            <ul>
              @for (line of detail.resolvedLines; track line.skuId) {
                <li><code>{{ line.skuId }}</code> — Picked {{ line.pickedQty }} / {{ line.quantity }}</li>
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

  ngOnInit(): void {
    this.loadOrders();
  }

  selectStatus(status: string): void {
    this.selectedStatus.set(status);
    this.loadOrders();
  }

  openOrder(orderId: string): void {
    this.api.getOrder(orderId).subscribe({
      next: (detail) => this.selectedOrder.set(detail),
      error: () => this.selectedOrder.set(null),
    });
  }

  private loadOrders(): void {
    this.api.listOrders(this.selectedStatus()).subscribe({
      next: (list) => this.orders.set(list),
      error: () => this.orders.set([]),
    });
  }
}
