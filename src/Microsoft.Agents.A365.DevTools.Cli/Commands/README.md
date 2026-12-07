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

## Cross-References

- **[CLI Design](../design.md)** - Overall CLI architecture
- **[Services/](../Services/README.md)** - Business logic implementations
- **[Constants/](../Constants/README.md)** - Error codes and messages
- **[DEVELOPER.md](../../DEVELOPER.md)** - How to add new commands
