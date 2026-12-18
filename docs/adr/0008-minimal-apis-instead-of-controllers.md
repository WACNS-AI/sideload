# ADR 0008: Minimal APIs instead of MVC controllers

- Status: accepted
- Date: 2026-12-18

## Context

Spec §4 lists "ASP.NET Core controllers". The HTTP surface is the public read API, the admin API, health, metrics,
static exports and the static web pages. All of it runs in one process ([ADR 0001](0001-one-process-modular-monolith.md))
on a free VM where memory and start-up time are tight. The host is split into five modules
(`src/IPAHub.Host/Modules/HostModules.cs`), and each module maps its own routes.

## Decision

Endpoints are ASP.NET Core **minimal APIs**: route groups (`MapGroup`) with `MapGet`/`MapPost`/... handlers, declared
by each module, for example `src/IPAHub.Host/Admin/AdminEndpoints.cs`. There are no `ControllerBase` classes, and the
host calls neither `AddControllers` nor `MapControllers`.

- Authorization and tags are attached per group (`RequireAuthorization`, `WithTags`), so a whole area such as
  `/api/v1/admin` cannot miss its policy on a single action. Rate limits are attached per endpoint or group
  (`RequireRateLimiting`, `src/IPAHub.Host/Api/PublicApiEndpoints.cs`).
- Handlers take their services as parameters and delegate to application services; HTTP mapping stays thin.
- OpenAPI comes from the endpoint metadata (`AddOpenApi`/`MapOpenApi` in `src/IPAHub.Host/HostSetup.cs`), served at
  `/api/openapi/v1.json`.
- The DTOs in `src/IPAHub.Contracts` are the same as they would be for controllers.

## Consequences

- Less start-up work and memory: no MVC application model, no controller discovery, no MVC filters pipeline.
- Cross-cutting behaviour uses endpoint filters, group conventions and middleware instead of MVC action filters.
  There is no automatic `[ApiController]` 400 for invalid models, so input checks belong in the handlers and
  application services.
- Moving to controllers later is mechanical, because the handlers are thin: the contract (`docs/api-contract.md`) does
  not depend on this choice.
