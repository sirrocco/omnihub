# Local Vendure Demo Storefront (Phase 5)

`demo/vendure-store` provides a self-hosted **Vendure v3** webstore (Admin GraphQL API + Shop GraphQL API backed by the `vendure_demo` schema in our local PostgreSQL 16 service) to test **`OmniHub.Connectors.Vendure`** end-to-end without external sandbox approvals.

## Option A: Run via Docker / Podman Compose
```bash
docker compose --profile demo up --build
# or with Podman:
podman compose --profile demo up --build
```
The container auto-populates initial countries, tax rates, shipping, and payment methods on first boot and listens on:
- **Admin GraphQL API & Playground:** `http://localhost:3000/admin-api`
- **Shop GraphQL API & Playground:** `http://localhost:3000/shop-api`
- **Default Superadmin Credentials:** `superadmin` / `superadmin_dev`

## Option B: Run Directly with Node.js
```bash
cd demo/vendure-store
npm install
npm run build
npm run populate
npm start
```

## Connecting `OmniHub.ConnectorWorker`
Configure `Connectors:Vendure` in `appsettings.Development.json` or environment variables:
```json
{
  "Connectors": {
    "Vendure": {
      "AdminApiUrl": "http://localhost:3000/admin-api",
      "AdminUsername": "superadmin",
      "AdminPassword": "superadmin_dev",
      "WebhookSecret": "vendure-webhook-secret"
    }
  }
}
```
`VendureAuthHandler` automatically logs in via the Vendure `login` mutation, caches the `vendure-auth-token` Bearer header, and refreshes it transparently on `401 Unauthorized`.
