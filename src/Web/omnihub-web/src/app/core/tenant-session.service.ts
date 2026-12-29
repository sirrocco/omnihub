import { Injectable, computed, inject, signal } from '@angular/core';
import { HttpClient, HttpInterceptorFn } from '@angular/common/http';
import { CanActivateFn, Router } from '@angular/router';
import { firstValueFrom } from 'rxjs';

const RESERVED_SUBDOMAINS = new Set(['app', 'api', 'webhooks', 'admin', 'status', 'www', 'auth', 'cdn', 'localhost']);

export interface BffSessionResponse {
  authenticated: boolean;
  userId?: string;
  email?: string;
  displayName?: string;
  tenantId?: string;
  tenantSlug?: string;
  role?: string;
  permissions?: string[];
  isPlatformAdmin?: boolean;
  mustChangePassword?: boolean;
}

@Injectable({ providedIn: 'root' })
export class TenantSessionService {
  private readonly http = inject(HttpClient);
  private readonly slugSignal = signal<string>(this.detectSubdomainSlug());
  private readonly tenantIdSignal = signal<string>('');
  private readonly cellIdSignal = signal<string>('shared-1');
  private readonly authenticatedSignal = signal<boolean>(false);
  private readonly bffCheckedSignal = signal<boolean>(false);
  private readonly bffAvailableSignal = signal<boolean>(false);
  private readonly userIdSignal = signal<string>('');
  private readonly emailSignal = signal<string>('');
  private readonly displayNameSignal = signal<string>('');
  private readonly roleSignal = signal<string>('');
  private readonly permissionsSignal = signal<string[]>([]);
  private readonly isPlatformAdminSignal = signal<boolean>(false);
  private readonly mustChangePasswordSignal = signal<boolean>(false);

  readonly tenantSlug = this.slugSignal.asReadonly();
  readonly tenantId = this.tenantIdSignal.asReadonly();
  readonly cellId = this.cellIdSignal.asReadonly();
  readonly authenticated = this.authenticatedSignal.asReadonly();
  readonly bffAvailable = this.bffAvailableSignal.asReadonly();
  readonly userId = this.userIdSignal.asReadonly();
  readonly email = this.emailSignal.asReadonly();
  readonly displayName = this.displayNameSignal.asReadonly();
  readonly role = this.roleSignal.asReadonly();
  readonly permissions = this.permissionsSignal.asReadonly();
  readonly isPlatformAdmin = this.isPlatformAdminSignal.asReadonly();
  readonly mustChangePassword = this.mustChangePasswordSignal.asReadonly();
  readonly workspaceHost = computed(() => `${this.slugSignal()}.localhost`);

  hasPermission(permission: string): boolean {
    return this.isPlatformAdminSignal() || this.permissionsSignal().includes(permission);
  }

  setTenant(tenantId: string, slug: string, cellId = 'shared-1'): void {
    this.tenantIdSignal.set(tenantId);
    this.slugSignal.set(slug);
    this.cellIdSignal.set(cellId);
  }

  async ensureSessionLoaded(force = false): Promise<boolean> {
    if (this.bffCheckedSignal() && !force) {
      return !this.bffAvailableSignal() || this.authenticatedSignal();
    }

    try {
      const resp = await firstValueFrom(this.http.get<BffSessionResponse>('/bff/me'));
      if (typeof resp?.authenticated !== 'boolean') {
        this.authenticatedSignal.set(false);
        return false;
      }

      this.bffAvailableSignal.set(true);
      this.bffCheckedSignal.set(true);
      this.applySession(resp);
      return resp.authenticated;
    } catch {
      // Fail closed on any /bff/me error (never bypass auth or permanently cache failure).
      this.bffAvailableSignal.set(true);
      this.authenticatedSignal.set(false);
      return false;
    }
  }

  async login(email: string, password: string): Promise<BffSessionResponse> {
    const resp = await firstValueFrom(
      this.http.post<BffSessionResponse>('/bff/login', {
        email: email.trim(),
        password,
        tenantSlug: this.slugSignal(),
      })
    );
    this.bffAvailableSignal.set(true);
    this.bffCheckedSignal.set(true);
    this.applySession(resp);
    return resp;
  }

  async changePassword(currentPassword: string, newPassword: string): Promise<void> {
    await firstValueFrom(
      this.http.post<void>('/bff/change-password', { currentPassword, newPassword })
    );
    this.mustChangePasswordSignal.set(false);
  }

  async logout(): Promise<void> {
    try {
      await firstValueFrom(this.http.post<void>('/bff/logout', {}));
    } catch {
      // Best-effort server revoke
    }

    this.authenticatedSignal.set(false);
    this.userIdSignal.set('');
    this.emailSignal.set('');
    this.displayNameSignal.set('');
    this.roleSignal.set('');
    this.permissionsSignal.set([]);
    this.isPlatformAdminSignal.set(false);
    this.mustChangePasswordSignal.set(false);
  }

  private applySession(resp: BffSessionResponse): void {
    this.authenticatedSignal.set(resp.authenticated);
    if (resp.authenticated) {
      if (resp.tenantId) this.tenantIdSignal.set(resp.tenantId);
      if (resp.tenantSlug) this.slugSignal.set(resp.tenantSlug);
      this.userIdSignal.set(resp.userId ?? '');
      this.emailSignal.set(resp.email ?? '');
      this.displayNameSignal.set(resp.displayName ?? resp.email ?? '');
      this.roleSignal.set(resp.role ?? '');
      this.permissionsSignal.set(resp.permissions ?? []);
      this.isPlatformAdminSignal.set(Boolean(resp.isPlatformAdmin));
      this.mustChangePasswordSignal.set(Boolean(resp.mustChangePassword));
    } else {
      this.userIdSignal.set('');
      this.emailSignal.set('');
      this.displayNameSignal.set('');
      this.roleSignal.set('');
      this.permissionsSignal.set([]);
      this.isPlatformAdminSignal.set(false);
      this.mustChangePasswordSignal.set(false);
    }
  }

  private detectSubdomainSlug(): string {
    const host = typeof window !== 'undefined' ? window.location.hostname : 'demo.localhost';
    const firstLabel = host.split('.')[0]?.toLowerCase() ?? 'demo';
    return RESERVED_SUBDOMAINS.has(firstLabel) ? 'demo' : firstLabel;
  }
}

export const authGuard: CanActivateFn = async (_route, state) => {
  const session = inject(TenantSessionService);
  const router = inject(Router);

  const ok = await session.ensureSessionLoaded();
  if (!ok) {
    return router.createUrlTree(['/login']);
  }

  if (session.mustChangePassword() && !state.url.startsWith('/change-password')) {
    return router.createUrlTree(['/change-password']);
  }

  return true;
};

export function permissionGuard(requiredPermission: string): CanActivateFn {
  return async () => {
    const session = inject(TenantSessionService);
    const router = inject(Router);
    await session.ensureSessionLoaded();
    return session.hasPermission(requiredPermission) ? true : router.createUrlTree(['/orders']);
  };
}

export const tenantContextInterceptor: HttpInterceptorFn = (req, next) => {
  const session = inject(TenantSessionService);
  const tenantId = session.tenantId();
  const slug = session.tenantSlug();

  const headers: Record<string, string> = {};
  if (tenantId) {
    headers['X-Tenant-Id'] = tenantId;
  }
  if (slug) {
    headers['X-Tenant-Slug'] = slug;
  }

  return Object.keys(headers).length > 0
    ? next(req.clone({ setHeaders: headers }))
    : next(req);
};
