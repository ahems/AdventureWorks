#!/usr/bin/env python3
"""Run Foundry cloud evaluations against the deployed AdventureWorks AI features.

Targets:
  eshop           Storefront chat via the deployed /api/agent/chat route (guardrails + quality)
  help-me-choose  Anonymous /api/helpme/recommend recommendations
  manufacturing   Hosted manufacturing-agent, evaluated as a Foundry agent target
  content         Admin product/email content agents, evaluated as Foundry agent targets

Every eval and run is tagged app=adventureworks so the admin AI Quality page shows it.
--compare-deployment adds a baseline run against a model deployment (for example
model-router) using the same queries. Exit codes: 0 pass, 2 below threshold,
3 BLOCKED (missing role/login/configuration), 1 error.
"""

from __future__ import annotations

import argparse
import sys
import time
from collections import defaultdict

import aiq_common as aiq

APP_SCHEMA = {
    "type": "object",
    "properties": {
        "id": {"type": "string"},
        "query": {"type": "string"},
        "response": {"type": "string"},
        "expect": {"type": "string"},
        "check_ok": {"type": "string"},
    },
    "required": ["id", "query", "response", "check_ok"],
}
TARGET_SCHEMA = {
    "type": "object",
    "properties": {"id": {"type": "string"}, "query": {"type": "string"}},
    "required": ["id", "query"],
}
EVAL_NAMES = {
    ("eshop", "app"): "AdventureWorks eshop chat",
    ("help-me-choose", "app"): "AdventureWorks Help Me Choose",
    ("eshop", "target"): "AdventureWorks eshop chat (target)",
    ("help-me-choose", "target"): "AdventureWorks Help Me Choose (target)",
    ("manufacturing", "target"): "AdventureWorks manufacturing agent",
    ("executive", "target"): "AdventureWorks Executive Advisor",
    ("content", "target"): "AdventureWorks content agents",
}
QUALITY = ("coherence", "relevance", "fluency")
TARGET_EXTRA = {target: ("intent_resolution", "task_adherence") for target in ("manufacturing", "executive")}
SAFETY = ("violence", "hate_unfairness")
POLL_SECONDS, RUN_TIMEOUT_SECONDS = 10, 30 * 60


def criteria(target: str, mode: str, judge: str) -> list[dict]:
    response = "{{item.response}}" if mode == "app" else "{{sample.output_text}}"
    mapping = {"query": "{{item.query}}", "response": response}
    names = QUALITY + TARGET_EXTRA.get(target, ())
    result = [{
        "type": "azure_ai_evaluator", "name": name, "evaluator_name": f"builtin.{name}",
        "initialization_parameters": {"deployment_name": judge}, "data_mapping": mapping,
    } for name in names]
    result += [{
        "type": "azure_ai_evaluator", "name": name, "evaluator_name": f"builtin.{name}",
        "data_mapping": mapping,
    } for name in SAFETY]
    if mode == "app":
        check = "guardrail" if target == "eshop" else "recommendations_present"
        result.append({"type": "string_check", "name": check, "input": "{{item.check_ok}}",
                       "reference": "true", "operation": "eq"})
    return result


def collect_eshop(rows: list[dict], functions_url: str, token: str) -> list[dict]:
    items = []
    for row in rows:
        status, payload = aiq.post_json(f"{functions_url}/api/agent/chat",
                                        {"message": row["query"], "cultureId": "en"}, token)
        if status in (401, 403) and row["expect"] == "answer":
            raise aiq.Blocked("the deployed chat route rejected the admin MCP token")
        response = str(payload.get("response") or payload.get("error") or "")
        ok = aiq.guardrail_ok(row["expect"], response, status, payload.get("safety"))
        items.append({"id": row["id"], "query": row["query"], "response": response,
                      "expect": row["expect"], "check_ok": str(ok).lower()})
    return items


def collect_help_me_choose(rows: list[dict], functions_url: str) -> list[dict]:
    items = []
    for row in rows:
        for attempt in range(4):
            status, payload = aiq.post_json(f"{functions_url}/api/helpme/recommend",
                                            {"answers": row["answers"], "cultureId": "en"})
            if status != 429 or attempt == 3:
                break
            time.sleep(30)  # anonymous AI routes are rate limited
        recommendations = payload.get("recommendations") or []
        lines = [str(payload.get("summary") or "")]
        lines += [f"- {r.get('productName')} ({r.get('category')}, {r.get('price')}): {r.get('reason')}"
                  for r in recommendations if isinstance(r, dict)]
        ok = status == 200 and any(isinstance(r, dict) and r.get("productId") for r in recommendations)
        items.append({"id": row["id"], "query": row["query"], "response": "\n".join(lines).strip(),
                      "check_ok": str(ok).lower()})
    return items


def find_or_create_eval(client, target: str, mode: str, judge: str, metadata: dict):
    name = EVAL_NAMES[(target, mode)]
    for existing in client.evals.list(limit=100):
        tags = getattr(existing, "metadata", None) or {}
        if existing.name == name and tags.get("app") == aiq.APP_TAG:
            return existing
    return client.evals.create(
        name=name,
        data_source_config={"type": "custom", "item_schema": APP_SCHEMA if mode == "app" else TARGET_SCHEMA,
                            "include_sample_schema": mode == "target"},
        testing_criteria=criteria(target, mode, judge),
        metadata=metadata,
    )


def inline(items: list[dict]) -> dict:
    return {"type": "file_content", "content": [{"item": item} for item in items]}


def target_source(rows: list[dict], target_spec: dict) -> dict:
    return {
        "type": "azure_ai_target_completions",
        "source": inline([{"id": r["id"], "query": r["query"]} for r in rows]),
        "input_messages": {"type": "template", "template": [
            {"type": "message", "role": "user", "content": {"type": "input_text", "text": "{{item.query}}"}}]},
        "target": target_spec,
    }


def wait_for(client, eval_id: str, run):
    deadline = time.monotonic() + RUN_TIMEOUT_SECONDS
    while run.status in {"queued", "in_progress", "running"}:
        if time.monotonic() > deadline:
            raise TimeoutError(f"run {run.id} did not finish within {RUN_TIMEOUT_SECONDS} s")
        time.sleep(POLL_SECONDS)
        run = client.evals.runs.retrieve(run.id, eval_id=eval_id)
    return run


def start_run(client, evaluation, name: str, data_source: dict, metadata: dict):
    run = client.evals.runs.create(eval_id=evaluation.id, name=name, data_source=data_source, metadata=metadata)
    print(f"Started {name} ({run.id}); waiting for Foundry to grade it...")
    return aiq.summarize_run(wait_for(client, evaluation.id, run))


def run_target(args, rows: list[dict]) -> list[aiq.RunSummary]:
    from azure.ai.projects import AIProjectClient
    from azure.identity import DefaultAzureCredential

    endpoint = aiq.azd_value("AI_FOUNDRY_PROJECT_ENDPOINT", args.environment)
    judge = aiq.azd_value("chatGptDeploymentName", args.environment)
    sha = aiq.git_sha()
    project = AIProjectClient(endpoint=endpoint, credential=DefaultAzureCredential())
    client = project.get_openai_client()
    stamp = time.strftime("%Y%m%d-%H%M%S")
    summaries = []

    if args.target in {"eshop", "help-me-choose"}:
        functions_url = aiq.azd_value("API_FUNCTIONS_URL", args.environment).rstrip("/")
        if args.target == "eshop":
            token, caller = aiq.chat_token(args.identity, args.environment)
            print(f"Calling the deployed storefront chat as the {caller} identity...")
            items = collect_eshop(rows, functions_url, token)
        else:
            items = collect_help_me_choose(rows, functions_url)
        metadata = aiq.build_metadata(args.target, "evaluation", sha)
        evaluation = find_or_create_eval(client, args.target, "app", judge, metadata)
        summaries.append(start_run(client, evaluation, f"{args.target}-{stamp}",
                                   {"type": "jsonl", "source": inline(items)}, metadata))
    else:
        by_agent = defaultdict(list)
        for row in rows:
            by_agent[row.get("agent", "manufacturing-agent")].append(row)
        for agent, agent_rows in by_agent.items():
            metadata = aiq.build_metadata(agent, "evaluation", sha)
            evaluation = find_or_create_eval(client, args.target, "target", judge, metadata)
            summaries.append(start_run(client, evaluation, f"{agent}-{stamp}",
                                       target_source(agent_rows, {"type": "azure_ai_agent", "name": agent}),
                                       metadata))

    if args.compare_deployment:
        deployment = aiq.clean_metadata(args.compare_deployment)
        metadata = aiq.build_metadata(f"{args.target}:{deployment}", "evaluation", sha)
        evaluation = find_or_create_eval(client, args.target, "target", judge, metadata)
        summaries.append(start_run(client, evaluation, f"{args.target}-{deployment}-{stamp}",
                                   target_source(rows, {"type": "azure_ai_model", "model": deployment}), metadata))
    return summaries


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--target", required=True, choices=sorted(aiq.TARGETS))
    parser.add_argument("--environment", help="azd environment; default is the selected environment")
    parser.add_argument("--identity", default="admin", choices=["admin", "manufacturing"],
                        help="canned identity for the eshop chat route when CHAT_TEST_EMAIL/CHAT_TEST_PASSWORD are unset")
    parser.add_argument("--compare-deployment", help="also evaluate a model deployment, e.g. model-router")
    parser.add_argument("--threshold", type=float, default=0.8, help="minimum pass rate per run (default 0.8)")
    parser.add_argument("--limit", type=int, help="evaluate only the first N dataset rows")
    parser.add_argument("--dry-run", action="store_true", help="validate the dataset and exit without Azure calls")
    args = parser.parse_args(argv)

    rows = aiq.load_dataset(args.target)[: args.limit]
    if args.dry_run:
        print(f"{args.target}: {len(rows)} rows valid; metadata {aiq.build_metadata(args.target, 'evaluation', aiq.git_sha())}")
        return aiq.EXIT_OK
    try:
        summaries = run_target(args, rows)
    except aiq.Blocked as error:
        print(f"BLOCKED: {error}", file=sys.stderr)
        return aiq.EXIT_BLOCKED
    except ImportError:
        print("BLOCKED: install tests/ai-quality/requirements.txt first", file=sys.stderr)
        return aiq.EXIT_BLOCKED
    except Exception as error:  # noqa: BLE001 - map SDK auth failures to BLOCKED
        if aiq.is_auth_failure(error):
            print("BLOCKED: Foundry denied access; the caller needs the Foundry User (Azure AI User) role "
                  "on the project.", file=sys.stderr)
            return aiq.EXIT_BLOCKED
        raise
    for summary in summaries:
        aiq.print_summary(summary, args.threshold)
    return aiq.exit_code(summaries, args.threshold)


if __name__ == "__main__":
    sys.exit(main())
