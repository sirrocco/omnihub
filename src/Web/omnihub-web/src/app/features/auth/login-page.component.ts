import { Component, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { HttpErrorResponse } from '@angular/common/http';
import { TenantSessionService } from '../../core/tenant-session.service';

@Component({
  selector: 'app-login-page',
  standalone: true,
  imports: [FormsModule],
  template: `
    <section class="auth-card">
      <h1>Sign in to OmniHub</h1>
      <p class="subtitle">Workspace: <strong>{{ session.workspaceHost() }}</strong></p>

      @if (errorMessage()) {
        <div class="alert error" role="alert">{{ errorMessage() }}</div>
      }

      <form (ngSubmit)="submit()">
        <label>
          Email
          <input
            type="email"
            name="email"
            [(ngModel)]="email"
            autocomplete="username"
            required
          />
        </label>

        <label>
          Password
          <input
            type="password"
            name="password"
            [(ngModel)]="password"
            autocomplete="current-password"
            required
          />
        </label>

        <button type="submit" [disabled]="submitting()">
          {{ submitting() ? 'Signing in…' : 'Sign In' }}
        </button>
      </form>
    </section>
  `,
  styles: `
    .auth-card { max-width: 420px; margin: 3rem auto; padding: 1.5rem; border: 1px solid #d1d5db; border-radius: 8px; background: #fff; }
    .subtitle { color: #4b5563; margin-bottom: 1rem; }
    form { display: flex; flex-direction: column; gap: 1rem; }
    label { display: flex; flex-direction: column; gap: 0.25rem; font-weight: 500; }
    input { padding: 0.5rem 0.75rem; border: 1px solid #9ca3af; border-radius: 6px; }
    button { padding: 0.65rem 1rem; border: 0; border-radius: 6px; background: #1d4ed8; color: #fff; font-weight: 600; cursor: pointer; }
    button:disabled { opacity: 0.6; cursor: not-allowed; }
    .alert.error { padding: 0.75rem; border-radius: 6px; background: #fee2e2; color: #991b1b; margin-bottom: 1rem; }
  `,
})
export class LoginPageComponent {
  protected readonly session = inject(TenantSessionService);
  private readonly router = inject(Router);

  protected email = '';
  protected password = '';
  protected readonly submitting = signal(false);
  protected readonly errorMessage = signal('');

  protected async submit(): Promise<void> {
    this.errorMessage.set('');
    this.submitting.set(true);
    try {
      const resp = await this.session.login(this.email, this.password);
      if (resp.mustChangePassword) {
        await this.router.navigateByUrl('/change-password');
      } else {
        await this.router.navigateByUrl('/orders');
      }
    } catch (err) {
      if (err instanceof HttpErrorResponse && err.status === 423) {
        this.errorMessage.set('Account temporarily locked due to too many failed attempts. Please try again later.');
      } else if (err instanceof HttpErrorResponse && err.status === 429) {
        this.errorMessage.set('Too many login attempts. Please wait a minute and try again.');
      } else {
        this.errorMessage.set('Invalid email or password.');
      }
    } finally {
      this.submitting.set(false);
    }
  }
}
