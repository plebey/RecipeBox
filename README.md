# RecipeBox

RecipeBox is a REST API for managing recipes and ingredients, built with ASP.NET Core and SQL Server. It serves as the backend foundation for a broader recipe and grocery-planning application.

## Features

- Recipe and ingredient management: CRUD, recipe ownership, ingredient quantities, filtering, pagination, and JSON Patch.
- User accounts with role- and policy-based authorization.
- JWT access tokens, rotating refresh tokens, and independent user sessions with logout, session listing, and revocation.
- Password changes with token invalidation via `AuthVersion` and preservation of the current session.
- Input validation, centralized exception handling, structured logging, and OpenAPI documentation.
- EF Core migrations, unit and integration tests, and Docker Compose setup.

## Tech Stack

C# / .NET 10 · ASP.NET Core Web API · EF Core · SQL Server · JWT · Serilog · OpenAPI / Scalar · xUnit / Moq · Docker Compose

## Architecture

`Controllers → Services → Repositories → EF Core → SQL Server`

Core entities: `User`, `UserSession`, `Recipe`, `Ingredient`, `RecipeIngredient`.

## Getting Started

### Docker

Create a local `.env` file from `.env.example`, configure the database password and JWT settings, then run:

```bash
docker compose up --build
```

The API is exposed at `http://localhost:8080`. Docker Compose starts the API and SQL Server; EF Core migrations are applied during application startup.

### Local development

Configure the SQL Server connection string and JWT settings through environment variables or .NET User Secrets:

```bash
dotnet restore
dotnet ef database update --project RecipeBox
dotnet run --project RecipeBox
```

API documentation is available through Scalar in the `Development` environment.

### Tests

```bash
dotnet test RecipeBox.slnx
```

Integration tests use SQLite in-memory. The SQL Server-specific refresh concurrency test requires a separate test database connection via `RECIPEBOX_TEST_SQLSERVER`.
