"""Exercise the running API with fictional tickets in demo or integration mode."""

import argparse
import json
import urllib.error
import urllib.request
import uuid


def request(base_url, method, path, expected_status, payload=None):
    data = json.dumps(payload).encode() if payload is not None else None
    headers = {"Content-Type": "application/json"} if data is not None else {}
    req = urllib.request.Request(base_url + path, method=method, data=data, headers=headers)
    try:
        response = urllib.request.urlopen(req, timeout=30)
    except urllib.error.HTTPError as error:
        response = error
    with response:
        body = response.read()
        if response.status != expected_status:
            raise AssertionError(f"{method} {path}: expected {expected_status}, got {response.status}")
        return json.loads(body) if body else None


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--url", default="http://localhost:5107")
    parser.add_argument("--storage", choices=["Memory", "SqlServer"], default="Memory")
    parser.add_argument("--classifier", choices=["Demo", "Bedrock"], default="Demo")
    args = parser.parse_args()
    url = args.url.rstrip("/")

    health = request(url, "GET", "/health", 200)
    assert health == {"status": "alive", "storage": args.storage, "classifier": args.classifier}, health
    invalid = request(url, "POST", "/tickets", 400, {"title": " ", "description": ""})
    assert set(invalid["errors"]) == {"title", "description"}

    missing = f"/tickets/{uuid.uuid4()}"
    request(url, "GET", missing, 404)
    request(url, "POST", missing + "/classification", 404)

    ticket = request(url, "POST", "/tickets", 201, {
        "title": "Duplicate invoice",
        "description": "A fictional customer received two invoices for a single subscription.",
    })
    route = f"/tickets/{ticket['id']}"
    assert ticket["classification"] is None
    assert request(url, "GET", route, 200) == ticket

    classified = request(url, "POST", route + "/classification", 200)
    label = classified["classification"]
    assert label["category"] == "billing"
    assert label["priority"] == "normal"
    assert label["source"] == args.classifier.lower()
    assert 0 < len(label["reason"]) <= 240
    assert request(url, "POST", route + "/classification", 200) == classified
    assert request(url, "GET", route, 200) == classified
    print(f"PASS: validation, missing IDs, persistence and repeat classification ({args.storage}, {args.classifier})")


if __name__ == "__main__":
    main()
