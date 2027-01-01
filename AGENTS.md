# AGENTS.md

CS2 inventory value comparison: .NET 10 API + Nuxt 4 frontend, Postgres (Neon in prod), Redis, hosted on Render.

## Layout

- `backend/src/LootBase.Api` - minimal API, one file per area in `Endpoints/`
- `backend/src/LootBase.Application` - abstractions/DTOs (`Abstractions/`)
- `backend/src/LootBase.Domain` - entities
- `backend/src/LootBase.Infrastructure` - EF Core + migrations, Steam, pricing, Redis
- `backend/src/LootBase.PricePrediction` - ML.NET price-trend model + training CLI (referenced by the Api)
- `frontend/app` - Nuxt pages, components, `composables/useApi.ts` (`useApiFetch`)
- `.github/workflows` - scheduled price snapshot/backfill and weekly model retrain

## Build and check

There are no test projects. CI (`pr-checks.yml`) runs exactly these:

- Backend: `dotnet build LootBase.sln -c Release`
- Frontend: `cd frontend && npm ci && npx nuxt typecheck`
- Full stack locally: `cp .env.example .env && docker compose up -d --build`

## Database

- The Api migrates itself on startup.
- New migration: `dotnet ef migrations add <Name> --project backend/src/LootBase.Infrastructure --startup-project backend/src/LootBase.Api`
  - needs a Postgres-style `ConnectionStrings__LootBase` in the environment, otherwise the InMemory fallback is used and migrations fail

## Careful

- `dotnet run --project backend/src/LootBase.PricePrediction` trains and **uploads the model to the DB in `ConnectionStrings__LootBase`**. Never point it at prod without approval.
- Never print or commit secrets (`.env`, connection strings, `Steam__*` keys).
- Render deploys from `main`, so every merge to `main` is a deploy. Merge only on explicit request.

## Git workflow

- Never push or merge without the user's explicit go-ahead in that moment.
- Atomic commits; one-line Conventional Commits messages (`feat:`, `fix:`, `docs:`, `ci:` ...).
- No `Co-Authored-By` trailer, no "Generated with" footer.
- PR descriptions: short English bullet points.
- Issues and PRs end with the line `Found and written with an AI assistant`.
