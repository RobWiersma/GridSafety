#!/usr/bin/env python3
"""
Pulls the AWS side of a stress test run from CloudWatch: per-minute Lambda invocations, throttles, errors, concurrency,
duration, how long throttled IoT messages waited (AsyncEventAge) and how far the stream consumers fell behind
(IteratorAge), plus the HTTP API's errors and latency, IoT rule failures and DynamoDB throttles.

    python scripts/stress-metrics.py artifacts/stress/<run>            # reads <run>/window.txt from the simulator
    python scripts/stress-metrics.py <run> --profile gridsafety --stack GridSafety-dev

Needs only read access (CloudFormation, CloudWatch). Uses the AWS CLI; one GetMetricData call costs about $0.01 per
1,000 metrics, so a run is a fraction of a cent. Writes <run>/aws-metrics.csv and prints a summary.
"""
import argparse
import csv
import datetime as dt
import json
import os
import subprocess
import sys
import tempfile


def aws(profile, *args):
    out = subprocess.run(["aws", *args, "--profile", profile, "--output", "json"], capture_output=True, text=True)
    if out.returncode != 0:
        sys.exit(f"aws {' '.join(args[:2])} failed: {out.stderr.strip()}")
    return json.loads(out.stdout or "{}")


def stack_resources(profile, stack):
    resources, token = [], None
    while True:
        args = ["cloudformation", "list-stack-resources", "--stack-name", stack]
        if token:
            args += ["--next-token", token]
        page = aws(profile, *args)
        resources += page.get("StackResourceSummaries", [])
        token = page.get("NextToken")
        if not token:
            return resources


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("run", help="The simulator's output folder (has window.txt)")
    ap.add_argument("--profile", default="gridsafety")
    ap.add_argument("--stack", default="GridSafety-dev")
    ap.add_argument("--pad-minutes", type=int, default=5, help="Minutes to include after the run, while backlogs drain")
    a = ap.parse_args()

    start_s, end_s = open(os.path.join(a.run, "window.txt")).read().split()
    start = dt.datetime.fromisoformat(start_s.replace("Z", "+00:00")).replace(second=0) - dt.timedelta(minutes=1)
    end = dt.datetime.fromisoformat(end_s.replace("Z", "+00:00")) + dt.timedelta(minutes=a.pad_minutes)

    res = stack_resources(a.profile, a.stack)
    def physical(rtype, logical_prefix=""):
        return [(r["LogicalResourceId"], r["PhysicalResourceId"]) for r in res
                if r["ResourceType"] == rtype and r["LogicalResourceId"].startswith(logical_prefix)]

    functions = [(l, p) for l, p in physical("AWS::Lambda::Function") if not l.startswith("Custom")]
    tables = physical("AWS::DynamoDB::Table") + physical("AWS::DynamoDB::GlobalTable")
    http_api = physical("AWS::ApiGatewayV2::Api", "HttpApi")
    rules = physical("AWS::IoT::TopicRule")

    queries, labels = [], {}
    def q(label, namespace, metric, dims, stat):
        qid = f"m{len(queries)}"
        labels[qid] = label
        queries.append({"Id": qid, "Label": label, "ReturnData": True, "MetricStat": {
            "Metric": {"Namespace": namespace, "MetricName": metric, "Dimensions": [{"Name": k, "Value": v} for k, v in dims.items()]},
            "Period": 60, "Stat": stat}})

    q("account ConcurrentExecutions max", "AWS/Lambda", "ConcurrentExecutions", {}, "Maximum")
    for logical, name in functions:
        short = logical[:-8] if len(logical) > 8 and all(c in "0123456789ABCDEF" for c in logical[-8:]) else logical
        d = {"FunctionName": name}
        q(f"{short} Invocations", "AWS/Lambda", "Invocations", d, "Sum")
        q(f"{short} Throttles", "AWS/Lambda", "Throttles", d, "Sum")
        q(f"{short} Errors", "AWS/Lambda", "Errors", d, "Sum")
        q(f"{short} ConcurrentExecutions max", "AWS/Lambda", "ConcurrentExecutions", d, "Maximum")
        q(f"{short} Duration p95 ms", "AWS/Lambda", "Duration", d, "p95")
        q(f"{short} AsyncEventAge max ms", "AWS/Lambda", "AsyncEventAge", d, "Maximum")
        q(f"{short} AsyncEventsDropped", "AWS/Lambda", "AsyncEventsDropped", d, "Sum")
        q(f"{short} IteratorAge max ms", "AWS/Lambda", "IteratorAge", d, "Maximum")
    for _, api_id in http_api:
        d = {"ApiId": api_id}
        q("HttpApi Count", "AWS/ApiGateway", "Count", d, "Sum")
        q("HttpApi 4xx", "AWS/ApiGateway", "4xx", d, "Sum")
        q("HttpApi 5xx", "AWS/ApiGateway", "5xx", d, "Sum")
        q("HttpApi Latency p95 ms", "AWS/ApiGateway", "Latency", d, "p95")
    for _, rule in rules:
        q("IoT rule TopicMatch", "AWS/IoT", "TopicMatch", {"RuleName": rule}, "Sum")
        q("IoT rule Lambda Failure", "AWS/IoT", "Failure", {"RuleName": rule, "ActionType": "Lambda"}, "Sum")
    for _, table in tables:
        d = {"TableName": table}
        q("DynamoDB ConsumedWriteCapacityUnits", "AWS/DynamoDB", "ConsumedWriteCapacityUnits", d, "Sum")
        q("DynamoDB WriteThrottleEvents", "AWS/DynamoDB", "WriteThrottleEvents", d, "Sum")
        q("DynamoDB ReadThrottleEvents", "AWS/DynamoDB", "ReadThrottleEvents", d, "Sum")

    series = {}
    for i in range(0, len(queries), 400):
        with tempfile.NamedTemporaryFile("w", suffix=".json", delete=False) as f:
            json.dump(queries[i:i + 400], f)
            path = f.name
        try:
            token = None
            while True:
                args = ["cloudwatch", "get-metric-data", "--metric-data-queries", f"file://{path}",
                        "--start-time", start.isoformat(), "--end-time", end.isoformat(), "--scan-by", "TimestampAscending"]
                if token:
                    args += ["--next-token", token]
                page = aws(a.profile, *args)
                for r in page.get("MetricDataResults", []):
                    s = series.setdefault(labels[r["Id"]], {})
                    s.update(dict(zip(r["Timestamps"], r["Values"])))
                token = page.get("NextToken")
                if not token:
                    break
        finally:
            os.unlink(path)

    series = {k: v for k, v in series.items() if v and any(x for x in v.values())}
    times = sorted({t for v in series.values() for t in v})
    out = os.path.join(a.run, "aws-metrics.csv")
    with open(out, "w", newline="") as f:
        w = csv.writer(f)
        w.writerow(["minute_utc", *series])
        for t in times:
            w.writerow([t, *[f"{series[k].get(t, ''):.0f}" if isinstance(series[k].get(t), float) else "" for k in series]])

    print(f"AWS metrics {start:%H:%M} to {end:%H:%M} UTC ({len(times)} minutes), non-zero series only:")
    width = max((len(k) for k in series), default=10)
    for k, v in series.items():
        vals = list(v.values())
        agg = max(vals) if ("max" in k or "p95" in k) else sum(vals)
        kind = "peak" if ("max" in k or "p95" in k) else "total"
        print(f"  {k:<{width}}  {kind} {agg:>12,.0f}")
    print(f"Wrote {out}")


if __name__ == "__main__":
    main()
