# Documentation for Agent 365 CLI commands

Reference documentation about using commands is published at [Agent 365 CLI reference](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/).

There is reference documentation for each command.

| Command | Description |
| --- | --- |
| [cleanup](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/cleanup) | Clean up ALL resources (blueprint, instance, Azure). Use subcommands for granular cleanup. |
| [cleanup blueprint](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/cleanup#cleanup-blueprint) | Remove the Entra ID blueprint application and service principal. |
| [cleanup azure](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/cleanup#cleanup-azure) | Remove Azure resources (App Service, App Service Plan). |
| [cleanup instance](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/cleanup#cleanup-instance) | Remove the agent instance identity and user from Entra ID. |
| [develop](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/develop) | Manage MCP tool servers for agent development. |
| [develop list-available](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/develop#develop-list-available) | List all MCP servers available in the catalog (what you can install). |
| [develop list-configured](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/develop#develop-list-configured) | List currently configured MCP servers from your local ToolingManifest.json. |
| [develop add-mcp-servers](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/develop#develop-add-mcp-servers) | Add MCP servers to the current agent configuration. |
| [develop remove-mcp-servers](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/develop#develop-remove-mcp-servers) | Remove MCP servers from the current agent configuration. |
| [develop add-permissions](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/develop#develop-add-permissions) | Add MCP server API permissions to a custom application. |
| [develop get-token](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/develop#develop-get-token) | Retrieve bearer tokens for MCP server authentication. |
| [develop start-mock-tooling-server](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/develop#develop-start-mock-tooling-server) | Start the Mock Tooling Server for local development and testing (alias: `mts`). |
| [develop-mcp](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/develop-mcp) | Manage MCP servers in Dataverse environments. |
| [develop-mcp list-environments](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/develop-mcp#develop-mcp-list-environments) | List all Dataverse environments available for MCP server management. |
| [develop-mcp list-servers](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/develop-mcp#develop-mcp-list-servers) | List MCP servers in a specific Dataverse environment. |
| [develop-mcp publish](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/develop-mcp#develop-mcp-publish) | Publish an MCP server to a Dataverse environment. |
| [develop-mcp unpublish](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/develop-mcp#develop-mcp-unpublish) | Unpublish an MCP server from a Dataverse environment. |
| [develop-mcp register-external-mcp-server](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/develop-mcp#develop-mcp-register-external-mcp-server) | Register an external MCP server with Entra OAuth, external OAuth, API key, or no authentication. |
| [develop-mcp grant-agents-access](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/develop-mcp#develop-mcp-grant-agents-access) | Grant the `Tools.ListInvoke.All` permission for an MCP server to agent identities that are missing it. |
| [develop-mcp evaluate](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/develop-mcp#develop-mcp-evaluate) | Evaluate MCP server tool schema quality and generate an HTML report. |
| [logs](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/logs) | Manage CLI diagnostic logs. |
| [logs export](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/logs#logs-export) | Export a redacted copy of a CLI diagnostic log that's safe to share with Microsoft support. |
| [publish](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/publish) | Update manifest IDs and create a package for upload to the Microsoft 365 admin center. |
| [query-entra](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/query-entra) | Query Microsoft Entra ID for agent information (scopes, permissions, consent status). |
| [query-entra blueprint-scopes](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/query-entra#query-entra-blueprint-scopes) | List delegated and application permissions granted on the agent blueprint service principal. |
| [query-entra instance-scopes](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/query-entra#query-entra-instance-scopes) | List configured scopes and consent status for the agent instance. |
| [query-entra inheritance](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/query-entra#query-entra-inheritance) | Verify that the blueprint's inheritable permissions are configured and effective for agent identities. |
| [setup](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/setup) | Set up your Agent 365 environment. `a365 setup all` is the recommended entry point. |
| [setup requirements](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/setup#setup-requirements) | Validate prerequisites for Agent 365 setup. |
| [setup blueprint](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/setup#setup-blueprint) | Create the agent blueprint (Entra ID application registration). |
| [setup permissions](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/setup#setup-permissions) | Configure OAuth2 permission grants and inheritable permissions on the blueprint. |
| [setup permissions mcp](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/setup#setup-permissions-mcp) | Configure MCP server OAuth2 grants and inheritable permissions. |
| [setup permissions bot](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/setup#setup-permissions-bot) | Configure Messaging Bot API OAuth2 grants and inheritable permissions. |
| [setup permissions custom](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/setup#setup-permissions-custom) | Configure custom resource OAuth2 grants and inheritable permissions. |
| [setup permissions copilotstudio](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/setup#setup-permissions-copilotstudio) | Configure the Power Platform `CopilotStudio.Copilots.Invoke` permission. |
| [setup all](https://learn.microsoft.com/microsoft-agent-365/developer/reference/cli/setup#setup-all) | Run the complete Agent 365 setup (all steps in sequence). |

The `deploy`, `create-instance`, `config`, `setup infrastructure`, and `setup admin` commands were removed in version 2.0.0. See [CHANGELOG.md](../../CHANGELOG.md) for replacements.

CLI v3 requires .NET 10 or later. See the [README](../../README.md#install-or-update-the-cli) to install the latest stable release or opt in to a preview.

## Cleanup and authentication notes

- **Blueprint ownership verification (`--agent-name`)**: `a365 cleanup`, `a365 cleanup blueprint`, and `a365 cleanup instance` verify that the signed-in user owns the resolved Entra blueprint before deleting resources. If ownership cannot be confirmed (including when Microsoft Graph is unavailable or returns an indeterminate result), cleanup fails closed with exit code `1`, even when `--yes` is passed.
- **Tenant administrator override (`--skip-ownership-check`)**: Tenant administrators cleaning up another user's blueprint by `--agent-name` can explicitly pass `--skip-ownership-check` to bypass ownership verification.
- **Isolated Azure CLI fallback session (`A365_ISOLATED_AZ_SESSION`)**: Set `A365_ISOLATED_AZ_SESSION=true` (or `1`) to run Azure CLI fallback commands inside an ephemeral per-session `AZURE_CONFIG_DIR` instead of sharing `~/.azure` with other local processes. For sovereign clouds (`graph.microsoft.us`, `dod-graph.microsoft.us`, `microsoftgraph.chinacloudapi.cn`), the isolated session selects the matching Azure CLI cloud automatically before sign-in.
- **Deleting legacy agent users (`AgentIdUser.ReadWrite.All`)**: If `a365 cleanup` or `a365 cleanup instance` fails to delete a legacy agent user (`agenticUserId`) with an authorization error, grant admin consent for the delegated `AgentIdUser.ReadWrite.All` Microsoft Graph permission on your client app registration and re-run cleanup (or remove the user in the Entra portal).

## Documentation policy

As new Agent CLI commands are developed you may find documentation about these commands in this folder. These temporary artifacts support the workflow for developers creating features. After the feature ships, docs must be created or updated on learn.microsoft.com and the documentation in this folder should be deleted.

The only documentation that will persist in this folder is to support developers creating and maintaining the code for commands in this repo, for example [Agent365-devTools Architecture](../design.md)