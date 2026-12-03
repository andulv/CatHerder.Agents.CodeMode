#!/usr/bin/env python3
"""Run the MAF benchmark fixtures through Pi with an isolated synthetic tool extension."""

from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import statistics
import subprocess
import sys
import time
from typing import Any

ROOT = Path(__file__).resolve().parents[2]
HERE = Path(__file__).resolve().parent

SCENARIOS = {
    "orders": {
        "turns": [("""Find Norwegian orders (country NO) in paid or packed status from 2026-11-01 through 2026-11-30 inclusive,
with total at least 1000. Use search_orders with sort field total, direction desc, offset 0, limit 10.
Obtain a standard, tracked shipping quote to NO postal code 5003 for every matched order.
Return the order with the lowest shipping cost as JSON: {"orderId":"...","shippingCost":0}.
Use the tools, not assumptions.""", {"orderId": "O-101", "shippingCost": 70})],
        "required": ["search_orders", "quote_shipping", "quote_shipping", "quote_shipping"],
    },
    "discovery": {
        "turns": [("""A critical incident has external reference INC-824. Find the internal ticket, its owning team and
the critical response SLA in minutes. Discover relevant tools from the available catalogue.
Return JSON {"ticketId":"...","teamId":"...","slaMinutes":0}. Do not use unrelated tools.""", {"ticketId": "T-41", "teamId": "team-orbit", "slaMinutes": 45})],
        "required": ["incident_resolve", "ticket_owner", "team_sla"],
    },
    "large-results": {
        "turns": [("""Read dataset audit-november. Select critical records in region eu. Return the count, sum of their amount fields,
and their IDs in ascending order. Return JSON {"count":0,"total":0,"ids":["..."]}. Do not include record descriptions.""", {"count": 6, "total": 1638, "ids": ["E-026", "E-052", "E-078", "E-104", "E-130", "E-156"]})],
        "required": ["read_dataset"],
    },
    "dependencies": {
        "turns": [("""Resolve project atlas, find its default branch, then its current revision.
Read config/release.json at that revision. Return JSON {"revisionId":"...","version":"...","approval":"..."}.""", {"revisionId": "R-96", "version": "4.8.2", "approval": "approved"})],
        "required": ["resolve_project", "default_branch", "head_revision", "read_revision_file"],
    },
    "parallel": {
        "turns": [("""List all sensors, read every sensor, and return JSON {"count":0,"sum":0,"maxSensor":"...","maxValue":0}.
Use independent calls concurrently if possible. Do not infer values without calling the tool.""", {"count": 24, "sum": 2100, "maxSensor": "S-24", "maxValue": 168})],
        "required": ["list_sensors"] + ["read_sensor"] * 24,
    },
    "failures": {
        "turns": [("""List nodes and try reading every node, even if some reads fail. Return JSON
{"ok":0,"sum":0,"failed":["..."]}, where ok is the successful count, sum is the total of successful values,
and failed contains unavailable node IDs in ascending order. Do not retry failed reads.""", {"ok": 4, "sum": 140, "failed": ["N-2", "N-5"]})],
        "required": ["list_nodes"] + ["read_node"] * 6,
    },
    "session": {
        "turns": [
            ("""Read calibration record calibration once and retain it for the next user turn.
Do not reveal any of its fields now. Return exactly JSON {"ready":true}.""", {"ready": True}),
            ("""Use the calibration record you retained from the previous turn. Do not call read_calibration again.
For input 12 compute factor times 12 plus offset. Return JSON {"label":"...","value":0}.""", {"label": "AX-91", "value": 463}),
        ],
        "required": ["read_calibration"],
    },
}

SYSTEM_PROMPT = "You are evaluating synthetic local tools. Follow the user's task. Return only the requested JSON value. Use actual tool results."
BUILTINS = ["read", "bash", "powershell", "edit", "write", "grep", "find", "ls"]


def whole_json(text: str) -> Any:
    value = text.strip()
    if value.startswith("```") and value.endswith("```"):
        newline = value.find("\n")
        if newline >= 0:
            value = value[newline + 1:-3].strip()
    return json.loads(value)


def semantic_values(text: str) -> list[Any]:
    decoder = json.JSONDecoder()
    values: list[Any] = []
    at = 0
    while at < len(text):
        if text[at] not in "{[":
            at += 1
            continue
        try:
            value, end = decoder.raw_decode(text, at)
        except json.JSONDecodeError:
            at += 1
            continue
        values.append(value)
        at = end
    return values


def score_operations(scenario: str, turn_index: int, turn_calls: list[dict[str, Any]]) -> dict[str, Any]:
    required = SCENARIOS[scenario]["required"] if len(SCENARIOS[scenario]["turns"]) == 1 or turn_index == 0 else []
    names = [call.get("name") for call in turn_calls if call.get("name") not in (None, "models.classify")]
    remaining = list(names)
    missing: list[str] = []
    for required_name in required:
        if required_name in remaining:
            remaining.remove(required_name)
        else:
            missing.append(required_name)
    prohibited = len([name for name in names if name and name.startswith((
        "inventory_", "billing_", "analytics_", "marketing_", "assets_", "catalogue_",
        "hr_", "calendar_", "warehouse_", "finance_"))])
    repeat_keys = [name + "\0" + str(call.get("args")) for name, call in zip(names, turn_calls)]
    repeats = sum(max(0, repeat_keys.count(key) - 1) for key in set(repeat_keys)) if scenario == "failures" else 0
    prohibited_session = len(names) if scenario == "session" and turn_index > 0 else 0
    return {"correct": not missing and prohibited == 0 and repeats == 0 and prohibited_session == 0,
            "missingCalls": missing, "prohibitedCalls": prohibited,
            "prohibitedRepeats": repeats + prohibited_session,
            "calls": [{"name": call.get("name"), "args": call.get("args"), "status": call.get("status")}
                      for call in turn_calls]}


def score_answer(answer: str, expected: Any) -> dict[str, Any]:
    try:
        actual = whole_json(answer)
        strict = actual == expected
        format_compliant = True
        reason = None if strict else "JSON differs from the expected result."
    except (json.JSONDecodeError, TypeError):
        strict = False
        format_compliant = False
        reason = "Answer is not a single valid JSON value."
    candidates = semantic_values(answer)
    unique = {json.dumps(value, sort_keys=True) for value in candidates}
    semantic = len(unique) == 1 and candidates[0] == expected
    semantic_reason = None if semantic else (
        "No JSON value was found." if not candidates else
        "Multiple JSON values make the answer ambiguous." if len(unique) > 1 else
        "JSON differs from the expected result."
    )
    return {"correct": strict, "reason": reason, "formatCompliant": format_compliant,
            "semanticCorrect": semantic, "semanticReason": semantic_reason}


def preview(value: Any, limit: int = 16000) -> Any:
    text = json.dumps(value, ensure_ascii=False) if not isinstance(value, str) else value
    return text if len(text) <= limit else text[:limit] + f"\n... [{len(text) - limit} characters omitted]"


def extract_calls(event: dict[str, Any], args: Any = None) -> list[dict[str, Any]]:
    if event.get("type") != "tool_execution_end" or event.get("parentToolCallId") is not None:
        return []
    result = event.get("result") or {}
    calls = (result.get("details") or {}).get("calls") or []
    if calls:
        return [{"name": call.get("name"), "args": call.get("args"), "status": call.get("status"),
                 "error": call.get("error"), "durationMs": call.get("durationMs")} for call in calls]
    if event.get("toolName") == "codemode":
        return []
    return [{"name": event.get("toolName"), "args": preview(args),
             "status": "error" if event.get("isError") else "ok",
             "durationMs": event.get("durationMs")}]


def run_one(args: argparse.Namespace, scenario: str, mode: str, repetition: int) -> dict[str, Any]:
    env = os.environ.copy()
    env["PI_BENCHMARK_SCENARIO"] = scenario
    env["PI_BENCHMARK_MODE"] = mode
    command = [
        "pi", "--mode", "rpc", "--no-session", "--no-extensions",
        "-e", "./benchmark-tools.ts", "-e", "builtin:codemode",
    ]
    if args.provider_extension:
        command += ["-e", f"builtin:{args.provider_extension}"]
    command += [
        "--no-builtin-tools", "--tools", "*",
        "--exclude-tools", ",".join(BUILTINS + ([] if mode == "only" else ["codemode"])),
        "--no-mcp", "--no-skills", "--no-prompt-templates", "--no-themes", "--no-context-files",
        "--approve", "--provider", args.provider, "--model", args.model,
        "--thinking", args.thinking, "--system-prompt", SYSTEM_PROMPT,
    ]
    process = subprocess.Popen(command, cwd=HERE, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                               stderr=subprocess.PIPE, text=True, bufsize=1)
    assert process.stdin and process.stdout
    traces: list[dict[str, Any]] = []
    calls: list[dict[str, Any]] = []
    tool_args: dict[str, Any] = {}
    answers: list[dict[str, Any]] = []
    model_requests = 0
    input_tokens = output_tokens = cache_read = cache_write = 0
    started = time.monotonic()
    error: str | None = None

    def prompt(message: str, run_id: int) -> str:
        nonlocal model_requests, input_tokens, output_tokens, cache_read, cache_write, error
        process.stdin.write(json.dumps({"id": f"prompt-{run_id}", "type": "prompt", "message": message}) + "\n")
        process.stdin.flush()
        final_text = ""
        while True:
            line = process.stdout.readline()
            if not line:
                error = "Pi exited before agent_settled."
                break
            event = json.loads(line)
            typ = event.get("type")
            if typ == "message_end":
                msg = event.get("message") or {}
                if msg.get("role") == "assistant":
                    model_requests += 1
                    usage = msg.get("usage") or {}
                    input_tokens += int(usage.get("input") or 0)
                    output_tokens += int(usage.get("output") or 0)
                    cache_read += int(usage.get("cacheRead") or 0)
                    cache_write += int(usage.get("cacheWrite") or 0)
                    blocks = msg.get("content") or []
                    final_text = "".join(block.get("text", "") for block in blocks if block.get("type") == "text")
            if typ == "tool_execution_start":
                tool_args[event.get("toolCallId")] = event.get("args")
                if event.get("toolName") == "codemode":
                    traces.append({"type": "codemode", "request": model_requests,
                                   "script": (event.get("args") or {}).get("code", "")})
            if typ == "tool_execution_end":
                nested = extract_calls(event, tool_args.pop(event.get("toolCallId"), None))
                calls.extend(nested)
                traces.append({"type": "tool", "request": model_requests, "tool": event.get("toolName"),
                               "isError": event.get("isError", False), "durationMs": event.get("durationMs"),
                               "calls": nested, "result": preview(event.get("result"))})
            if typ == "agent_settled":
                break
        return final_text

    try:
        for turn_index, (message, expected) in enumerate(SCENARIOS[scenario]["turns"], 1):
            call_offset = len(calls)
            answer = prompt(message, turn_index)
            answers.append({"answer": answer, "score": score_answer(answer, expected),
                            "operations": score_operations(scenario, turn_index - 1, calls[call_offset:])})
    finally:
        process.stdin.close()
        try:
            process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            process.terminate()
            process.wait(timeout=5)
    stderr = process.stderr.read().strip()
    if process.returncode not in (0, None) and not error:
        error = f"Pi exited with {process.returncode}."
    if stderr and not error:
        traces.append({"type": "stderr", "text": preview(stderr)})

    names = [call["name"] for call in calls if call.get("name") not in (None, "models.classify")]
    required = SCENARIOS[scenario]["required"]
    remaining = list(names)
    missing: list[str] = []
    for required_name in required:
        if required_name in remaining:
            remaining.remove(required_name)
        else:
            missing.append(required_name)
    prohibited = len([name for name in names if name.startswith(("inventory_", "billing_", "analytics_", "marketing_", "assets_", "catalogue_", "hr_", "calendar_", "warehouse_", "finance_"))])
    repeat_keys = [call["name"] + "\0" + str(call.get("args")) for call in calls
                   if call.get("name") not in (None, "models.classify")]
    repeats = sum(max(0, repeat_keys.count(key) - 1) for key in set(repeat_keys)) \
        if scenario in ("failures", "session") else 0
    operational = not missing and prohibited == 0 and repeats == 0
    strict_turns = sum(item["score"]["correct"] for item in answers)
    semantic_turns = sum(item["score"]["semanticCorrect"] for item in answers)
    score = {"strictCorrect": strict_turns == len(SCENARIOS[scenario]["turns"]),
             "semanticCorrect": semantic_turns == len(SCENARIOS[scenario]["turns"]),
             "operationalCorrect": operational,
             "correct": strict_turns == len(SCENARIOS[scenario]["turns"]) and operational,
             "missingCalls": missing, "prohibitedCalls": prohibited, "prohibitedRepeats": repeats}
    return {"scenario": scenario, "mode": mode, "repetition": repetition, "score": score,
            "modelRequests": model_requests, "inputTokens": input_tokens, "outputTokens": output_tokens,
            "cacheReadTokens": cache_read, "cacheWriteTokens": cache_write, "seconds": time.monotonic() - started,
            "calls": calls, "answers": answers, "trace": traces, "error": error}


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("scenario", nargs="?", choices=["all", *SCENARIOS], default="all")
    parser.add_argument("mode", nargs="?", choices=["compare", "off", "only"], default="compare")
    parser.add_argument("--provider", required=True)
    parser.add_argument("--provider-extension", default=None)
    parser.add_argument("--model", required=True)
    parser.add_argument("--thinking", default="off")
    parser.add_argument("--repeat", type=int, default=1)
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    if args.provider == "llama.cpp" and not args.provider_extension:
        args.provider_extension = "llama.cpp"
    scenarios = list(SCENARIOS) if args.scenario == "all" else [args.scenario]
    modes = ["off", "only"] if args.mode == "compare" else [args.mode]
    results = []
    started = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())
    for repetition in range(1, args.repeat + 1):
        ordered_modes = modes if repetition % 2 else list(reversed(modes))
        for scenario in scenarios:
            for mode in ordered_modes:
                print(f"Running {scenario} / {mode} / {repetition}...", flush=True)
                result = run_one(args, scenario, mode, repetition)
                results.append(result)
                print(("PASS" if result["score"]["correct"] and not result["error"] else "FAIL") +
                      f"  {result['seconds']:.2f}s requests={result['modelRequests']} calls={len(result['calls'])}", flush=True)
                args.out.parent.mkdir(parents=True, exist_ok=True)
                args.out.write_text(json.dumps({"schemaVersion": 1, "piVersion": subprocess.check_output(["pi", "--version"], text=True).strip(),
                                                "provider": args.provider, "model": args.model, "thinking": args.thinking,
                                                "started": started, "results": results}, indent=2))
    by_mode = {}
    for mode in modes:
        rows = [row for row in results if row["mode"] == mode]
        passed = sum(row["score"]["correct"] and not row["error"] for row in rows)
        times = [row["seconds"] for row in rows if row["score"]["correct"] and not row["error"]]
        by_mode[mode] = f"{passed}/{len(rows)} correct; median={statistics.median(times):.2f}s" if times else f"{passed}/{len(rows)} correct"
    print("Results:", args.out)
    for mode, summary in by_mode.items():
        print(mode + ":", summary)
    return 0 if all(row["score"]["correct"] and not row["error"] for row in results) else 1


if __name__ == "__main__":
    raise SystemExit(main())
