import { Component, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { TenantSessionService } from '../../core/tenant-session.service';

@Component({
  selector: 'app-change-password-page',
  standalone: true,
  imports: [FormsModule],
  template: `
    <section class="auth-card">
      <h1>Change Your Password</h1>
      <p class="subtitle">
        You must set a new password (minimum 10 characters) before accessing
        <strong>{{ session.workspaceHost() }}</strong>.
      </p>

      @if (errorMessage()) {
        <div class="alert error" role="alert">{{ errorMessage() }}</div>
      }

      <form (ngSubmit)="submit()">
        <label>
          Current / Temporary Password
          <input
            type="password"
            name="currentPassword"
            [(ngModel)]="currentPassword"
            autocomplete="current-password"
            required
          />
        </label>

        <label>
          New Password (min 10 characters)
          <input
            type="password"
            name="newPassword"
            [(ngModel)]="newPassword"
            autocomplete="new-password"
            minlength="10"
            required
          />
        </label>

        <button type="submit" [disabled]="submitting()">
          {{ submitting() ? 'Updating…' : 'Update Password' }}
        </button>
      </form>
    </section>
  `,
  styles: `
    .auth-card { max-width: 440px; margin: 3rem auto; padding: 1.5rem; border: 1px solid #d1d5db; border-radius: 8px; background: #fff; }
    .subtitle { color: #4b5563; margin-bottom: 1rem; }
    form { display: flex; flex-direction: column; gap: 1rem; }
    label { display: flex; flex-direction: column; gap: 0.25rem; font-weight: 500; }
    input { padding: 0.5rem 0.75rem; border: 1px solid #9ca3af; border-radius: 6px; }
    button { padding: 0.65rem 1rem; border: 0; border-radius: 6px; background: #1d4ed8; color: #fff; font-weight: 600; cursor: pointer; }
    button:disabled { opacity: 0.6; cursor: not-allowed; }
    .alert.error { padding: 0.75rem; border-radius: 6px; background: #fee2e2; color: #991b1b; margin-bottom: 1rem; }
  `,
})
export class ChangePasswordPageComponent {
  protected readonly session = inject(TenantSessionService);
  private readonly router = inject(Router);

  protected currentPassword = '';
  protected newPassword = '';
  protected readonly submitting = signal(false);
  protected readonly errorMessage = signal('');

  protected async submit(): Promise<void> {
    this.errorMessage.set('');
    if (this.newPassword.length < 10) {
      this.errorMessage.set('New password must be at least 10 characters long.');
      return;
    }

    this.submitting.set(true);
    try {
      await this.session.changePassword(this.currentPassword, this.newPassword);
      await this.router.navigateByUrl('/orders');
    } catch {
      this.errorMessage.set('Could not update password. Verify your current password and try again.');
    } finally {
      this.submitting.set(false);
    }
  }
}
