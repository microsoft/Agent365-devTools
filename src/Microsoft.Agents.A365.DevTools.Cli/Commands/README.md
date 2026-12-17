# Commands

This folder contains CLI command implementations. Each command inherits from `AsyncCommand<Settings>` (Spectre.Console) and returns an integer exit code.

> **Parent:** [CLI Design](../design.md) | **How-to:** [Adding a New Command](../../DEVELOPER.md#adding-a-new-command)

---

## Command Reference

| Command | File | Description |
|---------|------|-------------|
| **setup** | `SetupCommand.cs` | Agent blueprint creation, permissions, and messaging endpoint registration |
| **cleanup** | `CleanupCommand.cs` | Delete agent resources (blueprint, instance, Azure) |
| **publish** | `PublishCommand.cs` | Package agent manifest for upload to Microsoft 365 Admin Center |
| **query-entra** | `QueryEntraCommand.cs` | Query Entra ID scopes, consent, and inheritance for blueprints and instances |
| **develop** | `DevelopCommand.cs` | Development utilities (MCP servers in ToolingManifest.json, tokens, permissions, mock server) |
| **develop-mcp** | `DevelopMcpCommand.cs` | MCP server management in Dataverse environments, external server registration (`RegisterCommandExecutor.cs`), agent access grants (`McpServerPermissionsSubcommands.cs`), and schema evaluation |
| **logs** | `LogsCommand.cs` | Export redacted copies of CLI diagnostic logs |
| **dedup** | `DedupCommand.cs` | Set `sourceAgentId` on Agent 365 SDK agent registrations from a mapping file so connected-platform sync removes their duplicates ([details](#a365-dedup)) |

`CreateInstanceCommand.cs` remains in the source tree, but `create-instance` isn't registered as a command. The `config`, `deploy`, and `setup infrastructure` commands were removed in version 2.0.0.

---

## Subcommand Folders

| Folder | Description |
|--------|-------------|
| **[SetupSubcommands/](SetupSubcommands/README.md)** | Setup workflow components (requirements, blueprint, permissions) |
| **DevelopSubcommands/** | Development command components (tokens, permissions, mock server) |

---

## Command Pattern

All commands follow this pattern:

```csharp
public class MyCommand : AsyncCommand<MyCommand.Settings>
{
    private readonly ILogger<MyCommand> _logger;
    private readonly IConfigService _configService;

    public MyCommand(ILogger<MyCommand> logger, IConfigService configService)
    {
        _logger = logger;
        _configService = configService;
    }

    public class Settings : CommandSettings
    {
        [CommandOption("--config")]
        [Description("Path to configuration file")]
        public string? ConfigFile { get; init; }
    }

    public override async Task<int> ExecuteAsync(CommandContext context, Settings settings)
    {
        // 1. Load configuration
        var config = await _configService.LoadAsync(settings.ConfigFile);

        // 2. Execute business logic (via services)
        // ...

        // 3. Return exit code
        return 0; // Success, or ErrorCodes.* for failure
    }
}
```

**Guidelines:**
- Keep commands thin - delegate to services
- Use `ErrorCodes` constants for exit codes
- Log with structured placeholders: `_logger.LogInformation("Processing {Item}", item)`
- Dispose `IDisposable` resources (especially `HttpResponseMessage`)

---

## a365 dedup

When an agent built with the Agent 365 SDK is also hosted on an external platform (for example OCI Generative AI or Amazon Bedrock), connected-platform sync can register it a second time. `a365 dedup` lets a tenant admin link each SDK agent registration to its platform agent ID by setting the registration's `sourceAgentId`. The next connected-platform sync then removes the duplicate record and keeps the SDK agent.

```bash
# Show the plan only (dry run, the default)
a365 dedup --mapping dedup-mapping.csv --tenant-id <tenant-id>

# Back up and update the registrations
a365 dedup --mapping dedup-mapping.csv --tenant-id <tenant-id> --apply
```

| Option | Description |
|--------|-------------|
| `--mapping <file>` | Required. CSV mapping file (see below). |
| `--apply` | Update the registrations. Without it the command is a dry run: it prints the plan and changes nothing. |
| `--force` | Overwrite a `sourceAgentId` that already has a different value. Without it such rows are reported as conflicts and skipped. |
| `--tenant-id <id>` | Tenant to update. Defaults to `tenantId` in `a365.config.json` in the current directory. |

**Mapping file.** A CSV with a header row containing `sdkRegistrationId` (the SDK agent registration ID) and `sourceAgentId` (the agent's ID on its platform, exactly as the platform's sync reports it). Column names are matched ignoring case, other columns are ignored, and `;` separators (Excel in some locales) are accepted. Every row is validated first; if any row is invalid, all problems are listed and nothing is read or changed. A sample is in [docs/samples/dedup-mapping.sample.csv](../../../docs/samples/dedup-mapping.sample.csv):

```csv
sdkRegistrationId,sourceAgentId
00000000-0000-0000-0000-000000000001,ocid1.genaiagent.oc1.iad.amaaaaaaexampleagentid
00000000-0000-0000-0000-000000000002,arn:aws:bedrock:us-east-1:123456789012:agent/EXAMPLEID
```

**Plan.** Each row is read from Microsoft Graph and shown with its action: `set`, `already set` (no change), `conflict` (has a different `sourceAgentId`; use `--force`), `not an Agent 365 SDK registration` (no `agentIdentityId`), `not found`, or `lookup failed` (check your sign-in/permissions and retry). A `sourceAgentId` that doesn't look like a known platform ID format is shown as a warning but not blocked.

**Apply and backup.** With `--apply`, the command first re-reads every row it's about to change and writes `<mapping-name>.backup-<yyyyMMddHHmmss>.json` (UTC timestamp) next to the mapping file with the full current registration of each. If a registration can't be read, the reason is shown as a warning and that row isn't changed. If a registration's `sourceAgentId` changed since the plan to a value other than empty, its agent identity ID or the mapped value, the row is skipped as failed ("changed since the plan; re-run") unless `--force` is passed. If the backup can't be written, nothing is changed. It then updates each registration, reads it back to confirm the new value, and prints the result for each row. A failed row doesn't stop the others.

**Sign-in.** The command signs in to Microsoft Graph with the same client app as the other commands: the `clientAppId` of `a365.config.json` in the current directory when its tenant matches, otherwise the first-party Agent 365 CLI application (which holds `AgentRegistration.ReadWrite.All`), so it works outside a project folder with just `--tenant-id`.

**Exit code.** `0` when every row is set or already set; `1` when any row is not found, failed lookup, isn't an SDK registration, is a conflict, or failed to update, or when the mapping file is missing or invalid.

**Why only `sourceAgentId`.** A registration's `originatingStore` (its platform) can't be changed, so the backend matches the duplicate by the format of the `sourceAgentId` value instead. Use the exact ID the platform's sync uses.

**Next step.** A dry run ends with `Run again with --apply to update the registrations.` After `--apply`, the command prints any skipped rows and:

> Sync each connection in the Microsoft 365 admin center (or wait for its next scheduled sync). With duplicate cleanup turned on for your tenant, the sync removes each connected-platform duplicate and keeps the SDK agent.

---

## Cross-References

- **[CLI Design](../design.md)** - Overall CLI architecture
- **[Services/](../Services/README.md)** - Business logic implementations
- **[Constants/](../Constants/README.md)** - Error codes and messages
- **[DEVELOPER.md](../../DEVELOPER.md)** - How to add new commands
