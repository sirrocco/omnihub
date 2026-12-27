import { Component, signal } from '@angular/core';
import { CommonModule } from '@angular/common';

interface ChannelIntegration {
  id: string;
  name: string;
  kind: 'Webstore' | 'Marketplace' | 'Courier';
  status: 'Connected' | 'Ready';
  syncLag: string;
  dlqCount: number;
}

@Component({
  selector: 'app-integrations-page',
  standalone: true,
  imports: [CommonModule],
  template: `
    <section class="page">
      <header class="page-header">
        <div>
          <h1>Integrations &amp; Sync Health</h1>
          <p class="subtitle">Isolated marketplace, webstore, and courier connectors with per-tenant rate limits and DLQ visibility (ADR-003).</p>
        </div>
      </header>

      <div class="card">
        <table>
          <thead>
            <tr>
              <th>Connector</th>
              <th>Type</th>
              <th>Status</th>
              <th>Sync Lag</th>
              <th>DLQ Messages</th>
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
              </tr>
            }
          </tbody>
        </table>
      </div>
    </section>
  `,
})
export class IntegrationsPageComponent {
  readonly channels = signal<ChannelIntegration[]>([
    {
      id: 'shopify',
      name: 'Shopify Admin API (REST + Webhooks)',
      kind: 'Webstore',
      status: 'Ready',
      syncLag: '< 2s (coalesced)',
      dlqCount: 0,
    },
    {
      id: 'vendure',
      name: 'Vendure Webstore (GraphQL)',
      kind: 'Webstore',
      status: 'Connected',
      syncLag: '< 2s (coalesced)',
      dlqCount: 0,
    },
    {
      id: 'sandbox-marketplace',
      name: 'Sandbox Marketplace',
      kind: 'Marketplace',
      status: 'Connected',
      syncLag: '< 2s (coalesced)',
      dlqCount: 0,
    },
    {
      id: 'sandbox-courier',
      name: 'Sandbox Courier (Zero-Retry SideEffect)',
      kind: 'Courier',
      status: 'Ready',
      syncLag: 'Real-time + Reconciler',
      dlqCount: 0,
    },
  ]);
}
