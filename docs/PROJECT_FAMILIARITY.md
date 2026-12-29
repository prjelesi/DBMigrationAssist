# Project Familiarity Guide

**Repository:** `prjelesi/DBMigrationAssist`
**Review baseline:** `863c066`, 2026-12-29

This guide inventories the 302 Git-tracked paths at the review baseline and traces the main workflows through implementation and tests. It is not a line-by-line audit of every tracked file or a live deployment certification. Generated dependencies and build output, ignored local configuration, and private deployment records are outside the review.

## Purpose

DB Migration Assessment Toolkit is a self-hosted database estate assessment portal. It combines:

- database inventory and environment modeling;
- customer-hosted Discovery Agents;
- connected and offline database assessments;
- evidence and questionnaire collection;
- communication-map and migration portfolio data;
- AI-assisted, persisted migration reports.

The system is designed for migration assessments. It does not move source data, convert schemas, or execute migration waves.

## Runtime topology

```text
Browser -> nginx / React portal -> ASP.NET Core API -> PostgreSQL
                                                  -> Evidence filesystem
                                                  -> Microsoft Foundry / Azure OpenAI

Discovery Agent -> HMAC-signed HTTPS -> API
Discovery Agent -> Customer database

Worker -> PostgreSQL
Worker -> API service-token endpoints
```

### Services

| Service | Location | Responsibility |
|---|---|---|
| Frontend | `src/frontend/` | React 19/Vite portal, Fluent UI, React Query and Axios |
| API | `src/backend/AssessmentToolkit.Api/` | Authentication, authorization, REST APIs, EF Core, evidence, AI and report orchestration |
| Core | `src/backend/AssessmentToolkit.Core/` | Domain entities and enums |
| Data | `src/backend/AssessmentToolkit.Data/` | EF Core context and PostgreSQL migrations |
| Worker | `src/backend/AssessmentToolkit.Worker/` | Stale-agent detection, job timeouts, PostgreSQL status logging and result enrichment |
| Agent | `src/agent/AssessmentToolkit.Agent/` | Outbound polling and database assessment plugins |
| Shared | `src/shared/AssessmentToolkit.Shared/` | Agent bootstrap and PSK/HMAC types |
| Tests | `src/tests/`, `src/frontend/src/` and `tests/` | xUnit, colocated Vitest tests and PowerShell deployment/smoke checks |

## Main entry points

- API startup and dependency wiring: `src/backend/AssessmentToolkit.Api/Program.cs`
- API domain persistence: `src/backend/AssessmentToolkit.Data/AssessmentDbContext.cs`
- Frontend routing: `src/frontend/src/App.tsx`
- Frontend API client: `src/frontend/src/lib/api.ts`
- Agent polling and signed submission: `src/agent/AssessmentToolkit.Agent/JobPollerService.cs`
- Agent plugin registration: `src/agent/AssessmentToolkit.Agent/Program.cs`
- Worker hosted-services startup: `src/backend/AssessmentToolkit.Worker/Program.cs`
- Local build: `build.ps1`
- Local service topology: `docker-compose.yml`
- Azure deployment: `infra/main.bicep`
- CI: `.github/workflows/ci.yml`

## Domain model

The PostgreSQL model is organized by schema:

- `core`: customers, projects, environments, users, memberships, AI providers and system configuration
- `inventory`: database instances
- `assessment`: agents, jobs, results and uploaded-report metadata
- `questionnaire`: templates, sections, questions, responses and answers
- `graph`: communication edges and portfolios
- `reporting`: evidence bundles and generated reports
- `audit`: application audit events

EF Core applies migrations automatically during API startup. JSON findings and report/bundle snapshots use PostgreSQL `jsonb`.

The customer is the parent of a project, but project membership is the unit of portal access. Environments scope inventory and can scope memberships. Connected jobs can exist before inventory linkage; offline jobs have a database but no agent. A unique result index makes one result per job a database invariant. Questionnaire responses use separate uniqueness rules for project-wide and per-database scope. The database stores evidence metadata and hashes, not the uploaded bytes. A generated report has a separate hashed evidence snapshot so later edits to source records or instructions do not rewrite historical report inputs.

## Primary workflows

| Workflow | What to follow in the code |
|---|---|
| Sign-in and workspace | [AuthProvider](../src/frontend/src/auth/AuthProvider.tsx) loads the cookie session and obtains a CSRF token before login. [App](../src/frontend/src/App.tsx) lazy-loads the routes; System and AI Settings are administrator-only screens. [ProjectAccessService](../src/backend/AssessmentToolkit.Api/Services/ProjectAccessService.cs) evaluates project/environment membership. |
| Project lifecycle | [ProjectsController](../src/backend/AssessmentToolkit.Api/Controllers/ProjectsController.cs) grants ownership on creation. Owner/admin deletion removes dependent database records transactionally and cleans up evidence files after commit; the customer and independent audit history remain. |
| Inventory | [Inventory](../src/frontend/src/pages/Inventory.tsx) calls [DatabasesController](../src/backend/AssessmentToolkit.Api/Controllers/DatabasesController.cs). Excel import reads `.xlsx` or `.xls`, caps imports at 1,000 data rows, validates environments and duplicate names, and saves nothing if row validation fails. |
| Connected discovery | [AgentsController](../src/backend/AssessmentToolkit.Api/Controllers/AgentsController.cs) registers agents, dispatches inventory or ad hoc jobs, and can link completed ad hoc assessments to inventory. [AgentJobsController](../src/backend/AssessmentToolkit.Api/Controllers/AgentJobsController.cs) assigns the oldest pending job when polled and records a terminal result. [JobPollerService](../src/agent/AssessmentToolkit.Agent/JobPollerService.cs) prefers local credential profiles to job-supplied credentials, executes the allowed plugin, and signs its submission. |
| Offline discovery | [OfflineAssessmentScriptFactory](../src/backend/AssessmentToolkit.Api/Services/OfflineAssessmentScriptFactory.cs) generates a PowerShell collector for the selected inventory entry. The output uses envelope schema `1.0` and collector version `offline-2.0`. The API checks database ID, expected plugin and finding-object shape, hashes the uploaded bytes, and stores an agentless `Completed` result with `Unverified` confidence. This hash is not a signature. |
| Questionnaires and evidence | [QuestionnairesController](../src/backend/AssessmentToolkit.Api/Controllers/QuestionnairesController.cs) syncs versioned templates, resumes drafts by template and scope, and validates required answers or eligible attachments before submission. [EvidenceController](../src/backend/AssessmentToolkit.Api/Controllers/EvidenceController.cs) writes file content to storage, persists metadata, and parses ordinary uploads inline. Questionnaire attachments are retained for review rather than parsed automatically. [EvidenceParserService](../src/backend/AssessmentToolkit.Api/Services/EvidenceParserService.cs) handles evidence classification and Oracle AWR extraction. |
| Graph and portfolio | [CommunicationMap](../src/frontend/src/pages/CommunicationMap.tsx) edits a database-only React Flow graph. The [batch API](../src/backend/AssessmentToolkit.Api/Controllers/GraphController.cs) replaces the project's edge set: omitted persisted edges are deleted. [PortfolioController](../src/backend/AssessmentToolkit.Api/Controllers/PortfolioController.cs) stores manual database groups, not calculated waves. |
| Reporting | [AiController](../src/backend/AssessmentToolkit.Api/Controllers/AiController.cs) assembles project- or database-scoped evidence, calls the model, validates the output, and stores both report and evidence bundle. [Reports](../src/frontend/src/pages/Reports.tsx) queries reports per accessible project, renders validated content, and generates the JSON download in the browser. |

## Discovery Agent plugins

Implemented plugins:

- PostgreSQL 1.2.0
- Oracle 2.0.0
- SQL Server 1.0.0
- MySQL/MariaDB 1.1.0
- MongoDB 1.0.0
- Cassandra 1.0.0
- Sybase ASE 1.0.0

Only PostgreSQL has repository end-to-end agent coverage. Plugin implementation should not be interpreted as certification across all source engine versions or permission variants.

Plugins collect metadata and migration signals; they do not read application table rows or MongoDB document content as part of the normal assessment. The same agent executable runs as a manually registered customer agent or as a platform-managed agent. In the latter case, [LocalAgentProvisioner](../src/backend/AssessmentToolkit.Api/Services/LocalAgentProvisioner.cs) writes the bootstrap and reuses it across restarts when the shared storage is preserved. Indexed environment profiles override file entries for the same inventory ID.

## Authentication and authorization

- Portal users use application-managed email/password credentials and an HTTP-only, 8-hour sliding session cookie.
- Portal API mutations require an antiforgery token; the worker and HMAC agent routes use separate authentication paths.
- Agents authenticate under `/api/agent/*` with HMAC-SHA256 signatures, timestamps and replay-checked GUID nonces.
- Worker calls use a configured `X-Worker-Token` and a restricted service role.
- Platform roles are `Administrator`, `User` and `Service`.
- Project roles are `Viewer`, `Contributor` and `Owner`.

Questionnaire responses and evidence use their stored project/database scope, including environment-filtered lists. Graph operations and workbook imports require project-wide membership; graph batches cannot modify another project's edges or reference another project's databases. Object-level authorization is not complete in every route; selected creation and enrichment paths remain outside this hardening pass. See [Known Limitations](current/KNOWN_LIMITATIONS.md).

## AI and reporting

The API requires a successful connection test before report generation. [AiAdapterService](../src/backend/AssessmentToolkit.Api/Services/AiAdapterService.cs) loads UI-persisted or environment-backed settings. The same completion path is used for testing and generation and can retry explicit model rejections of the token parameter or temperature setting. Reporting builds evidence from:

- one completed assessment result per database/plugin, ordered by latest timestamp with result ID as the tie-breaker;
- uploaded evidence summaries;
- project/database questionnaire answers;
- communication edges;
- portfolios;
- Oracle-specific evidence where available.

Database-scoped reports keep shared and matching parsed evidence/questionnaires, touching graph edges, and portfolios that contain the selected database. The model receives a projection with bounded individual fields and finding collections, not the entire stored bundle. There is no visible aggregate input-size cap in the controller. Operator instructions are read on each generation, and their effective source, content, and hash are captured in the bundle.

For Oracle, [MigrationTargetCatalog](../src/backend/AssessmentToolkit.Api/Services/MigrationTargetCatalog.cs) requires five comparisons: PostgreSQL Flexible Server, SQL Managed Instance, SQL Server on Azure VMs, Oracle Database@Azure, and Oracle Database on Azure VMs. [GeneratedReportContract](../src/backend/AssessmentToolkit.Api/Services/GeneratedReportContract.cs) requires exactly one recommendation when those targets apply. Invalid model output returns an error before either record is saved. The state flow is `DraftReady -> InReview -> Approved -> Exported`, with a return from `InReview` to `DraftReady`. Approval requires a project owner or administrator. Deterministic/rules-only reporting and PDF or server-side publishing are not implemented.

## Deployment surfaces and supporting material

| Surface | Scope |
|---|---|
| [Compose](../docker-compose.yml) | Local PostgreSQL 16, API, nginx frontend, worker and bootstrapped local agent; `agent-dev` is optional. Named volumes preserve database data, evidence, Data Protection keys and bootstrap. |
| [Azure infrastructure](../infra/main.bicep) | Portal deployment: four Container Apps, private PostgreSQL Flexible Server 17, registry, Key Vault, managed identity and Azure Files. [ReleaseImages](../infra/deploy.ps1) updates existing apps with immutable image tags without redeploying Bicep. |
| [GitHub Pages site](../site/index.html) | Public static explanation, not a deployed portal. The [Pages workflow](../.github/workflows/pages.yml) publishes it separately and copies a shared hero image from the frontend. |
| [Database lab](../infra/database-lab/README.md) | Separate disposable Azure deployment for source-engine testing with two Linux VMs and six seeded engines. It is not the portal's PostgreSQL or the portal deployment. |
| [Banana Inc sample](../CustomerExample/README.md) | Fictional Oracle estate, import workbook, dependency and feature registers, decision framework, and optional runnable PL/SQL workload. Importing the workbook adds inventory, not application graph nodes or migration waves. |
| [Demo guide](../demo/DEMO_GUIDE.md) and [Oracle modernization spec](../.github/modernize/oracle-assessment-discovery/spec.md) | Presentation and design material. Use code and tests to distinguish shipped capabilities from proposed dependency discovery, candidate review, and wave automation. |

## Build and verification

Local build sequence:

```powershell
dotnet restore .\src\AssessmentToolkit.sln
Push-Location .\src\frontend
npm ci
Pop-Location
.\build.ps1
# Configure a local .env from .env.example before starting Compose.
docker compose build
docker compose up -d
```

The [CI workflow](../.github/workflows/ci.yml) builds and tests .NET, audits dependencies, lints/tests/builds the frontend, verifies deployment configuration, builds containers, and runs PostgreSQL agent and worker smoke tests. The [Security workflow](../.github/workflows/security.yml) adds Git-history secret scanning and CodeQL on supported public-repository runs. Application deployment is managed separately from CI.

### Checks run in the initial review

| Check | Result |
|---|---|
| `dotnet test .\src\AssessmentToolkit.sln --configuration Release --no-restore` | 84 passed. Tests cover representative controller/service paths, including questionnaire saves, agent replay protection and report validation. |
| `npm test` from the frontend | 9 passed in 2 files using the already installed Vitest 4.1.11. The tracked manifest and lockfile pin 5.0.5, so this run does not validate the pinned toolchain. |
| `.\tests\DeploymentConfiguration.Tests.ps1` | Passed. Uses mocked tooling for resource naming and validation behavior; it is not a real Azure deployment or Bicep compiler run. |

Docker PostgreSQL E2E, browser flows, other source engines, live Foundry generation, and real Azure health were not run in this pass. The [worker smoke test](../tests/WorkerPostgresSmoke.ps1) checks startup and PostgreSQL queries, not successful enrichment or subsequent poll behavior.

## Code-level follow-ups

The following follow-ups were implemented after the initial review.

| Area | Update |
|---|---|
| [Worker enrichment](../src/backend/AssessmentToolkit.Worker/ResultEnrichmentService.cs) | Uses the same `_aiEnrichment` marker as the API; malformed model responses are not stored as successful enrichments. |
| [Evidence upload](../src/backend/AssessmentToolkit.Api/Controllers/EvidenceController.cs) | Enforces a 50 MiB file limit with a 51 MiB multipart allowance in the API and [nginx](../src/frontend/nginx.conf). |
| [Latest assessment selection](../src/backend/AssessmentToolkit.Api/Services/AssessmentResultSelection.cs) | Breaks timestamp ties by result ID, including for unlinked results. The tie regression can run against a disposable PostgreSQL database by setting `ASSESSMENT_TEST_POSTGRES` to its connection string. |
| [System status](../src/backend/AssessmentToolkit.Api/Controllers/SystemController.cs) | Reports worker liveness from its PostgreSQL heartbeat: `Healthy`, `Offline` when stale, or `Unknown` if missing or unreadable. |

Follow-up validation passed with 89 .NET tests, 9 tests on pinned Vitest 5.0.5, frontend lint and build, and a Worker build. A disposable PostgreSQL instance verified the report tie-break and that subsequent worker polls skip results with a persisted enrichment marker. An authenticated nginx/API smoke check accepted 50 MiB and rejected 50 MiB plus one byte with HTTP 413. Before heartbeat monitoring was added, the same smoke check confirmed the API reported worker liveness as `Unknown`.

## Release handoff: 2026-12-29

- Azure dev runs `git-aaedda0` ([PR #52](https://github.com/prjelesi/DBMigrationAssist/pull/52)) for the API, worker, and web portal. The unchanged discovery agent remains on `git-85c22b0`.
- Verified the new revisions were ready, the API's PostgreSQL health check returned HTTP 200, the worker wrote a heartbeat, and the portal served the new build and reached the protected API route. The signed-in Worker card was not checked directly. On resumption, confirm it shows `Healthy` and verify `Offline` and recovery in a disposable or staging environment without stopping the live worker.
- The first-wave release gate is still open: verify connected Oracle with a least-privilege account, connected PostgreSQL through report generation, and both offline collection, upload, and report flows. Confirm offline reports are scoped to the intended database and marked `Unverified`.

## Known implementation cautions

- Microsoft Entra federation is not implemented; authentication is application-managed.
- Agent PSKs for manually registered agents are encrypted at rest and survive API restarts when Data Protection keys are persistent.
- Offline reports are structurally validated but marked `Unverified`.
- Communication discovery and migration-wave automation are not implemented.
- PDF and server-side report publishing are not implemented.
- Local and Azure data stores are independent.
- Local agent database credentials are plaintext and require host secret handling.
- Dashboard estate-wide counts may reflect the first accessible project.
- No complete backup/restore, disaster recovery or load/security testing baseline is documented.

## Existing documentation

- `docs/current/SYSTEM_OVERVIEW.md`: implemented workflows and routes
- `docs/current/ARCHITECTURE_AND_SECURITY.md`: trust boundaries and persistence
- `docs/current/API_REFERENCE.md`: endpoint groups and access behavior
- `docs/current/OPERATIONS_AND_DEPLOYMENT.md`: setup and deployment
- `docs/current/KNOWN_LIMITATIONS.md`: authoritative current limitations
- `README.md`: operator-facing quick start and full feature documentation
