# Coding Agent Instructions

This folder is the AdventureWorks **AI Finance Manager** (`finance-agent`): a Microsoft
Foundry hosted agent (.NET 10, Microsoft Agent Framework, Responses protocol) that explains
why company cash is falling using AdventureWorks finance MCP tools served by `api-mcp`.
Azure Functions invokes it from the finance agent queue. Repository-wide rules are in
[`.github/copilot-instructions.md`](../.github/copilot-instructions.md); runtime details
are in [docs/services/finance-agent.md](../docs/services/finance-agent.md).

## Key files

- `src/finance-agent/Program.cs` — agent host and finance instructions
- `src/finance-agent/McpServiceAuthentication.cs` — autonomy-mode tool allowlists (MCP snake_case wire names), scopes and per-invocation managed-identity token exchange with api-mcp
- `src/finance-agent/finance-agent.csproj`, `src/finance-agent/Dockerfile` — project and container definition
- `azure.yaml` — standalone azd project; the demo deploys through the root `azure.yaml`

## Development workflow

```bash
dotnet build finance-agent/src/finance-agent/finance-agent.csproj   # from the repo root
azd deploy finance-agent --no-prompt                                # from the repo root
```

- Deploy only with `azd deploy`. Never run `azd provision`, `azd up` or `azd down`, and never
  patch Azure resources by hand: this is a demo/POC environment (see the
  [demo/POC policy](../.github/copilot-instructions.md#azure-environment-policy-demopoc-only)).
- The root `scripts/hooks/postdeploy.sh` wires api-mcp trust for the agent's identity; wait
  for it before invoking the agent.
- `azd ai agent run` (from this folder) runs the agent on `http://localhost:8088`, but api-mcp
  only trusts the deployed agent's identity, so test tool calls against the deployed agent.
- AI invocations cost money and may change prices, promotions and store credit holds in
  FullyAutonomous mode; run them intentionally.
- The `Telemetry/` files are byte-for-byte copies of `api-mcp/AdventureWorks/Telemetry/`;
  keep them in sync (`tests/scripts/test_remote_build_contexts.py`).
- Do not commit or push changes; the user handles Git.

## References

- [docs/services/finance-agent.md](../docs/services/finance-agent.md)
- [Hosted agents overview](https://learn.microsoft.com/en-us/azure/foundry/agents/concepts/hosted-agents)
