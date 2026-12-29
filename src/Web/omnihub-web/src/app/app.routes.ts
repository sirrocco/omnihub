import { Routes } from '@angular/router';
import { authGuard, permissionGuard } from './core/tenant-session.service';
import { OrdersPageComponent } from './features/orders/orders-page.component';
import { PackingStationPageComponent } from './features/packing/packing-station-page.component';
import { InventoryPageComponent } from './features/inventory/inventory-page.component';
import { CatalogPageComponent } from './features/catalog/catalog-page.component';
import { AutomationsPageComponent } from './features/automations/automations-page.component';
import { IntegrationsPageComponent } from './features/integrations/integrations-page.component';
import { LoginPageComponent } from './features/auth/login-page.component';
import { ChangePasswordPageComponent } from './features/auth/change-password-page.component';
import { TeamPageComponent } from './features/team/team-page.component';

export const routes: Routes = [
  { path: '', pathMatch: 'full', redirectTo: 'orders' },
  { path: 'login', component: LoginPageComponent },
  { path: 'change-password', component: ChangePasswordPageComponent, canActivate: [authGuard] },
  { path: 'orders', component: OrdersPageComponent, canActivate: [authGuard] },
  { path: 'packing', component: PackingStationPageComponent, canActivate: [authGuard] },
  { path: 'inventory', component: InventoryPageComponent, canActivate: [authGuard] },
  { path: 'catalog', component: CatalogPageComponent, canActivate: [authGuard] },
  { path: 'automations', component: AutomationsPageComponent, canActivate: [authGuard] },
  { path: 'integrations', component: IntegrationsPageComponent, canActivate: [authGuard] },
  { path: 'team', component: TeamPageComponent, canActivate: [authGuard, permissionGuard('users:manage')] },
];
