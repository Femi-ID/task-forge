# TaskForge API

A Notion-like project management backend built with ASP.NET Core 10 and SQL Server. Workspaces contain projects, projects contain tasks, tasks have comments, labels, and file attachments. Members collaborate with role-based permissions, invite links, and an activity feed.

Built as a portfolio project to demonstrate mid-senior-level backend engineering practices: layered architecture, interface-driven DI, EF Core Expression-based projections, idempotent background jobs, S3-compatible object storage, and a comprehensive test suite.

---

## Table of contents

- [TaskForge API](#taskforge-api)
  - [Table of contents](#table-of-contents)
  - [Features](#features)
  - [Tech stack](#tech-stack)
  - [Architecture overview](#architecture-overview)
  - [Entity relationship diagram](#entity-relationship-diagram)
  - [Prerequisites](#prerequisites)
  - [Local setup](#local-setup)
  - [Configuration](#configuration)
  - [Running the app](#running-the-app)
    - [Services (Docker Compose)](#services-docker-compose)
    - [API](#api)
    - [Hangfire worker](#hangfire-worker)
  - [API overview](#api-overview)
  - [User flows](#user-flows)
  - [Testing](#testing)
  - [Project structure](#project-structure)
  - [Deployment](#deployment)
  - [License](#license)

---

## Features

**Identity & auth**
- JWT access tokens (HS512, 15-minute lifetime by default, configurable) + rotating refresh tokens stored as SHA-256 hashes
- ASP.NET Identity under the hood with password complexity rules, account lockout, unique-email enforcement

**Workspaces**
- Multi-tenant workspace model; each workspace has one owner and many members with `Admin` / `Member` roles
- Unique workspace name per owner (enforced by DB index + app-level pre-check + race-safe exception catch)
- Owner can transfer ownership; admins can delete workspaces only after archiving all live projects
- Workspace logo upload (PNG/JPEG/WebP, 2 MB max)

**Workspace members & invites**
- Admin-direct member adds, role updates, and removals
- 24-hour expiring invite links with hashed tokens; invited users can accept by link or via in-app "My Invites"
- Last-admin protection (can't remove the only admin; owner can't be demoted)

**Projects**
- Admin-only create / update / delete (soft-delete via `Archived` status)
- Member-only read, paginated with filter + sort
- Unique name per workspace

**Tasks**
- Admin-only create / full update / delete; **assignee or admin** can update status (the one place a non-admin writes)
- Title, description, priority (Low/Medium/High/Urgent), status (Todo/InProgress/Review/Done), due date, optional assignee
- Default sort: priority DESC, due date ASC — most urgent and soonest-due first
- `Guid.Empty = unassign` sentinel on update

**Labels**
- Workspace-scoped, admin-only CRUD, unique name per workspace
- Many-to-many attach/detach to tasks (any workspace member can attach)

**Comments**
- Threaded one level deep (reply to a reply → 400); soft-delete at the top level only when a comment has replies, hard-delete otherwise
- Author-only edit; author-or-admin delete
- Deleted top-level comments show as `[deleted]` so the thread shape survives

**Attachments**
- Polymorphic upload target: `Project`, `Task`, or `Comment` (one parent per attachment, DB `CHECK` constraint enforces it)
- S3-compatible storage (SeaweedFS for dev, R2 / S3 for prod) via `IFileStorage` abstraction
- Content-type allow-list (images, PDFs, Office docs, plain text), 10 MB size cap per file
- Download via server-signed URL redirect — your API never serves the bytes
- Uploader-or-admin delete

**Activity log**
- Per-workspace feed of structural events: task created / updated / status-changed / deleted, label attached / detached, attachment uploaded / deleted
- Denormalized (snapshot of actor name + pre-rendered description at write time) so log entries survive renames and deletions
- Co-commits with the business change in a single `SaveChangesAsync` — atomic

**Background jobs**
- Hangfire with SQL Server storage, in-process worker
- Hourly orphan blob sweep (reconciles S3 contents against DB-tracked keys, deletes orphans older than 1 hour)
- Dashboard at `/hangfire` (admin-gated)

---

## Tech stack

| Layer | Technology |
|---|---|
| Runtime | .NET 10, ASP.NET Core |
| ORM | Entity Framework Core 10, SQL Server provider |
| Identity | ASP.NET Identity + custom JWT |
| Object storage | SeaweedFS (dev) / S3-compatible (prod); AWSSDK.S3 client |
| Background jobs | Hangfire + `Hangfire.SqlServer` |
| API docs | Scalar (OpenAPI 3.1) |
| Testing | xUnit, Moq, FluentAssertions, EF SQLite in-memory (unit tier), `WebApplicationFactory<Program>` + local SQL Express (integration tier), `coverlet.collector` for Cobertura coverage |
| Local orchestration | Docker Compose |

---

## Architecture overview

Layered, interface-driven:

```
Controllers  →  Services  →  EF Core / IFileStorage / IActivityLogService
     ↑              ↑
  ApiControllerBase (CurrentUserId, HandleResult)
  Result<T> envelope (Succeeded, ErrorType, Data)
```

**Design patterns in use:**

- **`Result<T>`** returned from every service method. Controllers unwrap with `HandleResult`, which maps `ErrorType` → HTTP status (`NotFound` → 404, `Forbidden` → 403, `Conflict` → 409, `Validation` → 400).
- **Expression-based mappers** (`public static readonly Expression<Func<Entity, Dto>> ToDto = ...`) that EF translates into SQL `SELECT` clauses, never materializing full entities. Plain-method mappers reserved for `ToModelFromCreateDto` (entity-construction, no navigation reads).
- **Interface-driven dependencies** (`IWorkspaceAuthorization`, `IFileStorage`, `IActivityLogService`) so services are unit-testable without infrastructure.
- **Idempotent background jobs** keyed by identity (storage key, etc.) so retries and double-fires are safe.

---

## Entity relationship diagram

```mermaid
erDiagram
    AppUser ||--o{ WorkspaceMember : joins
    AppUser ||--o{ Workspace : owns
    AppUser ||--o{ TaskItem : "assigned to"
    AppUser ||--o{ Comment : authors
    AppUser ||--o{ Attachment : uploads
    AppUser ||--o{ WorkspaceInvite : "invited by"

    Workspace ||--o{ WorkspaceMember : has
    Workspace ||--o{ Project : contains
    Workspace ||--o{ Label : contains
    Workspace ||--o{ WorkspaceInvite : has
    Workspace ||--o{ ActivityLog : emits
    Workspace ||--o{ Attachment : scopes

    Project ||--o{ TaskItem : contains
    Project }o--o{ Attachment : "has (optional)"

    TaskItem ||--o{ Comment : has
    TaskItem ||--o{ TaskLabel : tagged
    TaskItem }o--o{ Attachment : "has (optional)"

    Label ||--o{ TaskLabel : applied
    Comment ||--o{ Comment : "replies to (1 level)"
    Comment }o--o{ Attachment : "has (optional)"
```

Key design choices:
- `Attachment` has three nullable parent FKs (`ProjectId`, `TaskItemId`, `CommentId`) with a DB `CHECK` constraint enforcing exactly one is set.
- `Workspace → Attachment` cascades on delete; the three parent FKs use `NoAction` to avoid SQL Server's "multiple cascade paths" error (1785).
- `Comment.ParentCommentId` self-reference uses `Restrict` (SQL Server forbids cascading cycles).
- `ActivityLog` has no FKs to the entities it describes — it's denormalized by design so it survives deletions.

---

## Prerequisites

- .NET 10 SDK
- Docker & Docker Compose (for SQL Server + SeaweedFS locally)
- (optional) `dotnet-ef` global tool: `dotnet tool install --global dotnet-ef`

---

## Local setup

```bash
# 1. Clone
git clone <repo-url>
cd TaskForge

# 2. Start SQL Server + SeaweedFS
docker compose up -d

# 3. Create the S3 bucket (first time only)
docker exec -it taskforge-s3 sh -c "echo 's3.bucket.create -name taskforge-attachments' | weed shell"

# 4. Apply EF migrations to the database
cd api
dotnet ef database update

# 5. Run the API
dotnet watch run
```

The API will be available at `http://localhost:5266`. The Scalar API explorer is at `http://localhost:5266/scalar/v1`. The Hangfire dashboard is at `http://localhost:5266/hangfire` (requires an authenticated admin user).

---

## Configuration

`appsettings.json` / `appsettings.Development.json`:

| Key | Purpose |
|---|---|
| `ConnectionStrings:DefaultConnection` | SQL Server connection string |
| `JWT:SigningKey` | 64+ char key for HS512 signing (generate random, never commit a real one) |
| `JWT:Issuer`, `JWT:Audience` | Standard JWT claims — set to your API's canonical URL |
| `JWT:AccessTokenMinutes` | Access token lifetime; default 15, dev-friendly override e.g. 1440 |
| `Storage:Endpoint` | S3 API URL (`http://localhost:8333` for local SeaweedFS) |
| `Storage:AccessKey`, `Storage:SecretKey` | S3 credentials |
| `Storage:BucketName` | Bucket name (`taskforge-attachments`) |
| `Storage:Region` | Any value for SeaweedFS; real region for AWS S3 |

Local dev values are fine to commit; production values must come from a secrets manager (Azure Key Vault, AWS Secrets Manager, etc.) — never from committed files.

---

## Running the app

### Services (Docker Compose)

- **SeaweedFS** (S3-compatible storage) on `localhost:8333`
- **SQL Server** on `localhost:1433` (if added — currently assumes SQL Server Express on host)

### API

```bash
cd api && dotnet run
```

### Hangfire worker

Runs in-process with the API — no separate command.

---

## API overview

All endpoints are prefixed `/api/v1`. All require `Authorization: Bearer <token>` except `/auth/register`, `/auth/login`, `/auth/refresh`.

| Group | Endpoints |
|---|---|
| **Auth** | `POST /auth/register`, `POST /auth/login`, `POST /auth/refresh`, `POST /auth/logout` |
| **Workspaces** | `GET/POST/PATCH/DELETE /workspaces`, `POST /workspaces/{id}/transfer-ownership`, `GET/PUT/DELETE /workspaces/{id}/logo` |
| **Members** | `GET/POST/PUT/DELETE /workspaces/{id}/members` |
| **Invites** | `POST/GET/DELETE /workspaces/{id}/invites`, `GET /invites`, `POST /invites/token/accept`, `POST /invites/{id}/accept` |
| **Projects** | `GET/POST/PATCH/DELETE /workspaces/{wid}/projects/{id}` |
| **Tasks** | `GET/POST/PATCH/DELETE /workspaces/{wid}/projects/{pid}/tasks/{id}`, `PATCH /...tasks/{id}/status` |
| **Comments** | `GET/POST/PATCH/DELETE /workspaces/{wid}/projects/{pid}/tasks/{tid}/comments/{id}` |
| **Labels** | `GET/POST/PATCH/DELETE /workspaces/{id}/labels/{lid}`, `POST/DELETE /...tasks/{tid}/labels/{lid}` |
| **Attachments** | `POST /...{parent}/attachments`, `GET /...{parent}/attachments`, `GET /workspaces/{id}/attachments/{aid}/download`, `DELETE /workspaces/{id}/attachments/{aid}` |
| **Activity** | `GET /workspaces/{id}/activity` |

Full schemas: open `/scalar/v1` in a browser.

---

## User flows

**Onboarding**
1. Register → receive access token + refresh token
2. Create first workspace → you become its owner and sole admin
3. Create a project inside the workspace
4. Invite teammates via email (24h expiring link) or direct add

**Daily work**
1. Open workspace → see projects + labels + member count
2. Open a project → see paginated task list sorted by priority & due date
3. Assigned users move tasks through `Todo → InProgress → Review → Done`
4. Comment threads on tasks with optional file attachments
5. Admin reviews the activity feed to see team progress

**Admin actions**
- Manage members (add, promote, remove — can't remove last admin or owner)
- Transfer ownership before leaving
- Archive projects (soft delete) before deleting the workspace

---

## Testing

```bash
# From api/ — full suite (both tiers).
dotnet test TaskForge.slnx

# With Cobertura code coverage.
dotnet test TaskForge.slnx --collect:"XPlat Code Coverage" --results-directory ../api.Tests/TestResults
```

The test project ([api.Tests/](../api.Tests/)) is split into two tiers, 19 files total:

- **`Services/`** — service-layer unit tests. Each service runs against a real `AppDbContext` backed by **SQLite in-memory** (connection held open for the test's lifetime so setup inserts are visible), with every other dependency (`IWorkspaceAuthorization`, `IFileStorage`, `IActivityLogService`, `ITokenService`) mocked via Moq. Covers cross-workspace boundaries, named edge cases, and each service's failure branches. Fast; no external dependencies.
- **`Integration/`** — full HTTP pipeline via `WebApplicationFactory<Program>`. Boots the whole ASP.NET Core host against a throwaway `TaskForgeTest_<guid>` database on local SQL Express (created on run, dropped on teardown). `IFileStorage` is swapped for an in-memory `FakeFileStorage`; Hangfire is left running against the same test DB (its `HangFire.*` schema doesn't clash with EF tables). Requires SQL Server at `localhost\SQLEXPRESS` with integrated auth — no Docker needed.

### Current status

- **121 tests** total — 120 passing, 1 skipped (one SQLite-specific unique-index race assertion, pinned until `DbUpdateExceptionExtensions.IsUniqueConstraintViolation()` also recognises `SqliteException`).
- **88.5% line coverage** on the `api` project — exceeds the 70% target. Every service above 70% line coverage; `TokenService`, `TaskLabelService`, `LabelController`, `TaskLabelController`, `MyInvitesController` at 100%.
- Each controller's happy path is exercised end-to-end. Cross-workspace authorization boundaries get both a service-tier test and an HTTP-tier `CrossWorkspaceAuthTests` counterpart.
- Two production bugs the suite surfaced were fixed inline — a copy-paste error in `LabelService.UpdateLabelAsync`'s Forbidden message, and an existence-oracle in `AttachmentService.DeleteAsync` where non-members could distinguish real from bogus attachment IDs by response code.

See [api.Tests/README.md](../api.Tests/README.md) for the file-by-file breakdown, coverage table, and the list of bugs the suite surfaced (two fixed, eight flagged for a follow-up pass).

---

## Project structure

```
TaskForge/
├── api/
│   ├── Controllers/        (thin — all logic in services)
│   ├── Services/           (business logic, Result<T> returns)
│   ├── Interfaces/         (every service dependency)
│   ├── Mappers/            (Expression<Func<>> + plain static methods)
│   ├── Models/             (EF entities)
│   ├── Dtos/               (request & response shapes; feature-folder layout)
│   ├── Helpers/            (ApiControllerBase, pagination, query objects)
│   ├── Data/AppDbContext.cs
│   ├── Jobs/               (Hangfire background jobs)
│   ├── Migrations/
│   └── Program.cs
├── api.Tests/
│   ├── Services/
│   ├── Integration/
│   └── Helpers/
├── seaweedfs-config/s3.json
├── docker-compose.yml
└── README.md
```

---

## Deployment

Target platform options being evaluated: Railway, Render, Azure App Service.

Build container: `Dockerfile` in `/api` — multi-stage, runs on `mcr.microsoft.com/dotnet/aspnet:10.0` with health check on `/health`.

Production checklist:
- [ ] Rotate all secrets out of committed `appsettings.json`
- [ ] Set `ASPNETCORE_ENVIRONMENT=Production`
- [ ] Point `Storage:Endpoint` at Cloudflare R2 or AWS S3
- [ ] Lock the Hangfire dashboard filter to a dedicated `SystemAdmin` claim
- [ ] Enable HTTPS redirect + HSTS
- [ ] Add Serilog + Seq/Application Insights for app-level observability

Deployment guide: coming in a follow-up PR.

---

## License

MIT.