---
title: Agent optimization loop
summary: How to improve an AdventureWorks Foundry agent's instructions with evaluation results and the Foundry prompt/agent optimizer while keeping scripts/utilities/agents as the single source of truth.
audience: [developer, demo-presenter]
components: [ai-foundry, scripts, tests]
related:
  - docs/testing/ai-quality.md
  - docs/features/ai/foundry-agents.md
  - docs/features/ai/decision-model.md
---

# Agent optimization loop

Agent instructions live in `scripts/utilities/agents/<agent>.sh`. Deployment hooks
apply them to Foundry, and `postdeploy.sh` re-applies every prompt-agent definition
when `agent-config-fingerprint.py` detects a change. **An edit made only in the
Foundry portal is overwritten on the next change and is not reproducible.** Always
copy accepted changes back into the script.

## Loop

1. **Measure.** Run a baseline evaluation and note the pass rate on the admin
   **AI Quality** page or in the Foundry report:

   ```bash
   python3 tests/ai-quality/run_evals.py --target eshop
   ```

2. **Optimize in Foundry.** Open the agent in the Foundry portal and run the
   **prompt optimizer** against its instructions. For multi-step agents, use the
   **agent optimizer** (preview) with the same evaluation. Review each suggested
   change against the guardrail rules in the script. Never accept a change that
   loosens a refusal, authority or privacy rule.
3. **Copy back.** Paste the accepted instructions into the `INSTRUCTIONS` variable of
   the matching script, for example `scripts/utilities/agents/eshop-chat-agent.sh`.
   Keep site-content and locale placeholders intact.
4. **Deploy.** `azd deploy --no-prompt` runs `postdeploy.sh`. The changed fingerprint
   re-applies the agent definitions.
5. **Re-measure.** Rerun the same evaluation, and the red team for guardrail-heavy
   agents. Compare the runs on the AI Quality page:

   ```bash
   python3 tests/ai-quality/run_evals.py --target eshop
   python3 tests/ai-quality/run_redteam.py --mode local
   ```

6. **Keep or revert.** Keep the change only if quality improves and the guardrail
   and red-team results do not regress.

## Model comparison

To see whether a cheaper or routed model would serve an agent's workload, add
`--compare-deployment model-router` (or another deployment) to the evaluation. The
extra run sends the same queries straight to that deployment. Each prompt agent's
deployment is chosen in its script through `AGENT_MODEL_DEPLOYMENT` (tool-free content
agents use `content_model_deployment` in `scripts/utilities/agents/lib/common.sh`,
which prefers the model router; agents with tools stay on the chat deployment), so
change it there and redeploy.

## Hosted manufacturing agent

The hosted `manufacturing-agent` is code, not a prompt agent. Change its
instructions in `manufacturing-agent/mcp-tools/src/mcp-tools/Program.cs`, deploy
with `azd deploy manufacturing-agent --no-prompt`, and evaluate with
`--target manufacturing`.
