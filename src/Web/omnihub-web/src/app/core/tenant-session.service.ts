import { Injectable, computed, signal } from '@angular/core';
import { HttpInterceptorFn } from '@angular/common/http';
import { inject } from '@angular/core';

const RESERVED_SUBDOMAINS = new Set(['app', 'api', 'webhooks', 'admin', 'status', 'www', 'auth', 'cdn', 'localhost']);

@Injectable({ providedIn: 'root' })
export class TenantSessionService {
  private readonly slugSignal = signal<string>(this.detectSubdomainSlug());
  private readonly tenantIdSignal = signal<string>('');
  private readonly cellIdSignal = signal<string>('shared-1');

  readonly tenantSlug = this.slugSignal.asReadonly();
  readonly tenantId = this.tenantIdSignal.asReadonly();
  readonly cellId = this.cellIdSignal.asReadonly();
  readonly workspaceHost = computed(() => `${this.slugSignal()}.localhost`);

  setTenant(tenantId: string, slug: string, cellId = 'shared-1'): void {
    this.tenantIdSignal.set(tenantId);
    this.slugSignal.set(slug);
    this.cellIdSignal.set(cellId);
  }

  private detectSubdomainSlug(): string {
    const host = typeof window !== 'undefined' ? window.location.hostname : 'demo.localhost';
    const firstLabel = host.split('.')[0]?.toLowerCase() ?? 'demo';
    return RESERVED_SUBDOMAINS.has(firstLabel) ? 'demo' : firstLabel;
  }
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
