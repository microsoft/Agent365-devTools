# SetupSubcommands

This folder contains the workflow components for the `a365 setup` command. The setup process is divided into discrete subcommands that can run independently or as part of the full workflow.

> **Parent:** [Commands](../README.md) | **CLI Design:** [design.md](../../design.md)

---

## Component Reference

| Component | File | Description |
|-----------|------|-------------|
| **AllSubcommand** | `AllSubcommand.cs` | Orchestrates the complete setup workflow (`a365 setup all`) |
| **BlueprintSubcommand** | `BlueprintSubcommand.cs` | Creates agent blueprint application registration |
| **BlueprintCreationOptions** | `BlueprintCreationOptions.cs` | Options record for blueprint creation (e.g. `DeferConsent`) |
| **PermissionsSubcommand** | `PermissionsSubcommand.cs` | Configures Graph API permissions and admin consent |
| **BatchPermissionsOrchestrator** | `BatchPermissionsOrchestrator.cs` | Three-phase batch permissions flow used by `setup all` and standalone permission commands |
| **ResourcePermissionSpec** | `ResourcePermissionSpec.cs` | Spec record describing a single resource's required permissions |
| **RequirementsSubcommand** | `RequirementsSubcommand.cs` | Validates prerequisites (Azure CLI, permissions) |
| **SetupHelpers** | `SetupHelpers.cs` | Shared helper methods; `EnsureResourcePermissionsAsync` used by standalone callers and `CopilotStudioSubcommand` |
| **SetupResults** | `SetupResults.cs` | Result models for setup operations |
| **SetupContext** | `SetupContext.cs` | Context bundle threaded through orchestrator steps; exposes `AuthMode`, `IsOboMode`, `IsS2sMode`, `IsBothMode`, `SourceAgentId`, `SourcePlatform` |
| **NonDwBlueprintSetupOrchestrator** | `NonDwBlueprintSetupOrchestrator.cs` | Blueprint-based non-DW setup flow; stamps inheritable permissions + S2S grants on the blueprint, then gates agent identity grants by `authMode` (skipping the per-identity S2S grant when the role is already inherited) |

---

## Setup Workflow

```mermaid
flowchart TD
    Start[a365 setup all] --> Requirements
    Requirements[Requirements Check] --> Blueprint
    Blueprint[Create Blueprint] --> Permissions
    Permissions[Configure Permissions] --> Endpoint
    Endpoint[Register Messaging Endpoint] --> Complete

    subgraph Individual["Individual Commands"]
        Req2[a365 setup requirements]
        BP2[a365 setup blueprint]
        Perm2[a365 setup permissions]
    end
```

### Workflow Steps

1. **Requirements** - Validate Azure CLI authentication, the client app, and required permissions
2. **Blueprint** - Create Entra ID application registration for the agent blueprint
3. **Permissions** - Configure Microsoft Graph API permissions, grant admin consent
4. **Messaging Endpoint (M365 only, opt-in)** - For M365 agents, register the blueprint's backend messaging endpoint via the Teams Graph API (routed through MCP Platform). Requires `--m365`; other hosts configure the endpoint directly in the Teams Developer Portal.

`setup all` doesn't provision Azure hosting. The `setup infrastructure` subcommand was removed in version 2.0.0, and the hidden `--skip-infrastructure` option is accepted for backward compatibility but has no effect.

---

## Usage

```bash
# Run complete setup
a365 setup all

# Run individual steps
a365 setup requirements    # Check prerequisites only
a365 setup blueprint       # Create blueprint only
a365 setup permissions     # Configure permissions only
```

### Authentication mode (`--authmode`)

The `--authmode` option controls how the agent identity service principal is granted permissions. It is available on `setup all` only.

| Value | Behaviour |
|-------|-----------|
| `obo` (default) | Principal-scoped delegated grants (`consentType: "Principal"`) on the agent identity SP — no Global Admin required |
| `s2s` | Application role assignments — when the blueprint already holds the roles and inheritable permissions are configured (`allAllowed`), the agent identity inherits them and no direct grant is made; otherwise the grant is attempted on the agent identity SP programmatically, then via `az rest`, with PowerShell instructions printed only if both fail |
| `both` | Both OBO delegated grants and S2S app role assignments |

`authMode` may also be persisted in `a365.config.json` so it takes effect on every run without the flag.

Non-DW agents stamp the same permission spec set on the blueprint (inheritable permissions with `kind=allAllowed`, plus S2S app-role grants on the blueprint SP when the caller is a Global Admin). Because inheritance covers both scopes and roles, the agent identity inherits the blueprint's grants automatically — so the per-identity S2S grant (issue #460) is skipped when the blueprint grant and inheritance both succeeded, and the delegated (OBO) path never issues a per-identity grant at all.

```bash
# Use OBO grants (default)
a365 setup all

# Use S2S app-role assignments
a365 setup all --authmode s2s

# Use both
a365 setup all --authmode both
```

### Blueprint sign-in audience (`--blueprint-audience`)

`setup all` and `setup blueprint` create the agent blueprint as multi-tenant (`AzureADMultipleOrgs`) by default. Use `--blueprint-audience AzureADMyOrg`, or set `agentBlueprintSignInAudience` in `a365.config.json`, to create a single-tenant blueprint, for example when an Entra app management policy blocks multi-tenant apps (`SignInAudienceNotAllowedAsPerAppPolicy`). The flag overrides the config value; a blank config value means unset. With `--agent-name`, a value saved in the same tenant's `a365.config.json` is reused, and an explicit flag is saved to that file (creating it if needed) by changing only that value.

The audience only applies when a blueprint is created. An existing blueprint is found by display name regardless of its audience and is reused; setup logs a warning if its audience differs from the one requested.

```bash
# Create a single-tenant blueprint
a365 setup all --blueprint-audience AzureADMyOrg
```

### Observability permissions

`setup all` does not request `Agent365.Observability.OtelWrite` for blueprint agents (in any auth mode) or AI Teammates, and `setup permissions bot` and `create-instance` do not request it for any agent. Agents export telemetry with an app-only token through the S2S endpoint, which authorizes a blueprint agent by its agent registration and an AI Teammate by its blueprint's registration, so no Observability admin consent is needed. For blueprint agents, registration is then the agent's only authorization, so a registration failure is reported as an error (exit code 1). OtelWrite was the only app role setup requested. Unless another permission adds an app role, `--authmode s2s` and `both` have nothing to assign for blueprint agents, and the setup summary reports the S2S grant as not required.

Agents whose SDK still exports through the delegated (OBO) route need `OtelWrite`, as do agents whose app-only exports return 403 `insufficient_scope`; grant it manually (see the CHANGELOG upgrade note). Re-running setup does not revoke permissions granted earlier.

To opt an agent back into delegated-route Observability, add the Observability API to `customBlueprintPermissions` or run `a365 setup permissions custom --resource-app-id <Observability app ID for your cloud> --scopes Agent365.Observability.OtelWrite` (commercial: `9b975845-388f-4429-889e-eab1ef63949c`; other clouds are listed under [Environment Variable Overrides](../../design.md#environment-variable-overrides)). Both stamp inheritable permissions. A non-admin `setup all` run includes the Observability API in the combined consent URL; `setup permissions custom` requires admin-run consent.

---

### Messaging endpoint (M365 agents)

The `--m365` flag opts into registering the messaging endpoint with Teams Graph via MCP Platform. On `setup all` it is **off by default** — without it, the messaging-endpoint step is skipped and you're pointed at the Teams Developer Portal for manual configuration. The `--endpoint-only` and `--update-endpoint` operations always use the Teams Graph path, so `--m365` is inferred there and doesn't need to be passed.

```bash
# Full setup including messaging endpoint registration
a365 setup all --m365

# Register the messaging endpoint only (existing blueprint; --m365 is inferred)
a365 setup blueprint --endpoint-only

# Update the endpoint URL (clears and re-registers)
a365 setup blueprint --update-endpoint https://your-host.example.com/api/messages
```

If the tenant's Teams Graph backend can't service the request, the CLI logs a contract-mismatch notice and points to the Teams Developer Portal for manual configuration.

When the server rejects the request with a recognized contract-mismatch signature (today: the pre-migration Azure Bot Service validator), the CLI logs at INFO:

```
Automated messaging endpoint registration is not available for this tenant yet. You'll need to configure it manually.
```

and the `a365 setup all` summary includes an "Action Required" entry with the Teams Developer Portal URL. The command does not fail — other setup steps still complete.

---

### Agents hosted on an external platform (`--source-agent-id`, `--source-platform`)

When a blueprint agent runs on an external platform that an admin may also connect through Connected Platform sync (for example Amazon Bedrock or ServiceNow), pass the agent's ID on that platform. The agent registration then carries `sourceAgentId` = that ID and `originatingStore` = the platform, so Connected Platform sync recognizes the agent and doesn't register it a second time.

```bash
a365 setup all --source-agent-id arn:aws:bedrock:us-east-1:123456789012:agent/ABCDEFGHIJ --source-platform AmazonBedrock

# Also works with --agent-registration-only
a365 setup all --agent-registration-only --source-agent-id <id> --source-platform <platform>
```

- Both options are required together; a blank value, only one of the two, or an unknown platform fails with exit code 1. They apply to blueprint agents only (not `--aiteammate`).
- `--source-platform` is case-insensitive and is normalized to the names in the table below.
- `sourceAgentId` and `sourcePlatform` can also be set in `a365.config.json`; the options override them.
- Without them, the registration is unchanged: `sourceAgentId` is the agent identity and no `originatingStore` is sent.
- If the agent is already registered and `--source-agent-id` differs from the recorded one, setup updates the existing registration's `sourceAgentId` through Microsoft Graph (no re-registration) and records it in `a365.generated.config.json`. If the update fails (including a timeout), setup warns and continues; re-run setup to retry, or use `a365 dedup`, or delete the registration (for example with `a365 cleanup`) and re-run setup. To fix many existing registrations at once, use `a365 dedup`.
- The platform (`originatingStore`) of an existing registration can't be changed, so a different `--source-platform` only produces a warning. Connected Platform sync matches a registration without a platform by its source agent ID format; a registration with a different platform won't match.
- The dry-run plan and setup summary show `Source agent ID: <id> (platform: <name>)`, `-v` logs the registration request body, and `a365.generated.config.json` records the `sourceAgentId` and `sourcePlatform` the stored registration (`agentRegistrationId`) carries.

Pass the ID **exactly** as Connected Platform sync builds it (matching ignores letter case and surrounding spaces, nothing else):

| `--source-platform` | Agent | `--source-agent-id` | Notes |
|---|---|---|---|
| `AmazonBedrock` | Bedrock agent | Agent ARN: `arn:aws:bedrock:<region>:<account-id>:agent/<agent-id>` | |
| `BedrockAgentCore` | AgentCore runtime or harness | The runtime's `agentRuntimeArn` (`arn:aws:bedrock-agentcore:<region>:<account-id>:runtime/<runtime-id>`), or the harness ARN, as AWS returns it | Harness ARN format to be confirmed |
| `GoogleVertexAI` | Vertex AI Agent Engine | The reasoning engine's resource `name` (`projects/<project>/locations/<location>/reasoningEngines/<id>`), **URL-encoded** (`/` as `%2f`) | Whether `<project>` is the project number or ID: use `name` as the API returns it |
| `GoogleGemini` | Gemini Enterprise agent | The agent's resource `name`, **URL-encoded** (`/` as `%2f`) | Resource path shape to be confirmed |
| `Salesforce` | Agentforce agent | `salesforce:agentforce::<18-char org ID>:agent/<18-char BotDefinition ID>` | To be confirmed: used only when Connected Platform sync's structured-ID setting is on; otherwise the legacy `<instance host>--salesforce--<bot ID>` |
| `ServiceNow` | AI Agent Studio agent | `servicenow:ai-agent-studio::<instance_id>:agent/<sys_id>` (32-character hex, lowercase) | Bare `sys_id` when the instance ID can't be read |
| `UiPath` | Orchestrator agent | `uipath:orchestrator::<organization>:tenant/<tenant>/folder/<folder>/release/<release>` (GUIDs, lowercase) | Bare release key when a part can't be read |
| `Databricks` | Genie space | `genie-<space-id>` | |
| `DatabricksUnityCatalog`, `DatabricksUnityCatalogAws`, `DatabricksUnityCatalogGcp` | Unity Catalog MCP service (metastore on Azure, AWS, GCP) | `databricks:unity-catalog:<cloud>:<metastore-id>:mcp-service/<service-id>`, lowercase | |
| `SnowflakeAI` | Cortex agent | `snowflake:cortex:<region-id>:<account-locator>:database/<db>/schema/<schema>/agent/<name>/created/<created-on-epoch-ms>`; `%`, `/` and `:` in the database, schema and name are percent-encoded | |
| `AnthropicClaude` | Managed agent | `anthropic:managed-agents::<organization-uuid>:workspace/<workspace-id>/agent/<agent-id>` | |
| `OpenAI` | Agents API agent | `openai:agents-api::project/<project-id>/agent/<agent-id>` | |
| `SAP` | Agent Gateway agent | `sap:agent-gateway::<global-tenant-id>:agent/<ORD ID including :vN>` | |
| `OCIGenAI` | OCI Generative AI agent | The agent's OCID (`id`) | |

---

## BatchPermissionsOrchestrator

`BatchPermissionsOrchestrator.cs` implements a three-phase batch permissions flow used by `setup all` and the standalone `setup permissions` subcommands:

- **Phase 1 — Resolve service principals** (non-admin): Pre-warms the delegated token and resolves all SP IDs once. `requiredResourceAccess` is not updated here — it is not supported for Agent Blueprints.
- **Phase 2 — Configure inherited permissions** (Agent ID Administrator or Global Administrator): Creates OAuth2 grants and sets inheritable permissions using IDs from Phase 1. A 403 response is caught silently and treated as insufficient role — one consolidated warning is emitted without additional API calls.
- **Phase 3 — Grant admin consent** (Global Administrator only, or URL for non-admins): Checks for existing consent before opening a browser. Returns a consolidated URL when the user lacks the Global Administrator role.

`CopilotStudioSubcommand` is out of scope and continues to call `EnsureResourcePermissionsAsync` directly.

## SetupHelpers

The `SetupHelpers.cs` file contains shared functionality:

- **EnsureResourcePermissionsAsync** - Configures permissions for a single resource with retry logic; used by standalone `CopilotStudioSubcommand` and direct callers
- **WaitForPermissionPropagationAsync** - Waits for Entra ID permission propagation
- **ValidateConfigurationAsync** - Validates configuration before setup operations

---

## Cross-References

- **[Commands/](../README.md)** - Parent commands folder
- **[Services/](../../Services/README.md)** - Business logic services used by setup
- **[CLI Design](../../design.md)** - Permissions architecture details
