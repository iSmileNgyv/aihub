# AI Hub (.NET center)

Modular monolith (.NET 10). See `AGENTS.md` for layout and rules, `contracts/` for the API/runner contracts.

## Prerequisites
- .NET SDK 10 (`global.json`), Docker.
- Keycloak at `http://localhost:8180`, realm `iso` (access tokens carry audience `aihub-api`, client `aihub-web`).

## Run with Aspire (Postgres + api + worker)
```
dotnet run --project src/AiHub.AppHost
```
The dashboard URL is printed on start. The api instance migrates the database on startup.

## Run the host alone
```
docker run -d --name aihub-pg -p 5433:5432 -e POSTGRES_USER=aihub -e POSTGRES_PASSWORD=aihub -e POSTGRES_DB=aihub postgres:17-alpine
dotnet run --project src/AiHub.Host
```
Defaults live in `src/AiHub.Host/appsettings.Development.json` (connection string `aihub`, Keycloak authority,
`Database:MigrateOnStartup=true`). API: `http://localhost:5080/api/v1`, docs: `/scalar`, OpenAPI: `/openapi/v1.json`.
Health: `/health`, `/alive`.

Platform admins: `Platform:AdminUserIds` (token `sub` values); every platform-admin action is audited in `tenancy.platform_audit_log`.

Roles: `AiHub:Roles` = `Api`, `Worker` or `Api,Worker` (env: `AiHub__Roles`).

Telemetry: set `OTEL_EXPORTER_OTLP_ENDPOINT` to enable the OTLP exporter.

## Quick check
```
curl -H "Authorization: Bearer $TOKEN" http://localhost:5080/api/v1/me
curl -X POST -H "Authorization: Bearer $TOKEN" -H "Idempotency-Key: $(uuidgen)" -H "Content-Type: application/json" \
  -d '{"name":"Acme"}' http://localhost:5080/api/v1/tenants
```

## Tests
```
dotnet test        # integration tests start a Postgres container (Docker required)
```
Tests sign their own JWTs; Keycloak is not needed.
