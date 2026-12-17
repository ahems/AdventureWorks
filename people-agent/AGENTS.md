# Coding Agent Instructions

This folder is the AdventureWorks **AI HR Assistant** (`people-agent`): a Microsoft Foundry
hosted agent (.NET 10, Microsoft Agent Framework, Responses protocol) that plans staffing
within working-time rules, clears clean timecards and proposes HR actions using the
AdventureWorks People MCP tools served by `api-mcp`. Azure Functions invokes it from the
people agent queue. Repository-wide rules are in
[`.github/copilot-instructions.md`](../.github/copilot-instructions.md); component details
are in [README.md](./README.md).

## Key files

- `src/people-agent/Program.cs` — agent host and HR instructions
- `src/people-agent/McpServiceAuthentication.cs` — autonomy-mode tool allowlists (MCP snake_case wire names), scopes and per-invocation managed-identity token exchange with api-mcp
- `src/people-agent/people-agent.csproj`, `src/people-agent/Dockerfile` — project and container definition
- `azure.yaml` — standalone azd project; the demo deploys through the root `azure.yaml`

## Development workflow

```bash
dotnet build people-agent/src/people-agent/people-agent.csproj   # from the repo root
azd deploy people-agent --no-prompt                              # from the repo root
```

- Deploy only with `azd deploy`. Never run `azd provision`, `azd up` or `azd down`, and never
  patch Azure resources by hand: this is a demo/POC environment (see the
  [demo/POC policy](../.github/copilot-instructions.md#azure-environment-policy-demopoc-only)).
- The root `scripts/hooks/postdeploy.sh` wires api-mcp trust for the agent's identity; wait
  for it before invoking the agent.
- Never add a pay-write tool or the `people.pay.write` scope to any mode; pay is advisory and
  human-approved (`tests/scripts/test_people_agent_tools.py`).
- Never let the instructions use or infer protected attributes (age, gender, marital status,
  national ID, birth date and similar).
- AI invocations cost money and may draft/publish rosters and approve clean timecards in
  FullyAutonomous mode; run them intentionally.
- The `Telemetry/` files are byte-for-byte copies of `api-mcp/AdventureWorks/Telemetry/`;
  keep them in sync (`tests/scripts/test_remote_build_contexts.py`).
- Do not commit or push changes; the user handles Git.

## References

- [README.md](./README.md)
- [Hosted agents overview](https://learn.microsoft.com/en-us/azure/foundry/agents/concepts/hosted-agents)
