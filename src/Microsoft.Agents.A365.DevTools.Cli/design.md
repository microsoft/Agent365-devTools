# Microsoft.Agents.A365.DevTools.Cli - Architecture

This document describes the architecture of the main CLI application. For development how-to guides, see [DEVELOPER.md](../DEVELOPER.md).

> **Parent:** [Repository Design](../../docs/design.md)

---

## Project Structure

```
Microsoft.Agents.A365.DevTools.Cli/
├── Program.cs                    # CLI entry point, DI registration, command registration
├── Commands/                     # Command implementations
│   ├── SetupCommand.cs           # a365 setup (requirements, blueprint, permissions, all)
│   ├── CreateInstanceCommand.cs  # Not registered; create-instance was removed in 2.0.0
│   ├── CleanupCommand.cs         # a365 cleanup (delete resources)
│   ├── QueryEntraCommand.cs      # a365 query-entra (blueprint-scopes, instance-scopes, inheritance)
│   ├── DevelopCommand.cs         # a365 develop (development utilities)
│   ├── DevelopMcpCommand.cs      # a365 develop-mcp (MCP server management)
│   ├── PublishCommand.cs         # a365 publish (manifest packaging for upload)
│   ├── LogsCommand.cs            # a365 logs (redacted log export)
│   └── SetupSubcommands/         # Setup workflow components
├── Services/                     # Business logic services
│   ├── ConfigService.cs          # Configuration management
│   ├── PlatformDetector.cs       # Automatic platform detection (used by publish)
│   ├── TeamsGraphBackendConfigurator.cs  # Messaging endpoint (Teams Graph backend config)
│   ├── GraphApiService.cs        # Graph API interactions
│   ├── AuthenticationService.cs  # MSAL.NET authentication
│   ├── AzureAuthValidator.cs     # Azure CLI auth + App Service token validation
│   ├── Helpers/                  # Service helper utilities
│   └── Requirements/             # Prerequisite validation system
│       ├── IRequirementCheck.cs  # Check interface
│       ├── RequirementCheck.cs   # Abstract base class with logging wrapper
│       ├── RequirementCheckResult.cs  # Success/Warning/Failure result
│       └── RequirementChecks/    # Concrete check implementations
├── Models/                       # Data models
│   ├── Agent365Config.cs         # Unified configuration model
│   ├── ProjectPlatform.cs        # Platform enumeration
│   └── OryxManifest.cs           # Azure Oryx manifest model
├── Constants/                    # Centralized constants
│   ├── ErrorCodes.cs             # Error code definitions
│   ├── ErrorMessages.cs          # Error message templates
│   └── AuthenticationConstants.cs # Auth-related constants
├── Exceptions/                   # Custom exception types
├── Helpers/                      # Utility helpers
└── Templates/                    # Embedded resources (manifest.json, icons)
```

---

## Folder Documentation

| Folder | Purpose | README |
|--------|---------|--------|
| **Commands/** | CLI command implementations | [README](Commands/README.md) |
| **Commands/SetupSubcommands/** | Setup workflow components | [README](Commands/SetupSubcommands/README.md) |
| **Services/** | Business logic services | [README](Services/README.md) |
| **Services/Helpers/** | Service helper utilities | [README](Services/Helpers/README.md) |
| **Models/** | Data models | [README](Models/README.md) |
| **Constants/** | Centralized constants | [README](Constants/README.md) |
| **Exceptions/** | Custom exception types | [README](Exceptions/README.md) |
| **Helpers/** | Utility helpers | [README](Helpers/README.md) |

---

## Configuration System Architecture

### Two-File Design

The CLI uses a unified configuration model with a clear separation between static (user-managed) and dynamic (CLI-managed) data.

```mermaid
flowchart LR
    subgraph User["User-Managed"]
        Static["a365.config.json<br/>Version controlled"]
    end

    subgraph CLI["CLI-Managed"]
        Dynamic["a365.generated.config.json<br/>Gitignored"]
    end

    subgraph Runtime["Runtime"]
        Config["Agent365Config<br/>Merged model"]
    end

    Static -->|Load| Config
    Dynamic -->|Merge| Config
    Config -->|Save state| Dynamic
```

| File | Content | Editing |
|------|---------|---------|
| `a365.config.json` | Tenant ID, subscription, resource names, project path, `authMode` | User edits |
| `a365.generated.config.json` | Agent blueprint ID, identity ID, consent status | CLI generates |

### Configuration File Storage and Portability

Both configuration files are stored in **two locations**:

1. **Project Directory** (optional, for local development)
2. **%LocalAppData%\Microsoft.Agents.A365.DevTools.Cli** (authoritative, for portability)

This dual-storage design enables **CLI portability** - users can run `a365` commands from any directory on their system, not just the project directory. The `deploymentProjectPath` property points to the actual project location.

**File Resolution Strategy:**
- **Load**: Current directory first, then %LocalAppData% (fallback)
- **Save**: Write to **both** locations to maintain consistency
- **Sync**: When static config is loaded from current directory, it's automatically synced to %LocalAppData%

### Agent365Config Model Design

The unified model uses C# property patterns to enforce immutability:

```csharp
public class Agent365Config
{
    // STATIC PROPERTIES (init-only) - from a365.config.json
    // Set once during configuration, never change at runtime
    public string TenantId { get; init; } = string.Empty;
    public string SubscriptionId { get; init; } = string.Empty;
    public string ResourceGroup { get; init; } = string.Empty;
    public string WebAppName { get; init; } = string.Empty;
    public string DeploymentProjectPath { get; init; } = string.Empty;
    public string? AuthMode { get; init; }   // "obo" | "s2s" | "both"; default obo when null

    // DYNAMIC PROPERTIES (get/set) - from a365.generated.config.json
    // Modified at runtime by CLI operations
    public string? AgentBlueprintId { get; set; }
    public string? AgentIdentityId { get; set; }
    public string? AgentUserId { get; set; }
    public string? AgentUserPrincipalName { get; set; }
    public bool? Consent1Granted { get; set; }
    public bool? Consent2Granted { get; set; }
    public bool? Consent3Granted { get; set; }
}
```

**Design Principles:**
- `init` properties = Immutable after construction = Static config
- `get; set` properties = Mutable = Dynamic state
- `ConfigService` handles merge (load) and split (save) logic

Blueprint setup discovers applications by the configured display name. The stored object ID disambiguates multiple matches; if only one valid application matches but its ID differs, setup warns with both IDs and continues, updating the stored identifiers. Multiple unmatched results or malformed lookup responses remain failures rather than selecting an arbitrary application.

### Environment Variable Overrides

For security and flexibility, the CLI supports environment variable overrides:

| Variable | Purpose |
|----------|---------|
| `A365_ENVIRONMENT` | Select the environment used to resolve cloud-specific settings |
| `A365_GRAPH_BASE_URL_{ENV}` | Override the configured Microsoft Graph HTTPS origin |
| `A365_AUTHORITY_HOST_{ENV}` | Override the configured OAuth authority HTTPS origin |
| `A365_MCP_APP_ID` | Override Agent 365 Tools App ID for authentication |
| `A365_MCP_APP_ID_{ENV}` | Per-environment MCP Platform App ID |
| `A365_DISCOVER_ENDPOINT_{ENV}` | Canonical per-environment Agent 365 endpoint; discover uses the configured URL, while create and delete use its validated HTTPS origin with fixed routes |
| `A365_CREATE_ENDPOINT_{ENV}` | Higher-precedence per-environment create endpoint override |
| `A365_DELETE_ENDPOINT_{ENV}` | Higher-precedence per-environment delete endpoint override |
| `POWERPLATFORM_API_URL` | Override Power Platform API URL |

**Design Decision:** Test and preproduction App IDs and URLs are supplied through environment variables. Public production resource IDs that differ by sovereign cloud, including Observability, are selected from the configured environment.

| Cloud | `environment` value | Observability resource app ID |
|-------|---------------------|-------------------------------|
| Commercial | `prod` | `9b975845-388f-4429-889e-eab1ef63949c` |
| GCC Moderate | `gcc` | `2c672ad5-b104-44ed-8069-bb68dd138546` |
| GCC High | `gcc-high` | `009c6bd0-82e4-4466-95b3-4c996521f3d7` |
| DoD | `dod` | `a9e04047-c6a7-430b-a7ae-faf8f8eed1b7` |

### Sovereign / Government Cloud Configuration

Set `environment` explicitly for every government cloud: it selects the environment-scoped overrides and Observability resource. It does **not** automatically change the Graph, authority, or Agent 365 Tools endpoints from their commercial defaults. The Graph endpoint alone cannot distinguish GCC High from DoD.

For GCC Moderate, the tested configuration uses the default Graph and authority hosts and an explicit Agent 365 Tools discovery override:

```bash
export A365_ENVIRONMENT=gcc
export A365_DISCOVER_ENDPOINT_GCC=https://gcc.agent365.svc.cloud.microsoft/agents/v2/discoverMCPServers
```

The discovery override supplies the full discovery URL and the HTTPS origin used for related Agent 365 routes. Explicit create/delete overrides take precedence and allow custom paths, but must also be HTTPS URLs without user information, query strings, or fragments. Setting only `A365_ENVIRONMENT=gcc` leaves discovery pointing at the commercial service.

For other clouds, configure `graphBaseUrl` and `authorityHost` in `a365.config.json`, or supply `A365_GRAPH_BASE_URL_{ENV}` and `A365_AUTHORITY_HOST_{ENV}`. Environment-scoped variables take precedence over config; otherwise the defaults are `https://graph.microsoft.com` and `https://login.microsoftonline.com`. Unsuffixed variables for these two settings are not read. Environment suffixes are uppercase with non-alphanumeric characters replaced by underscores, so `gcc-high` uses `GCC_HIGH`.

Graph and authority values must be HTTPS origins without paths, query strings, fragments, or user information. They control Graph request URLs, scope/resource qualification, and OAuth authority selection. The Graph token provider partitions its in-memory cache and acquisition locks by normalized authority, tenant, client, scopes, and login hint. PowerShell fallback is restricted to commercial Graph and authority endpoints.

Configurable endpoints and resource mappings are not a certification of service availability in every cloud. Live validation for this change covers GCC Moderate ordinary blueprint agents, not GCC High, DoD, or AI Teammate/Frontier.

---

## Authentication Architecture

All token acquisition goes through **MSAL.NET via `AuthenticationService`**. No az CLI subprocess is used for tokens.

### Token Acquisition Flow

```
All callers (GraphApiService, ArmApiService, TeamsGraphBackendConfigurator, ...)
        |
        v
AuthenticationService.GetAccessTokenAsync(resource, tenantId)
        |
        +-- MsalBrowserCredential.GetTokenAsync(scopes) - silent-first against the
        |       OS-protected MSAL cache (msal-token-cache: DPAPI/Keychain/owner-only file)
        |
        +-- Valid token in MSAL cache: returned silently (0 prompts)
        |
        +-- Miss / expired: interactive acquisition
                |
                +-- Windows:  WAM broker (no browser, SSO, CAP-compliant)
                +-- macOS:    System browser → device code fallback if restricted
                +-- Linux:    Device code flow
```

### Two Auth Paths

| Path | When used | Scopes | Client app |
|---|---|---|---|
| **Default (MSAL)** | ARM, Graph `.default` calls | `{resource}/.default` | PowerShell client ID |
| **Delegated scopes (MSAL)** | Graph calls needing specific permissions (e.g. `AgentInstance.ReadWrite.All`) | Explicit scope list | `clientAppId` from config |

### Login Hint Resolution

To prevent WAM from selecting a stale or wrong account, a login hint (UPN) is resolved before interactive auth:
1. `AzCliHelper.ResolveLoginHintAsync()` — reads `az account show` if az CLI is present
2. `AuthenticationService.ResolveLoginHintFromCacheAsync()` — reads the first account's UPN from the OS-protected MSAL persistent cache if az CLI is unavailable

### IAuthenticationService Interface

`IAuthenticationService` is defined in the same file as `AuthenticationService` (`AuthenticationService.cs`). This is intentional — the interface is narrow (two methods), tightly coupled to its single implementation, and co-location follows the **related-interfaces convention** in the copilot instructions. It exists solely to enable test substitution in `ArmApiService` and `GraphApiService` without triggering real MSAL/WAM prompts.

Only `GetAccessTokenAsync` and `ResolveLoginHintFromCacheAsync` are on the interface. Other methods (`GetAccessTokenWithScopesAsync`, `GetAccessTokenForMcpAsync`, `ClearCache`) stay on the concrete class and are used by commands that take `AuthenticationService` directly.

### Token Caching

- **MSAL persistent cache** (`MsalBrowserCredential`): the sole token store - survives across CLI invocations, OS-protected at rest (DPAPI on Windows, Keychain on macOS, owner-only file on Linux). `AuthenticationService` no longer writes a separate cache.
- **Process-level login hint cache** (`AzCliHelper`): caches the result of `az account show` for the process lifetime — invalidated after `az login` operations

### Platform Notes

- **Windows**: WAM handles token acquisition at the OS level — no browser popup, no Python subprocess, corporate proxy not involved
- **macOS/Linux**: Browser redirect or device code — falls back to device code automatically if browser auth is blocked by tenant policy (e.g., corp-managed macOS)

---

## Command Pattern Implementation

Commands use `System.CommandLine` with a static factory method pattern. Each command exposes a `CreateCommand(...)` method that receives its dependencies as explicit parameters and returns a `Command` object wired with a `SetHandler` lambda.

```csharp
// Factory method receives dependencies explicitly — no reflection-based DI
internal static Command CreateCommand(
    ILogger logger,
    IConfigService configService,
    GraphApiService graphApiService,
    ...)
{
    var command = new Command("setup", "...");
    var configOption = new Option<FileInfo>(["--config", "-c"], ...);
    command.AddOption(configOption);

    command.SetHandler(async (InvocationContext context) =>
    {
        var config = context.ParseResult.GetValueForOption(configOption)!;
        var ct = context.GetCancellationToken();

        // Implementation
        context.ExitCode = 0;
    });

    return command;
}
```

**Guidelines:**
- Keep command handlers thin — delegate business logic to services or orchestrators
- Dependencies are passed as constructor-style parameters to `CreateCommand`
- Exit code: 0 = success, 1 = failure (set via `context.ExitCode` or `Environment.Exit`)
- Log progress with `ILogger<T>` and structured placeholders (`{Name}` syntax)
- Dry-run guard: check `dryRun` flag before any mutating work

---

## Prerequisite Validation Pattern (IRequirementCheck)

Commands validate prerequisites through a structured check system before performing any mutating work. This produces consistent `[PASS]`/`[FAIL]`/`[WARN]` output and ensures users see actionable errors early.

### Core Types

```csharp
// Each check returns a structured result
public class RequirementCheckResult
{
    public bool Passed { get; }                      // true = pass or warning, false = failure
    public bool IsWarning { get; }                   // true = warning (non-blocking)
    public string? ErrorMessage { get; }             // What went wrong
    public string? ResolutionGuidance { get; }       // How to fix it
    public string? Details { get; }                  // Additional context (e.g., URLs)
}

// Base class handles [PASS]/[FAIL]/[WARN] output and check execution
public abstract class RequirementCheck : IRequirementCheck
{
    public abstract string Name { get; }
    public abstract string Category { get; }
    public abstract Task<RequirementCheckResult> CheckAsync(Agent365Config, ILogger, CancellationToken);
}
```

### Check Composition

Each command declares its checks via a static `GetChecks()` method, making composition explicit and testable:

```csharp
// deploy: auth first, then App Service token
public static List<IRequirementCheck> GetChecks(AzureAuthValidator auth)
    => [new AzureAuthRequirementCheck(auth), new AppServiceAuthRequirementCheck(auth)];

// setup infrastructure: base checks + config validation
internal static List<IRequirementCheck> GetChecks(AzureAuthValidator auth)
{
    var checks = SetupCommand.GetBaseChecks(auth);  // Auth + FrontierPreview + PowerShell
    checks.Add(new InfrastructureRequirementCheck());
    return checks;
}
```

### Running Checks

`RequirementsSubcommand.RunChecksOrExitAsync` is the shared runner — prints `[PASS]/[FAIL]/[WARN]` per check and calls `ExceptionHandler.ExitWithCleanup(1)` on any failure:

```csharp
await RequirementsSubcommand.RunChecksOrExitAsync(
    GetChecks(authValidator), config, logger, cancellationToken);
```

### Dry-Run Rule

Commands supporting `--dry-run` skip checks entirely — the `RunChecksOrExitAsync` call is guarded by `if (!dryRun)` so dry runs are always fast and require no Azure credentials.

### Available Checks

| Check | Category | Used By |
|-------|----------|---------|
| `AzureAuthRequirementCheck` | Azure | setup all, setup infra, deploy, cleanup azure |
| `AppServiceAuthRequirementCheck` | Azure | deploy |
| `FrontierPreviewRequirementCheck` | Tenant Enrollment | setup all, setup infra |
| `PowerShellModulesRequirementCheck` | Tools | setup all, setup infra |
| `InfrastructureRequirementCheck` | Configuration | setup infra |
| `LocationRequirementCheck` | Configuration | setup endpoint |
| `ClientAppRequirementCheck` | Configuration | setup blueprint |

---

## Multiplatform Project Detection

The `PlatformDetector` service auto-detects project type from files. Used by
`a365 publish` and friends to drive platform-specific behavior. (Azure App Service
deployment was previously handled by a now-removed `a365 deploy` command — agent
hosting is now external to the CLI; the developer ships their agent to whatever
host they choose and points `messagingEndpoint` at it.)

```csharp
public enum ProjectPlatform
{
    Unknown, DotNet, NodeJs, Python
}
```

| Platform | Detection Files |
|----------|-----------------|
| .NET | `*.csproj`, `*.fsproj`, `*.vbproj` |
| Node.js | `package.json` |
| Python | `requirements.txt`, `setup.py`, `pyproject.toml`, `*.py` |

Detection priority: .NET > Node.js > Python > Unknown

---

## Permissions Architecture

The CLI configures two independent layers of permissions for agent blueprints:

1. **Inheritable Permissions** — Blueprint-level permissions that agent instances inherit automatically. Set via the Agent Blueprint API (`/beta/applications/microsoft.graph.agentIdentityBlueprint/{id}/inheritablePermissions`). Requires Agent ID Administrator or Global Administrator role. Read back after writing to verify presence.
2. **OAuth2 Grants** — Tenant-wide delegated consent via Graph API `/oauth2PermissionGrants` with `consentType=AllPrincipals`. Requires Global Administrator only.

> **Technical limitation:** `oauth2PermissionGrant` creation via the API requires Global Administrator. GA bypasses entitlement validation and can grant any scope; non-admin users receive HTTP 403 (insufficient privileges) or HTTP 400 (entitlement not found) for all resource SPs. There is no self-service path for non-admin users.

> **Note:** `requiredResourceAccess` (portal "API permissions") is **not** configured for Agent Blueprints — it is not supported by the Agent ID API.

```mermaid
flowchart TD
    Blueprint["Agent Blueprint<br/>(Application Registration)"]
    OAuth2["OAuth2 Permission Grants<br/>(AllPrincipals — Global Admin only)"]
    Inheritable["Inheritable Permissions<br/>(Agent ID Admin or Global Admin)"]
    Instance["Agent Instance<br/>(Inherits from Blueprint)"]

    Blueprint --> OAuth2
    Blueprint --> Inheritable
    Inheritable --> Instance
```

### Role-based setup workflow

Because the two permission layers require different roles, the CLI supports a two-person handoff:

| Step | Command | Who runs it | What it does |
|------|---------|-------------|--------------|
| 1 | `a365 setup all` | Agent ID Developer | All infra + blueprint + permissions. If S2S grants or AllPrincipals consent fail, inline PowerShell instructions are printed in the setup summary. No separate admin command is required. |

**Batch flow (`BatchPermissionsOrchestrator`):**
- **Phase 1:** Token prewarm + SP resolution (blueprint + all resource SPs).
- **Phase 2a:** Inheritable permissions — set via Blueprint API, read back to verify. Agent ID Admin and GA.
- **Phase 2b:** OAuth2 grants — `AllPrincipals` via Graph API. GA only; skipped for non-admin with inline PowerShell fallback instructions printed in the setup summary.
- **Phase 3:** For GA: skipped (Phase 2b satisfies consent). For non-admin: inline PowerShell fallback instructions and a Graph Explorer query to verify inheritable permissions.

**Standalone callers:** `SetupHelpers.EnsureResourcePermissionsAsync` handles a single resource with retry logic and is used by `CopilotStudioSubcommand` and direct callers.

**Per-Resource Tracking:** `ResourceConsent` model tracks inheritance state per resource (Agent 365 Tools, Messaging Bot API, Observability API).

---

## Entry Point (Program.cs)

The entry point handles:

1. **Logging Configuration** - `Microsoft.Extensions.Logging` with clean console and file sinks (per-command log file under `%LocalAppData%`). Local file logs redact secrets and tokens completely and replace tenant IDs, UPNs, agent names, object IDs, and OS usernames with deterministic 8-hex SHA-256 pseudonyms (`tid:`, `upn:`, `agent:`, `obj:`, `user:`) for local correlation (not keyed encryption); `a365 logs export` exports only recognized command logs with session-scoped aliases for external sharing.
2. **Service Resolution** - Services are registered in a DI container (ServiceCollection/ServiceProvider) and passed to `CreateCommand` factory methods
3. **Command Registration** - `System.CommandLine` `RootCommand` with subcommands added via `AddCommand`
4. **Exception Handling** - `CommandLineBuilder` middleware + `ExceptionHandler` for user-friendly messages

```csharp
// Simplified structure
var loggerFactory = LoggerFactoryHelper.CreateCleanLoggerFactory(logLevel);
var configService = new ConfigService(loggerFactory.CreateLogger<ConfigService>());
var graphApiService = new GraphApiService(...);
// ... more services

var rootCommand = new RootCommand("a365 — Microsoft Agent 365 CLI");
rootCommand.AddCommand(SetupCommand.CreateCommand(logger, configService, ...));
rootCommand.AddCommand(PublishCommand.CreateCommand(logger, configService, ...));
// ... more commands

return await new CommandLineBuilder(rootCommand)
    .UseDefaults()
    .Build()
    .InvokeAsync(args);
```

---

## Setup Workflow Architecture

### Two Agent Flows

`a365 setup all` supports two distinct agent types, controlled by `--aiteammate` (CLI) or `aiTeammate` (config):

| Agent Type | Flag | What it creates |
|---|---|---|
| **AI Teammate agent** | `--aiteammate` | Azure infra + Agent Blueprint + batch permissions (4 resources) + messaging endpoint |
| **Custom Engine Agent / Blueprint** (default) | omit `--aiteammate` | Agent Blueprint + batch permissions (Graph + A365 Tools only) + Agent Instance (Graph API) |

Non-DW blueprint agents do not use Azure Bot Service, so there is no infrastructure step, no manifest zip, and no messaging endpoint registration. The final step is `POST /beta/agentRegistry/agentInstances` instead.

### SetupContext — Shared Step State

`SetupContext` is a bundle of mutable state and services passed to each extracted step method. It enables the non-DW orchestrator to reuse the same step implementations as the DW flow without duplicating code.

```
AllSubcommand.ExecuteAsync
  │
  ├── builds SetupContext (config, results, logger, services)
  │
  ├── DW path:
  │     ExecuteInfrastructureStepAsync(ctx)     ← DW only
  │     ExecuteBlueprintStepAsync(ctx)           ← shared
  │     ExecuteBatchPermissionsStepAsync(ctx, dwSpecs)  ← shared (4 resources)
  │     ExecuteMessagingEndpointStepAsync(ctx)   ← DW only
  │
  └── Non-DW path:
        NonDwBlueprintSetupOrchestrator.ExecuteAsync(ctx)
          ExecuteBlueprintStepAsync(ctx)         ← reuses DW step
          ExecuteBatchPermissionsStepAsync(ctx, nonDwSpecs)  ← reuses, 2 resources only
          RegisterAgentInstanceAsync(...)        ← non-DW final step
```

`SetupContext.Config` is intentionally mutable — the blueprint step reloads configuration from disk after writing `AgentBlueprintId`, and the updated instance must be visible to all subsequent steps.

### Batch Permissions — Resource Specs

The non-DW spec list is a strict subset of the DW list:

| Resource | DW | Non-DW Blueprint |
|---|---|---|
| Microsoft Graph (delegated) | ✓ | — |
| Agent 365 Tools (delegated) | ✓ | — |
| Messaging Bot API | ✓ | — |
| Power Platform API | ✓ | ✓ |

Neither list includes the Observability API: telemetry is exported with app-only tokens that the service authorizes by registration. Adding it to `customBlueprintPermissions` requests its delegated scope.

---

## Cross-References

- **[Repository Design](../../docs/design.md)** - High-level architecture overview
- **[Developer Guide](../DEVELOPER.md)** - Build, test, add commands, contribute
- **[Commands README](Commands/README.md)** - Command implementations
- **[Services README](Services/README.md)** - Business logic services
