import { Component, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';

interface LocalRule {
  id: string;
  name: string;
  trigger: string;
  channel: string;
  action: string;
  enabled: boolean;
}

@Component({
  selector: 'app-automations-page',
  standalone: true,
  imports: [CommonModule, FormsModule],
  template: `
    <section class="page">
      <header class="page-header">
        <div>
          <h1>Automations (IF / THEN)</h1>
          <p class="subtitle">Deterministic tenant workflow rules with a hard 5-hop cycle cap and full execution audit trail (ADR-004).</p>
        </div>
      </header>

      <div class="split-layout">
        <form class="card stack" (ngSubmit)="addRule()">
          <h2>Create Rule</h2>
          <label class="field">
            <span>Rule Name</span>
            <input name="name" [(ngModel)]="ruleName" placeholder="e.g. Auto-push Vendure tracking" required />
          </label>
          <label class="field">
            <span>WHEN Trigger</span>
            <select name="trigger" [(ngModel)]="trigger">
              <option value="OrderReserved">OrderReserved</option>
              <option value="OrderPacked">OrderPacked</option>
              <option value="LabelCreated">LabelCreated</option>
            </select>
          </label>
          <label class="field">
            <span>IF Channel</span>
            <select name="channel" [(ngModel)]="channel">
              <option value="ALL">Any Channel</option>
              <option value="vendure">Vendure Webstore</option>
              <option value="sandbox-marketplace">Sandbox Marketplace</option>
            </select>
          </label>
          <label class="field">
            <span>THEN Action</span>
            <input name="action" [(ngModel)]="action" placeholder="MoveStatus -> TO_PICK" required />
          </label>
          <button type="submit" class="btn primary">Add Automation Rule</button>
        </form>

        <div class="card">
          <h2>Active Rules ({{ rules().length }})</h2>
          <table>
            <thead>
              <tr>
                <th>Rule</th>
                <th>Trigger</th>
                <th>Action</th>
                <th>Status</th>
              </tr>
            </thead>
            <tbody>
              @for (rule of rules(); track rule.id) {
                <tr>
                  <td>{{ rule.name }}</td>
                  <td><code>{{ rule.trigger }}</code></td>
                  <td>{{ rule.action }}</td>
                  <td>
                    <button type="button" class="chip" [class.active]="rule.enabled" (click)="toggle(rule.id)">
                      {{ rule.enabled ? 'Enabled' : 'Paused' }}
                    </button>
                  </td>
                </tr>
              }
            </tbody>
          </table>
        </div>
      </div>
    </section>
  `,
})
export class AutomationsPageComponent {
  ruleName = '';
  trigger = 'OrderReserved';
  channel = 'vendure';
  action = 'MoveStatus -> TO_PICK';

  readonly rules = signal<LocalRule[]>([
    {
      id: 'rule-default-1',
      name: 'Push tracking to Vendure on label creation',
      trigger: 'LabelCreated',
      channel: 'vendure',
      action: 'PushTracking -> vendure',
      enabled: true,
    },
  ]);

  addRule(): void {
    if (!this.ruleName.trim() || !this.action.trim()) {
      return;
    }

    this.rules.update((list) => [
      {
        id: `rule-${Date.now()}`,
        name: this.ruleName.trim(),
        trigger: this.trigger,
        channel: this.channel,
        action: this.action.trim(),
        enabled: true,
      },
      ...list,
    ]);
    this.ruleName = '';
  }

  toggle(id: string): void {
    this.rules.update((list) => list.map((r) => (r.id === id ? { ...r, enabled: !r.enabled } : r)));
  }
}
