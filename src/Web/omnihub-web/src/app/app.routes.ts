import { Routes } from '@angular/router';
import { OrdersPageComponent } from './features/orders/orders-page.component';
import { PackingStationPageComponent } from './features/packing/packing-station-page.component';
import { InventoryPageComponent } from './features/inventory/inventory-page.component';
import { CatalogPageComponent } from './features/catalog/catalog-page.component';
import { AutomationsPageComponent } from './features/automations/automations-page.component';
import { IntegrationsPageComponent } from './features/integrations/integrations-page.component';

export const routes: Routes = [
  { path: '', pathMatch: 'full', redirectTo: 'orders' },
  { path: 'orders', component: OrdersPageComponent },
  { path: 'packing', component: PackingStationPageComponent },
  { path: 'inventory', component: InventoryPageComponent },
  { path: 'catalog', component: CatalogPageComponent },
  { path: 'automations', component: AutomationsPageComponent },
  { path: 'integrations', component: IntegrationsPageComponent },
];
