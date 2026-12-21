# AGENTS.md

## Project Overview

Mehrak Bot is a Discord bot for HoYoverse games (Genshin Impact, Honkai: Star Rail, Zenless Zone Zero, Honkai Impact 3rd): slash commands for game data lookup, card image generation, code redemption, and daily check-in. A companion admin dashboard (ASP.NET Web API + Vue.js) lets non-technical contributors manage content.

## Build & Run

All `dotnet` commands run from `MehrakBot/`, **not** the repo root:

```
cd MehrakBot
dotnet build
dotnet test
dotnet format .          # analyzers + style
dotnet tool restore
```

Run a single test project or filter:

```
dotnet test Services/Application/Mehrak.Application.Tests/Mehrak.Application.Tests.csproj
dotnet test --filter "FullyQualifiedName~GenshinCharacter"
```

## Prerequisites

- **.NET 11 SDK** (see `MehrakBot/global.json`)
- **Aspire CLI** — install globally: `dotnet tool install -g aspire`
- **Docker** — tests use Testcontainers (PostgreSQL, Redis, LocalStack); they will fail without a running Docker daemon
- **Git LFS + submodules** — assets live in `MehrakBot/Assets/` as a submodule with LFS files:
  ```
  git submodule update --init --recursive
  git lfs pull
  ```
- **Local configuration** — create `.env.local` from `.env.template` for Compose, place the ImageSharp license at `MehrakBot/sixlabors.lic`, and ensure the ignored `seaweed-s3/s3.json` exists before running Aspire.
- **mTLS certificates** — issue the ML-DSA-87 workload certificates separately from the deployment checkout. Keep the encrypted CA private key offline. Aspire, Compose, and opt-in tests default to `MehrakBot/certificates/mtls/`. Install only development bundles in a local checkout; provision production bundles separately on the deploy host. See [docs/mtls.md](docs/mtls.md) for password and worktree setup.
- **Local dev with Aspire** — run on Linux (WSL 2 on a Windows host) with OpenSSL 3.5+ and Docker accessible to the Linux Aspire process. From the repo root, launch all services and infrastructure:
  ```
  aspire run
  ```
- **Production Compose** — set `POSTGRES_DB` in `.env.local` before running from the repo root:
  ```
  docker compose --env-file .env.local up -d
  ```
- Each service needs a manually created `appsettings.Development.json` copied from its `appsettings.json` (Application, Bot, Dashboard)

## Solution Layout

The `.slnx` is at `MehrakBot/MehrakBot.slnx`. Repo root only holds Docker/CI/docs.

```
MehrakBot/
  Mehrak.AppHost/          — Aspire orchestrator (top-level, not under Services/)
  Common/
    Mehrak.Domain          — models, DTOs, protobuf, CommandName constants
    Mehrak.GameApi         — HoYoLAB API wrapper
    Mehrak.Infrastructure  — EF Core DbContexts, Redis, S3, ClickHouse
  Services/
    Application/           — gRPC server (core logic, card rendering)
    ImageProcessor/        — gRPC server (ONNX ML + OpenCvSharp image processing)
    MigrationService/      — hosted EF Core migration runner
    Mehrak.ServiceDefaults — shared OpenTelemetry / Serilog / resilience config
    Bot/                   — Discord entry point (NetCord), auto-discovers modules
    Bot.Generators/        — Roslyn source generator (targets netstandard2.0)
    Dashboard/             — ASP.NET Web API admin backend
  # Test projects cover Domain, GameApi, Infrastructure, Application, Bot,
  # Dashboard, and ImageProcessor.
```

## Request Flow

```
Discord User -> Bot Module -> CommandExecutorService -> gRPC (mTLS) -> GrpcApplicationService
  -> CommandDispatcher (bounded channel, concurrency-limited) -> keyed IApplicationService
  -> optional ICardService -> attachment storage -> CommandResult -> Bot -> Discord
```

## Architecture Gotchas

**Multi-process system.** Bot, Dashboard, and Application are gRPC **clients**; Application and ImageProcessor are gRPC **servers** (Application = core logic/cards, ImageProcessor = ML image processing via ONNX+OpenCV). MigrationService runs EF Core migrations. Run the AppHost to start everything; for end-to-end testing all client+server services must be up. Service-to-service gRPC uses mutual TLS 1.3 over HTTP/2 with ML-DSA-87 workload certificates signed by one dedicated private CA. Each service loads its own leaf and key at startup (private key, ML-DSA-87, non-CA basic constraints, the clientAuth/serverAuth EKUs that service requires, and a chain to that CA are validated before listeners bind). Include all mesh issuing intermediates alongside the single trusted root in `ca.pem` so both clients and servers can rebuild peer chains on resumed TLS sessions. Intermediates in a workload PKCS#12 help present its own chain but are not used for peer validation. Servers require explicit clientAuth, a chain to that root, and exactly one URI SAN on their caller allowlist: Bot or Dashboard for Application, and Application or Dashboard for ImageProcessor. Clients require explicit serverAuth, a chain to that root, and native hostname verification. The issuer must bind each workload to its own URI SAN. Application and ImageProcessor bind one mTLS HTTP/2 port (12000/13000) plus a loopback-only plaintext HTTP/1.1 health port (12001/13001); there is no plaintext gRPC or UDS path. `builder.WebHost.UseMutualTlsServer(...)` disables Kestrel's `PreferHostingUrls` and `MutualTlsIdentity.ConfigureServer` clears Kestrel's configuration endpoint loader, so `Kestrel:Endpoints`, `ASPNETCORE_URLS`, `HTTP_PORTS`, and `ASPNETCORE_PREFERHOSTINGURLS` cannot add or displace listeners. Dashboard's public HTTPS ingress/auth, Discord, HoYoLAB, OTLP, and SeaweedFS paths are outside this mesh. See [mTLS](docs/mtls.md).

**Command dispatch is keyed DI.** Every command needs:

1. A key in `Common/Mehrak.Domain/Shared/Common/CommandName.cs`
2. A `[SlashCommand]`/`[SubSlashCommand]` method in a Bot module
3. An `IApplicationService` implementation in Application
4. A `services.AddKeyedTransient<IApplicationService, T>(key)` registration in the game's `*ApplicationServiceExtensions.cs`
5. If card command: register `ICardService<TData>` (singleton) and optionally `RegisterAsyncInitializableFor`
6. Keep command descriptions and help examples in the Bot module's attributes; `Mehrak.Bot.Generators` builds the help registry consumed by `HelpCommandModule`.

**Card rendering.** Card renderers derive from `CardServiceBase<TData>` and implement `LoadStaticResourcesAsync` / `RenderCardAsync`; the base owns the request lifecycle, creates the request-local background, encodes JPEG, logs, times, and disposes request-scoped assets added to `DisposableBag`. Long-lived resources (preloaded images, `StaticBackground`) are owned by the singleton service, not request bags; dispose them from the service when it implements `IDisposable`. Application services build deterministic SHA256 cache filenames via `GetCardFileName(...)` with a renderer fingerprint/version; bump the version when rendered output changes and check `AttachmentExistsAsync` before regenerating. Draw the shared attribution with `AttributionRenderer.DrawAttribution` instead of duplicating the text.

**Seven EF DbContexts** in `Mehrak.Infrastructure`: `CharacterDbContext`, `RelicDbContext`, `UserDbContext`, `CodeRedeemDbContext`, `DashboardAuthDbContext`, `DocumentationDbContext`, `ReleaseNoteDbContext`. Restore the pinned `dotnet-ef` tool with `dotnet tool restore`. Use `--context <Name>` when authoring migrations. Do not hand-edit generated migration files; `MigrationService` applies all seven at AppHost startup.

**Source generator** (`Mehrak.Bot.Generators`) targets `netstandard2.0` — only APIs available to `netstandard2.0` can be used in the generator itself.

## Code Style

From `.editorconfig` — these differ from C# defaults:

- Private instance fields: `m_PascalCase` (e.g., `m_ImageRepository`)
- Private static fields: `_camelCase`
- Private constants and static readonly: `PascalCase`
- File encoding: `utf-8-bom`, line endings: `crlf`
- Prefer `var` when type is apparent

## Technology Stack

- **.NET 11 / C# 15** with Runtime Async enabled in `MehrakBot/Directory.Build.targets`. Pass `-p:UseRuntimeAsync=false` to compare without it. The `netstandard2.0` source generator is excluded.
- **Discord:** NetCord 1.0.0-beta.30
- **gRPC:** Grpc.AspNetCore 2.85.0 / Google.Protobuf 3.36.2
- **Images:** SixLabors.ImageSharp 4 + OpenCvSharp4 4.13.0 (ImageProcessor also uses Microsoft.ML.OnnxRuntime)
- **DB:** PostgreSQL via EF Core + Npgsql; **Cache:** StackExchange.Redis; **Object storage:** AWSSDK.S3 (SeaweedFS in dev); **Analytics:** ClickHouse

## Testing

- **NUnit 5.x** + **Moq**; await `Assert.ThrowsAsync`, `Assert.CatchAsync`, and `Assert.DoesNotThrowAsync`
- Infrastructure tests spin up real PostgreSQL/Redis via Testcontainers
- Application tests use Testcontainers.LocalStack for S3 and compare card images via perceptual hashing
- Test fixtures go in `TestData/` directories; helpers in `TestUtils/`
- All production projects have `InternalsVisibleTo` for their test projects
- When adding or removing a normal golden-image test case in a `*CardServiceTests` fixture, review the benchmark corpus and update `CardFixtureBenchmarkTests.ExpectedCaseCount` in `Services/Application/Mehrak.Application.Tests/Benchmarks/CardFixtureBenchmarkTests.cs`; from `MehrakBot/`, run the discovery suite with `dotnet test Services/Application/Mehrak.Application.Tests/Mehrak.Application.Tests.csproj --filter "FullyQualifiedName~CardFixtureBenchmarkRunnerTests"` as well as the affected card fixtures. Cases marked `[Explicit]` are excluded from this corpus.

## End-to-End Testing

When provided by the harness, **browser-mcp** can exercise the separately hosted Vue.js frontend at `http://localhost:5173/`. Verify the connected browser and OAuth2 role before testing; do not assume a logged-in superadmin session. Vue frontend source is not included in this repository.

The frontend talks to Dashboard REST endpoints for a **subset** of bot functionality: card generation and content/profile administration. Dashboard does not expose equivalent notes, daily check-in, or code redemption execution routes; its codes endpoints administer the code list, not redemption. Use Discord for bot-only flows and inspect the Dashboard controllers before choosing a browser test.

**Known limitation:** not all game content is fully implemented yet — some card details may not be generatable. If a card fails to render, check whether the character/content exists in the current data set before treating it as a bug.

**Card generation requires the ltoken passphrase.** The HoYoLAB ltoken is encrypted at rest. When a test flow triggers card generation, you will be prompted for a passphrase to decrypt it. **Prompt the user to type the passphrase and wait for their confirmation before continuing** — do not attempt to guess, skip, or hardcode it.

## CI & Deploy

- **CI** (`validation.yml`): runs on `ubuntu-26.04` with the SDK selected by `MehrakBot/global.json`. Runs `dotnet restore` → `dotnet build --configuration Release` → `dotnet test`, plus a strict mTLS fixture job using the runner's OpenSSL.
- **Release image builds** (`build.yml`): triggered by `v*` tags; builds and pushes Application, Bot, Dashboard, ImageProcessor, and MigrationService images to GHCR
- **GitHub releases** (`release.yml`): triggered by `v*` tags; archives `MehrakBot/Assets` and creates the release
- ImageProcessor's Dockerfile uses a custom build image with OpenCV/OpenCvSharp preinstalled (`ghcr.io/gameryuan/mehrakbot/mehrak-app-base`). Application uses the stock .NET SDK image.

## Docs

Detailed guides in `docs/`: [architecture](docs/architecture.md), [lifecycle contracts and state-machine inventory](docs/state-machines.md), `commands.md`, `application-service.md`, `card-service.md`, `about-imagesharp.md`.

## Git Commits

Use git conventional commits when writing commit messages. Keep them short and concise
