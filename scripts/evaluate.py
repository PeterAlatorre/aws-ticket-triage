"""Evaluate fictional tickets against a running Ticket Triage API."""

import argparse
import json
import sys
import time
import urllib.error
import urllib.request
import uuid
from pathlib import Path


CATEGORIES = {"access", "billing", "integration", "other"}
PRIORITIES = {"normal", "high"}
DEFAULT_DATASET = Path(__file__).resolve().parent.parent / "evaluations" / "tickets-v1.json"


def request(base_url, method, path, payload=None):
    data = json.dumps(payload).encode() if payload is not None else None
    headers = {"Content-Type": "application/json"} if data is not None else {}
    req = urllib.request.Request(base_url + path, data=data, headers=headers, method=method)
    try:
        response = urllib.request.urlopen(req, timeout=30)
    except urllib.error.HTTPError as error:
        response = error
    with response:
        body = response.read()
        try:
            parsed = json.loads(body) if body else None
        except (ValueError, UnicodeDecodeError):
            parsed = None
        return response.status, parsed


def load_dataset(path):
    with open(path, encoding="utf-8") as file:
        dataset = json.load(file)
    if not isinstance(dataset, dict) or not isinstance(dataset.get("version"), str):
        raise ValueError("dataset must have a string version")
    cases = dataset.get("cases")
    if not isinstance(cases, list) or not cases:
        raise ValueError("dataset must contain cases")
    ids = set()
    for case in cases:
        if not isinstance(case, dict):
            raise ValueError("each case must be an object")
        case_id, title, description, expected = (case.get(key) for key in
                                                  ("id", "title", "description", "expected"))
        if not isinstance(case_id, str) or not case_id.strip() or case_id in ids:
            raise ValueError("case ids must be unique nonempty strings")
        ids.add(case_id)
        if (not isinstance(title, str) or not 1 <= len(title.strip()) <= 160
                or not isinstance(description, str) or not 1 <= len(description.strip()) <= 4000):
            raise ValueError(f"{case_id}: invalid title or description")
        if (not isinstance(expected, dict) or not isinstance(expected.get("category"), str)
                or not isinstance(expected.get("priority"), str)
                or expected.get("category") not in CATEGORIES
                or expected.get("priority") not in PRIORITIES):
            raise ValueError(f"{case_id}: invalid expected labels")
    return dataset


def valid_classification(value, expected_source):
    return (isinstance(value, dict)
            and isinstance(value.get("category"), str)
            and isinstance(value.get("priority"), str)
            and value.get("category") in CATEGORIES
            and value.get("priority") in PRIORITIES
            and isinstance(value.get("reason"), str)
            and 1 <= len(value["reason"].strip()) <= 240
            and value.get("source") == expected_source)


def evaluate(base_url, dataset, health):
    expected_source = health["classifier"].lower()
    results = []
    for case in dataset["cases"]:
        result = {"id": case["id"], "expected": case["expected"], "actual": None,
                  "status": None, "latency_ms": None}
        try:
            status, ticket = request(base_url, "POST", "/tickets", {
                "title": case["title"], "description": case["description"]
            })
            if status != 201 or not isinstance(ticket, dict):
                result["status"] = f"ticket_creation_http_{status}"
            else:
                try:
                    ticket_id = str(uuid.UUID(ticket["id"]))
                except (KeyError, ValueError, TypeError, AttributeError):
                    result["status"] = "invalid_ticket_response"
                else:
                    start = time.perf_counter()
                    try:
                        status, response = request(base_url, "POST", f"/tickets/{ticket_id}/classification")
                    finally:
                        result["latency_ms"] = round((time.perf_counter() - start) * 1000, 3)
                    if status != 200:
                        result["status"] = f"classification_http_{status}"
                    else:
                        classification = response.get("classification") if isinstance(response, dict) else None
                        if isinstance(classification, dict):
                            result["actual"] = {key: classification.get(key) for key in ("category", "priority", "source")}
                        result["status"] = "ok" if valid_classification(classification, expected_source) else "invalid_classification"
        except (urllib.error.URLError, TimeoutError, OSError):
            result["status"] = "request_error"
        results.append(result)

    total = len(results)
    category_correct = sum(r["status"] == "ok" and r["actual"]["category"] == r["expected"]["category"]
                           for r in results)
    priority_correct = sum(r["status"] == "ok" and r["actual"]["priority"] == r["expected"]["priority"]
                           for r in results)
    return {
        "dataset_version": dataset["version"],
        "api": {"storage": health["storage"], "classifier": health["classifier"]},
        "cases": results,
        "summary": {
            "total": total,
            "category_correct": category_correct,
            "category_accuracy": category_correct / total,
            "priority_correct": priority_correct,
            "priority_accuracy": priority_correct / total,
            "invalid_classifications": sum(r["status"] == "invalid_classification" for r in results),
            "errors": sum(r["status"] not in ("ok", "invalid_classification") for r in results),
        },
    }


def fraction(value):
    number = float(value)
    if not 0 <= number <= 1:
        raise argparse.ArgumentTypeError("must be between 0 and 1")
    return number


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--url", default="http://localhost:5107")
    parser.add_argument("--dataset", type=Path, default=DEFAULT_DATASET)
    parser.add_argument("--allow-bedrock", action="store_true")
    parser.add_argument("--min-category-accuracy", type=fraction, default=0.0)
    parser.add_argument("--min-priority-accuracy", type=fraction, default=0.0)
    args = parser.parse_args()
    try:
        dataset = load_dataset(args.dataset)
        url = args.url.rstrip("/")
        status, health = request(url, "GET", "/health")
        if (status != 200 or not isinstance(health, dict) or health.get("status") != "alive"
                or health.get("classifier") not in ("Demo", "Bedrock")
                or health.get("storage") not in ("Memory", "SqlServer")):
            raise ValueError("health response does not identify a supported API")
        if health["classifier"] == "Bedrock" and not args.allow_bedrock:
            raise ValueError("Bedrock requires explicit --allow-bedrock")
        report = evaluate(url, dataset, health)
    except (OSError, ValueError, urllib.error.URLError) as error:
        print(f"evaluation failed: {error}", file=sys.stderr)
        return 2
    print(json.dumps(report, indent=2))
    summary = report["summary"]
    return int(summary["errors"] > 0 or summary["invalid_classifications"] > 0
               or summary["category_accuracy"] < args.min_category_accuracy
               or summary["priority_accuracy"] < args.min_priority_accuracy)


if __name__ == "__main__":
    sys.exit(main())
