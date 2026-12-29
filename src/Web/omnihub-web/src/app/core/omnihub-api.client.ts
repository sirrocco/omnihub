import { Injectable, inject } from '@angular/core';
import { HttpClient, HttpParams } from '@angular/common/http';
import { Observable } from 'rxjs';

export interface SkuDto {
  skuId: string;
  skuCode: string;
  name: string;
  barcode?: string | null;
  isBundle: boolean;
}

export interface ChannelListingDto {
  listingId: string;
  channelId: string;
  externalListingId: string;
  externalSku: string;
  skuId: string;
  packMultiplier: number;
  price: number;
  currency: string;
}

export interface InventoryBalanceSnapshot {
  tenantId: { value: string };
  warehouseId: string;
  skuId: string;
  onHandQty: number;
  reservedQty: number;
  availableQty: number;
  version: number;
}

export interface InventorySummaryDto {
  totalSkus: number;
  totalOnHand: number;
  totalReserved: number;
  totalAvailable: number;
  lowStockSkus: number;
  outOfStockSkus: number;
}

export interface InventoryLedgerEntryDto {
  ledgerId: string;
  warehouseId: string;
  binId?: string | null;
  skuId: string;
  movementType: string;
  onHandDelta: number;
  reservedDelta: number;
  unitCost?: number | null;
  currency?: string | null;
  referenceType: string;
  referenceId?: string | null;
  createdAt: string;
}

export interface OrderShippingAddressDto {
  recipientName?: string | null;
  company?: string | null;
  address1?: string | null;
  address2?: string | null;
  city?: string | null;
  province?: string | null;
  postalCode?: string | null;
  country?: string | null;
  phone?: string | null;
}

export interface OrderSummaryDto {
  orderId: string;
  channelId: string;
  externalOrderId: string;
  warehouseId: string;
  status: string;
  statusReason?: string | null;
  trackingNumber?: string | null;
  createdAt: string;
  externalOrderNumber?: string | null;
  placedAt?: string | null;
  customerName?: string | null;
  totalAmount: number;
  currency: string;
  financialStatus?: string | null;
  isCashOnDelivery: boolean;
}

export interface OrderResolvedLineDto {
  skuId: string;
  quantity: number;
  pickedQty: number;
  skuCode?: string | null;
  productName?: string | null;
}

export interface OrderDetailDto extends OrderSummaryDto {
  carrierCode?: string | null;
  customerEmail?: string | null;
  customerPhone?: string | null;
  shippingAddress?: OrderShippingAddressDto | null;
  paymentMethod?: string | null;
  customerNote?: string | null;
  resolvedLines: OrderResolvedLineDto[];
}

export interface CommitOrderPickResult {
  alreadyCommitted: boolean;
  orderStatus: string;
}

export interface RetryAllocationResult {
  orderId: string;
  status: string;
  alreadyAllocated: boolean;
  statusReason?: string | null;
}

export interface UnmatchedChannelListingDto {
  externalListingId: string;
  externalSku: string;
  title: string;
  price: number;
  currency: string;
}

export interface ListingSyncJobSnapshot {
  jobId: string;
  channelId: string;
  accountId: string;
  status: 'Pending' | 'Running' | 'Completed' | 'Failed';
  pagesProcessed: number;
  fetchedCount: number;
  linkedCount: number;
  createdSkusCount: number;
  stockSeededCount: number;
  unmatchedCount: number;
  retriedOrdersCount: number;
  allocatedOrdersCount: number;
  errorMessage?: string | null;
  unmatchedListings: UnmatchedChannelListingDto[];
  startedAt: string;
  completedAt?: string | null;
}

export interface SyncOrdersResponse {
  channelId: string;
  fetchedCount: number;
  ingestedCount: number;
  duplicateCount: number;
  reservedCount: number;
  unmappedCount: number;
  backorderedCount: number;
  nextCursor: string;
}

export interface ChannelFieldDescriptorDto {
  key: string;
  label: string;
  kind: 'text' | 'url' | 'secret' | 'number' | 'select';
  required: boolean;
  placeholder?: string | null;
  helpText?: string | null;
  options?: string[] | null;
}

export interface ShipmentParcelDto {
  parcelId: string;
  sequenceNumber: number;
  weightKg: number;
  lengthCm?: number | null;
  widthCm?: number | null;
  heightCm?: number | null;
  contents?: string | null;
}

export interface ShipmentDto {
  shipmentId: string;
  orderId: string;
  carrierCode: string;
  channelAccountId: string;
  serviceCode: string;
  status: string;
  idempotencyKey: string;
  trackingNumber?: string | null;
  carrierRef?: string | null;
  labelFormat: string;
  labelPaperSize: string;
  hasLabel: boolean;
  weightKg: number;
  cashOnDeliveryAmount: number;
  currency: string;
  pickupPointId?: string | null;
  channelNotified: boolean;
  safeErrorMessage?: string | null;
  attemptCount: number;
  createdAt: string;
  updatedAt: string;
  parcels: ShipmentParcelDto[];
}

export interface CreateShipmentRequest {
  orderId: string;
  carrierCode: string;
  idempotencyKey: string;
  channelAccountId?: string;
  serviceCode?: string;
  labelFormat?: string;
  labelPaperSize?: string;
  cashOnDeliveryAmount?: number;
  currency?: string;
  pickupPointId?: string;
  notes?: string;
  parcels?: Array<{ weightKg: number; contents?: string }>;
}

export interface ChannelDescriptorDto {
  channelId: string;
  displayName: string;
  kind: string;
  supportsListingSync: boolean;
  configFields: ChannelFieldDescriptorDto[];
}

export interface ChannelAccountSummaryDto {
  channelId: string;
  accountId: string;
  displayName: string;
  baseUrl: string;
  settings: Record<string, string>;
  configuredSecrets: string[];
  enabled: boolean;
  updatedAt: string;
}

@Injectable({ providedIn: 'root' })
export class OmniHubApiClient {
  private readonly http = inject(HttpClient);

  listSkus(): Observable<SkuDto[]> {
    return this.http.get<SkuDto[]>('/api/catalog/skus');
  }

  upsertSku(body: { skuCode: string; name: string; barcode?: string; isBundle?: boolean }): Observable<SkuDto> {
    return this.http.post<SkuDto>('/api/catalog/skus', body);
  }

  upsertListing(body: {
    channelId: string;
    externalListingId: string;
    externalSku: string;
    skuId: string;
    packMultiplier: number;
    price: number;
    currency: string;
  }): Observable<ChannelListingDto> {
    return this.http.post<ChannelListingDto>('/api/catalog/listings', body);
  }

  receiveStock(body: {
    warehouseId: string;
    binId: string;
    skuId: string;
    quantity: number;
    unitCost: number;
    currency: string;
    idempotencyKey: string;
    batchNumber?: string;
  }): Observable<void> {
    return this.http.post<void>('/api/inventory/receive', body);
  }

  getBalance(warehouseId: string, skuId: string): Observable<InventoryBalanceSnapshot> {
    return this.http.get<InventoryBalanceSnapshot>(`/api/inventory/balances/${warehouseId}/${skuId}`);
  }

  getInventorySummary(): Observable<InventorySummaryDto> {
    return this.http.get<InventorySummaryDto>('/api/inventory/summary');
  }

  listInventoryBalances(filter = 'all', limit = 100, offset = 0): Observable<InventoryBalanceSnapshot[]> {
    return this.http.get<InventoryBalanceSnapshot[]>(
      `/api/inventory/balances?filter=${encodeURIComponent(filter)}&limit=${limit}&offset=${offset}`
    );
  }

  listInventoryLedger(skuId?: string, limit = 50): Observable<InventoryLedgerEntryDto[]> {
    const query = skuId ? `?skuId=${encodeURIComponent(skuId)}&limit=${limit}` : `?limit=${limit}`;
    return this.http.get<InventoryLedgerEntryDto[]>(`/api/inventory/ledger${query}`);
  }

  adjustStock(body: {
    warehouseId: string;
    skuId: string;
    deltaQuantity: number;
    reason: string;
    idempotencyKey: string;
  }): Observable<void> {
    return this.http.post<void>('/api/inventory/adjust', body);
  }

  listOrders(status?: string): Observable<OrderSummaryDto[]> {
    const params = status && status !== 'ALL' ? new HttpParams().set('status', status) : undefined;
    return this.http.get<OrderSummaryDto[]>('/api/orders', { params });
  }

  getOrder(orderId: string): Observable<OrderDetailDto> {
    return this.http.get<OrderDetailDto>(`/api/orders/${orderId}`);
  }

  commitPick(
    orderId: string,
    body: { binId: string; skuId: string; quantity: number; idempotencyKey: string }
  ): Observable<CommitOrderPickResult> {
    return this.http.post<CommitOrderPickResult>(`/api/orders/${orderId}/pick`, body);
  }

  attachShipment(orderId: string, body: { carrierCode: string; trackingNumber: string }): Observable<void> {
    return this.http.post<void>(`/api/orders/${orderId}/shipment`, body);
  }

  retryAllocation(orderId: string): Observable<RetryAllocationResult> {
    return this.http.post<RetryAllocationResult>(`/api/orders/${orderId}/retry-allocation`, {});
  }

  cancelOrder(orderId: string, idempotencyKey: string): Observable<void> {
    return this.http.post<void>(`/api/orders/${orderId}/cancel`, { idempotencyKey });
  }

  syncChannelListings(
    channelId: string,
    body: {
      channelAccountId?: string;
      createMissingSkus?: boolean;
      importInitialStock?: boolean;
      retryUnmappedOrders?: boolean;
    }
  ): Observable<ListingSyncJobSnapshot> {
    return this.http.post<ListingSyncJobSnapshot>(`/api/integrations/${encodeURIComponent(channelId)}/sync-listings`, body);
  }

  getListingSyncJob(jobId: string): Observable<ListingSyncJobSnapshot> {
    return this.http.get<ListingSyncJobSnapshot>(`/api/integrations/sync-jobs/${encodeURIComponent(jobId)}`);
  }

  syncChannelOrders(
    channelId: string,
    body: { channelAccountId?: string; sinceIso?: string }
  ): Observable<ListingSyncJobSnapshot> {
    return this.http.post<ListingSyncJobSnapshot>(`/api/integrations/${encodeURIComponent(channelId)}/sync-orders`, body);
  }

  listChannelDescriptors(): Observable<ChannelDescriptorDto[]> {
    return this.http.get<ChannelDescriptorDto[]>('/api/integrations/channels');
  }

  listChannelAccounts(): Observable<ChannelAccountSummaryDto[]> {
    return this.http.get<ChannelAccountSummaryDto[]>('/api/integrations/accounts');
  }

  createChannelAccount(
    channelId: string,
    body: { displayName: string; fields: Record<string, string>; enabled?: boolean }
  ): Observable<ChannelAccountSummaryDto> {
    return this.http.post<ChannelAccountSummaryDto>(
      `/api/integrations/accounts/${encodeURIComponent(channelId)}`,
      body
    );
  }

  saveChannelAccount(
    channelId: string,
    accountId: string,
    body: { displayName?: string; fields: Record<string, string>; enabled?: boolean }
  ): Observable<ChannelAccountSummaryDto> {
    return this.http.put<ChannelAccountSummaryDto>(
      `/api/integrations/accounts/${encodeURIComponent(channelId)}/${encodeURIComponent(accountId)}`,
      body
    );
  }

  deleteChannelAccount(channelId: string, accountId: string): Observable<void> {
    return this.http.delete<void>(
      `/api/integrations/accounts/${encodeURIComponent(channelId)}/${encodeURIComponent(accountId)}`
    );
  }

  listShipments(orderId?: string): Observable<ShipmentDto[]> {
    const query = orderId ? `?orderId=${encodeURIComponent(orderId)}` : '';
    return this.http.get<ShipmentDto[]>(`/api/shipments${query}`);
  }

  createShipment(body: CreateShipmentRequest): Observable<ShipmentDto> {
    return this.http.post<ShipmentDto>('/api/shipments', body);
  }

  cancelShipment(shipmentId: string): Observable<ShipmentDto> {
    return this.http.post<ShipmentDto>(`/api/shipments/${encodeURIComponent(shipmentId)}/cancel`, {});
  }

  downloadShipmentLabel(shipmentId: string): Observable<Blob> {
    return this.http.get(`/api/shipments/${encodeURIComponent(shipmentId)}/label`, {
      responseType: 'blob',
    });
  }
}
