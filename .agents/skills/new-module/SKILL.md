---
name: new-module
description: Scaffolds a new OmniHub bounded-context module (*.Contracts and *.Module projects, internal registration facade, DbUp migrations folder, .slnx registration, and NetArchTest wiring). Use when creating a new domain module; do not use for external marketplace/carrier connectors.
---

# Scaffold a New OmniHub Module

When asked to create a module named `{Name}` (e.g., `Billing`, `Returns`, `Catalog`):

1. **Create two projects** under `src/Modules/{Name}/`:
   - `OmniHub.{Name}.Contracts` — references ONLY `OmniHub.Platform.Abstractions`.
   - `OmniHub.{Name}.Module` — references `OmniHub.{Name}.Contracts`, `OmniHub.Platform.Data`, `OmniHub.Platform.Messaging`, `Dapper`, and `Microsoft.AspNetCore.App` (`FrameworkReference`). Never add a direct `Npgsql` package reference.
2. **Add an embedded `Migrations/` folder** inside `OmniHub.{Name}.Module` with an initial `0001_init.sql` creating the `{name}` schema (every table must include `tenant_id UUID NOT NULL` and UUIDv7 primary keys; zero cross-tenant or cross-plane foreign keys).
3. **Create a single `public static class {Name}Module`** exposing `Add{Name}Module(IServiceCollection)` and `Map{Name}Endpoints(IEndpointRouteBuilder)`. Mark all other classes `internal`.
4. **Register both projects** in `OmniHub.slnx` under `/src/Modules/`.
5. **Wire registration** in `src/Host/OmniHub.Api/Program.cs` and add `typeof({Name}Module).Assembly` to `DataPlaneModules` in `tests/OmniHub.ArchTests/ModularMonolithBoundaryTests.cs`.
6. **Verify** by running `dotnet build` and `dotnet test tests/OmniHub.ArchTests`.
