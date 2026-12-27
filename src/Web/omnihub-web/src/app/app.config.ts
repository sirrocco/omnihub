import { ApplicationConfig, inject, provideAppInitializer, provideBrowserGlobalErrorListeners } from '@angular/core';
import { provideRouter } from '@angular/router';
import { HttpClient, provideHttpClient, withFetch, withInterceptors } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';
import { routes } from './app.routes';
import { TenantSessionService, tenantContextInterceptor } from './core/tenant-session.service';

interface TenantDescriptorResponse {
  tenantId: { value: string };
  slug: string;
  name: string;
  cellId: string;
}

export const appConfig: ApplicationConfig = {
  providers: [
    provideBrowserGlobalErrorListeners(),
    provideRouter(routes),
    provideHttpClient(withFetch(), withInterceptors([tenantContextInterceptor])),
    provideAppInitializer(async () => {
      const session = inject(TenantSessionService);
      const http = inject(HttpClient);
      const slug = session.tenantSlug();
      try {
        const tenant = await firstValueFrom(
          http.get<TenantDescriptorResponse>(`/api/tenants/by-slug/${encodeURIComponent(slug)}`)
        );
        if (tenant?.tenantId?.value) {
          session.setTenant(tenant.tenantId.value, tenant.slug, tenant.cellId);
        }
      } catch {
        // Allow UI to boot cleanly even if backend is offline (e.g. standalone Playwright runs).
      }
    }),
  ],
};
