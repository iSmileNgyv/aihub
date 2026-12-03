# AI Hub (.NET) — agent guide

Modular monolith, .NET 10. Contracts (`contracts/`) are owned elsewhere: never edit `contracts/` or `runner/` from here.

## Layout
- `src/AiHub.Host` — single host; roles from config `AiHub:Roles` (`Api`, `Worker`, or both).
- `src/AiHub.BuildingBlocks` — ProblemDetails (RFC 9457 + `code`, `trace_id`), cursor pagination, prefixed ULID ids, Idempotency-Key middleware (Postgres, 24h), `ICurrentUser`/`ICurrentTenant` (`AIHub-Tenant`), `TimeProvider` as clock, JWT auth setup.
- `src/AiHub.ServiceDefaults` — OpenTelemetry (traces/metrics/logs, OTLP when `OTEL_EXPORTER_OTLP_ENDPOINT` set), health, resilience.
- `src/AiHub.AppHost` — Aspire: Postgres + api + worker.
- `src/Modules/<Name>/AiHub.Modules.<Name>` + `.Contracts` — one pair per module (now: Tenancy).
- `tests/` — `AiHub.ArchitectureTests`, `AiHub.BuildingBlocks.Tests`, `AiHub.Modules.<Name>.Tests`.

## Commands
- Build: `dotnet build` (must be 0 warnings; warnings are errors).
- Test: `dotnet test` (integration tests need Docker: Testcontainers Postgres).
- Run: `dotnet run --project src/AiHub.Host` (needs Postgres, see README) or `dotnet run --project src/AiHub.AppHost`.
- Migration: `dotnet ef migrations add <Name> --project src/Modules/<M>/AiHub.Modules.<M> --output-dir Persistence/Migrations`, then make the generated migration class `internal`.

## Rules
- Only `.Contracts` is public. Everything else in a module is `internal`, except the single `<Name>Module : IModule` entry point. Tests use `InternalsVisibleTo`.
- Modules reference other modules only through `.Contracts`. No cross-module FKs, only ids. Enforced by `AiHub.ArchitectureTests`.
- One Postgres database, one schema and one `DbContext` per module. No repository layer: use the DbContext directly (Dapper for read-heavy queries).
- Vertical slices: `Features/<Feature>/` holds endpoint + handler + validator. Endpoints implement `IEndpoint` and are auto-mapped under `/api/v1`.
- Messaging: Wolverine with Postgres persistence (transactional outbox via `IDbContextOutbox<T>`). No MassTransit, no Hangfire. Do not name a non-message method `Handle*` in a Wolverine-scanned assembly.
- Auth: JWT bearer against Keycloak (`Authentication:Authority`, audience `aihub-api`). Identity only proves who you are; access is decided by `contracts/authz/AUTHZ.md`.
- Authorization: permissions and resource roles are declared in each module's `.Contracts` (e.g. `TenancyPermissions.Members.Invite`) as a `ModuleAuthorizationManifest` registered by the module; never write permission strings by hand. Every endpoint must call `.RequirePermission(...)` (call it before `.WithValidation`), `.AllowAnonymous()` or `.RequireAuthenticatedOnly()` (enforced by `EndpointAuthorizationTests`). Resource checks go through `IAuthorizer.CanAsync/VisibleIdsAsync` only; the tenant comes from `ICurrentTenant.GetAsync` (verifies membership). Access lives in the single `tenancy.grants` table: modules never create access tables. Any change to roles, grants or memberships goes through `TenantMutation` (bumps the tenant `authz_version`, which keys the `IPermissionCache`). Platform admins come from config `Platform:AdminUserIds`; their actions are written to `tenancy.platform_audit_log`.
- JSON is snake_case; errors are `application/problem+json`; ids are `<prefix>_<ULID>`; times are UTC.
- Async everywhere with `CancellationToken`. No magic strings: constants or Options. Code, identifiers and comments in English.
- Packages: central versions in `Directory.Packages.props`.
