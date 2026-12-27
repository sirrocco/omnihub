# OmniHub — Antigravity Quick Start & Phase 0 Kickoff

> See [ROADMAP.md](ROADMAP.md) for the full staged delivery plan (PoC Phases 0–3 → Merchant MVP Phases 4–5 → Scale Phases 6–7).

## 1. Initialize & Trust Workspace
```bash
cd OmniHub
git init
git add .
git commit -m "chore: seed ADRs and Antigravity agent rules"
```

1. Open the `OmniHub/` folder in Google Antigravity (or run `agy --new-project` in CLI) and **trust the workspace**.
2. Verify in Antigravity Customizations/Rules that `AGENTS.md`, both `.agents/rules/*.md` files, and all four skills (`new-module`, `new-connector`, `software-design`, `data-intensive-design`) loaded cleanly.

## 2. Phase 0 Kickoff Prompt
Switch Antigravity to **Planning mode** and paste:

```text
Read AGENTS.md and all ADRs in docs/adr/.

Scaffold Phase 0 of the OmniHub .NET solution:
1. Create Directory.Build.props (latest installed .NET TFM, LangVersion=latest, nullable enabled, TreatWarningsAsErrors), Directory.Packages.props (Central Package Management), and OmniHub.slnx.
2. Create Platform projects: OmniHub.Platform.Abstractions (TenantId, ITenantContext, ITenantStorageRouter), OmniHub.Platform.Data (ITenantDbRouter, StaticSingleCellResolver, TenantDbRouter with Npgsql PrivateAssets="all"), and OmniHub.Platform.Messaging (stub registration).
3. Create the ControlPlane, Inventory, and Orders module pairs (*.Contracts + *.Module) with strict internal visibility and the single public *Module registration class.
4. Create src/Host/OmniHub.Api (minimal Program.cs composition root), src/Host/OmniHub.EdgeProxy (YARP BFF skeleton), docker-compose.yml (PostgreSQL 16 + Valkey), and tests/OmniHub.ArchTests with all 6 NetArchTest boundary rules plus the static SQL table-ownership check.
5. Run `dotnet build` and `dotnet test` and fix any issues until green.

Do not implement business endpoints or inventory SQL yet—keep Phase 0 purely to the verified skeleton and boundary tests.
```

## 3. Subsequent Skills Available
- `/new-module Catalog` — Scaffold a new bounded context module pair (`*.Contracts` + `*.Module`).
- `/new-connector Allegro marketplace` — Scaffold an isolated marketplace connector.
- `/new-connector InPost courier` — Scaffold an isolated courier connector with split Read/SideEffect Polly v8 pipelines.
- `/software-design` — Run an APOSD *Design It Twice* session or audit code for shallow layers, information leakage, and exception explosion.
- `/data-intensive-design` — Run a DDIA audit for concurrency anomalies, lock ordering, mixed-version schema evolution, and network partial failures.
