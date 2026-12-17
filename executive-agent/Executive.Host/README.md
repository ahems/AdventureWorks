# Business review hosts

Functions owns the Agent Framework workflow, the approval and budget checks,
the SQL reads, and all durable state. Neither host has business tools, an MCP
grant or a database connection. The shared model client sends a single
`store:false` request with a strict output schema; it never replays history.

| Hosted service | Input | Output |
| --- | --- | --- |
| `executive-agent` (Responses 2.0.0) | JSON text with `stage` (`plan` or `synthesize`), `objective`, `from`, `to`, `departments`, optional `findings` and `memory` string arrays | JSON text with `summary` |
| `review-specialist` (native A2A 1.0) | One `ROLE_USER` text part containing JSON with `department`, `from`, `to` and that department's numeric `metrics` from `BusinessReviewEvidence` | One `ROLE_AGENT` text part containing JSON with `summary` and `recommendation` |

The [native protocol](https://learn.microsoft.com/azure/foundry/agents/how-to/host-agent-to-agent-server)
uses the AgentServer Core host on port 8088, `/readiness`, `/a2a` and
`/a2a/.well-known/agent-card.json`. Through Foundry, use `A2A-Version: 1.0`
and an Entra bearer for `https://ai.azure.com/.default` on both discovery
(`GET <base>/agentCard/v1.0`) and `POST <base>` (`SendMessage`, JSON-RPC 2.0).
Check `error` even with HTTP 200. The response uses `result.message`, not a
persisted A2A task. It preserves `contextId` for correlation and reports
`metadata.usage.total_tokens` when supplied by the model. No user identity
header is fabricated or sent downstream.

The root `azure.yaml` bundles both .NET 10 projects. The normal postdeploy
hook publishes `EXECUTIVE_AGENT_ENDPOINT` and `REVIEW_SPECIALIST_A2A_ENDPOINT`
to Functions. The latter is the query-free base URL, not the discovery URL.
Microsoft documents native hosting as preview in supported Foundry regions,
with no preview-specific enrollment. That platform support is not a verified
AdventureWorks deployment: verify gateway discovery and invocation after deployment.
The three operational agents remain Responses services; this adapter is the only
native A2A service in the repository. See the [business review guide](../../docs/features/executive/business-reviews.md#deployment-and-verification).

**Optional managed outbound capability.** Setting `REVIEW_MANAGED_A2A_ENABLED=true`
in the selected azd environment before deployment provisions a
[RemoteA2A connection and v1.0 toolbox](https://learn.microsoft.com/azure/foundry/agents/how-to/tools/agent-to-agent)
using agent identity. The hook records `REVIEW_A2A_TOOLBOX_ENDPOINT`. The
deployer needs connection and toolbox creation rights, and a test caller needs
Foundry Agent Consumer or equivalent access on the target project. This is
separate from Functions' direct JSON-RPC path. The toolbox is deliberately
not attached to the Advisor: model-directed dispatch would bypass the approval
gate. Provisioning is not proof of a managed call. Confirm a sandboxed synthetic
tool invocation and correlate it with the specialist trace separately.

Run offline tests from the repository root:

```bash
dotnet test executive-agent/Executive.Host/Tests
```
