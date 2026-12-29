import { Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { HttpClient } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';
import { TenantSessionService } from '../../core/tenant-session.service';

interface TeamMemberDto {
  userId: string;
  email: string;
  displayName: string;
  role: string;
  extraPermissions: string[];
  effectivePermissions: string[];
  isPlatformAdmin: boolean;
  mustChangePassword: boolean;
  isDisabled: boolean;
}

const ALL_PERMISSIONS = [
  'orders:read',
  'orders:write',
  'orders:pack',
  'inventory:read',
  'inventory:write',
  'catalog:write',
  'integrations:manage',
  'automations:manage',
  'invoicing:issue',
  'users:manage',
];

@Component({
  selector: 'app-team-page',
  standalone: true,
  imports: [FormsModule],
  template: `
    <section class="page">
      <h1>Team &amp; Access</h1>

      @if (statusMessage()) {
        <div class="alert" role="status">{{ statusMessage() }}</div>
      }

      <form class="card" (ngSubmit)="addMember()">
        <h2>Add Workspace Member</h2>
        <div class="grid">
          <label>
            Email
            <input type="email" name="email" [(ngModel)]="email" required />
          </label>
          <label>
            Display Name
            <input type="text" name="displayName" [(ngModel)]="displayName" required />
          </label>
          <label>
            Temporary Password (min 10 chars)
            <input type="password" name="temporaryPassword" [(ngModel)]="temporaryPassword" minlength="10" required />
          </label>
          <label>
            Role Preset
            <select name="role" [(ngModel)]="role">
              <option value="Admin">Admin</option>
              <option value="Operator">Operator</option>
              <option value="Packer">Packer</option>
            </select>
          </label>
        </div>

        <fieldset class="perms">
          <legend>Optional Extra Permissions (on top of role preset)</legend>
          @for (perm of allPermissions; track perm) {
            <label class="perm-chip">
              <input
                type="checkbox"
                [checked]="selectedExtras().includes(perm)"
                (change)="toggleExtra(perm)"
              />
              <span>{{ perm }}</span>
            </label>
          }
        </fieldset>

        <button type="submit">Add Member</button>
      </form>

      <div class="card">
        <h2>Current Members ({{ members().length }})</h2>
        <table>
          <thead>
            <tr>
              <th>User</th>
              <th>Role</th>
              <th>Extra Permissions</th>
              <th>Status</th>
              <th>Actions</th>
            </tr>
          </thead>
          <tbody>
            @for (m of members(); track m.userId) {
              <tr>
                <td>
                  <strong>{{ m.displayName }}</strong><br />
                  <small>{{ m.email }}</small>
                </td>
                <td>{{ m.role }}</td>
                <td>{{ m.extraPermissions.length > 0 ? m.extraPermissions.join(', ') : '—' }}</td>
                <td>
                  {{ m.isDisabled ? 'Disabled' : m.mustChangePassword ? 'Password Reset Pending' : 'Active' }}
                </td>
                <td class="actions">
                  <button
                    type="button"
                    [disabled]="!m.isDisabled && m.userId === session.userId()"
                    [title]="!m.isDisabled && m.userId === session.userId() ? 'Cannot disable your own account' : ''"
                    (click)="toggleDisabled(m)"
                  >
                    {{ m.isDisabled ? 'Enable' : 'Disable' }}
                  </button>
                  <button type="button" (click)="revokeSessions(m)">Revoke Sessions</button>
                </td>
              </tr>
            }
          </tbody>
        </table>
      </div>
    </section>
  `,
  styles: `
    .page { display: flex; flex-direction: column; gap: 1.25rem; }
    .card { padding: 1rem 1.25rem; border: 1px solid #d1d5db; border-radius: 8px; background: #fff; }
    .grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(210px, 1fr)); gap: 0.75rem; margin-bottom: 1rem; }
    label { display: flex; flex-direction: column; gap: 0.25rem; font-weight: 500; }
    input, select { padding: 0.45rem 0.65rem; border: 1px solid #9ca3af; border-radius: 6px; }
    .perms { display: flex; flex-wrap: wrap; gap: 0.5rem 1rem; border: 1px solid #e5e7eb; border-radius: 6px; padding: 0.75rem; margin-bottom: 1rem; }
    .perm-chip { flex-direction: row; align-items: center; gap: 0.35rem; font-weight: 400; font-size: 0.9rem; }
    button { padding: 0.45rem 0.85rem; border: 1px solid #1d4ed8; border-radius: 6px; background: #1d4ed8; color: #fff; cursor: pointer; }
    .actions { display: flex; gap: 0.5rem; }
    .actions button { background: #fff; color: #1f2937; border-color: #9ca3af; }
    .actions button:disabled { opacity: 0.45; cursor: not-allowed; }
    table { width: 100%; border-collapse: collapse; }
    th, td { text-align: left; padding: 0.5rem; border-bottom: 1px solid #e5e7eb; }
    .alert { padding: 0.75rem; border-radius: 6px; background: #eff6ff; color: #1e3a8a; }
  `,
})
export class TeamPageComponent implements OnInit {
  private readonly http = inject(HttpClient);
  protected readonly session = inject(TenantSessionService);

  protected readonly allPermissions = ALL_PERMISSIONS;
  protected readonly members = signal<TeamMemberDto[]>([]);
  protected readonly selectedExtras = signal<string[]>([]);
  protected readonly statusMessage = signal('');

  protected email = '';
  protected displayName = '';
  protected temporaryPassword = '';
  protected role = 'Operator';

  async ngOnInit(): Promise<void> {
    await this.loadMembers();
  }

  protected toggleExtra(perm: string): void {
    const current = this.selectedExtras();
    this.selectedExtras.set(
      current.includes(perm) ? current.filter((p) => p !== perm) : [...current, perm]
    );
  }

  protected async loadMembers(): Promise<void> {
    try {
      const list = await firstValueFrom(this.http.get<TeamMemberDto[]>('/api/team/members'));
      this.members.set(list);
    } catch {
      this.statusMessage.set('Unable to load team members (requires users:manage permission).');
    }
  }

  protected async addMember(): Promise<void> {
    this.statusMessage.set('');
    try {
      await firstValueFrom(
        this.http.post<TeamMemberDto>('/api/team/members', {
          email: this.email,
          displayName: this.displayName,
          temporaryPassword: this.temporaryPassword,
          role: this.role,
          extraPermissions: this.selectedExtras(),
        })
      );
      this.email = '';
      this.displayName = '';
      this.temporaryPassword = '';
      this.selectedExtras.set([]);
      this.statusMessage.set('Member provisioned (must change password on first sign-in).');
      await this.loadMembers();
    } catch {
      this.statusMessage.set('Failed to add member. Check email and password (min 10 chars).');
    }
  }

  protected async toggleDisabled(member: TeamMemberDto): Promise<void> {
    try {
      await firstValueFrom(
        this.http.put<TeamMemberDto>(`/api/team/members/${member.userId}`, {
          role: member.role,
          extraPermissions: member.extraPermissions,
          disabled: !member.isDisabled,
        })
      );
      this.statusMessage.set(member.isDisabled ? `Re-enabled ${member.email}.` : `Disabled ${member.email} and revoked sessions.`);
      await this.loadMembers();
    } catch {
      this.statusMessage.set(`Failed to update access for ${member.email}.`);
    }
  }

  protected async revokeSessions(member: TeamMemberDto): Promise<void> {
    try {
      await firstValueFrom(this.http.post(`/api/team/members/${member.userId}/revoke-sessions`, {}));
      this.statusMessage.set(`Revoked active sessions for ${member.email}.`);
    } catch {
      this.statusMessage.set(`Failed to revoke sessions for ${member.email}.`);
    }
  }
}
