"""Offline HTTP fixture checks for the evaluation CLI."""

import json
import subprocess
import sys
import tempfile
import threading
import unittest
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


ROOT = Path(__file__).resolve().parent.parent
CLI = ROOT / "scripts" / "evaluate.py"
CASES = [
    {"id": "correct", "title": "correct", "description": "fictional",
     "expected": {"category": "access", "priority": "normal"}},
    {"id": "wrong", "title": "wrong", "description": "fictional",
     "expected": {"category": "billing", "priority": "high"}},
    {"id": "invalid", "title": "invalid", "description": "fictional",
     "expected": {"category": "other", "priority": "normal"}},
    {"id": "incomplete", "title": "incomplete", "description": "fictional",
     "expected": {"category": "other", "priority": "normal"}},
    {"id": "rejected", "title": "rejected", "description": "fictional",
     "expected": {"category": "integration", "priority": "high"}},
]


class FixtureHandler(BaseHTTPRequestHandler):
    def log_message(self, format, *args):
        pass

    def send_json(self, status, value):
        data = json.dumps(value).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        self.send_json(200, {"status": "alive", "storage": "Memory",
                             "classifier": self.server.classifier})

    def do_POST(self):
        if self.path == "/tickets":
            payload = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            self.server.payloads.append(payload)
            ticket_id = str(uuid.uuid4())
            self.server.tickets[ticket_id] = payload["title"]
            self.send_json(201, {"id": ticket_id})
            return
        title = self.server.tickets[self.path.split("/")[2]]
        if title == "rejected":
            self.send_json(502, {"detail": "Classification is temporarily unavailable."})
            return
        classification = {
            "correct": {"category": "access", "priority": "normal", "reason": "Fixture"},
            "wrong": {"category": "access", "priority": "high", "reason": "Fixture"},
            "invalid": {"category": ["unknown"], "priority": "urgent", "reason": "Fixture"},
            "incomplete": {"category": "other"},
        }[title]
        if "reason" in classification:
            classification["source"] = self.server.source_override or self.server.classifier.lower()
        self.send_json(200, {"classification": classification})


class EvaluationChecks(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.server = ThreadingHTTPServer(("127.0.0.1", 0), FixtureHandler)
        cls.thread = threading.Thread(target=cls.server.serve_forever, daemon=True)
        cls.thread.start()

    @classmethod
    def tearDownClass(cls):
        cls.server.shutdown()
        cls.server.server_close()
        cls.thread.join()

    def setUp(self):
        self.server.tickets = {}
        self.server.payloads = []
        self.server.classifier = "Demo"
        self.server.source_override = None

    def run_cli(self, cases, *args):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "cases.json"
            path.write_text(json.dumps({"version": "fixture", "cases": cases}), encoding="utf-8")
            return subprocess.run(
                [sys.executable, str(CLI), "--url", f"http://127.0.0.1:{self.server.server_port}",
                 "--dataset", str(path), *args],
                capture_output=True, text=True, timeout=30,
            )

    def test_metrics_and_bad_responses(self):
        process = self.run_cli(CASES)
        self.assertEqual(process.returncode, 1, process.stderr)
        report = json.loads(process.stdout)
        self.assertEqual(report["dataset_version"], "fixture")
        self.assertEqual(report["summary"], {
            "total": 5, "category_correct": 1, "category_accuracy": 0.2,
            "priority_correct": 2, "priority_accuracy": 0.4,
            "invalid_classifications": 2, "errors": 1,
        })
        self.assertEqual([case["status"] for case in report["cases"]],
                         ["ok", "ok", "invalid_classification", "invalid_classification",
                          "classification_http_502"])
        self.assertEqual(report["cases"][1]["actual"],
                         {"category": "access", "priority": "high", "source": "demo"})
        self.assertTrue(all(case["latency_ms"] >= 0 for case in report["cases"]))
        self.assertEqual(self.server.payloads,
                         [{"title": case["title"], "description": case["description"]} for case in CASES])

    def test_thresholds_and_success(self):
        process = self.run_cli(CASES[:2], "--min-category-accuracy", "0.5",
                               "--min-priority-accuracy", "1")
        self.assertEqual(process.returncode, 0, process.stderr)
        process = self.run_cli(CASES[:2], "--min-category-accuracy", "0.51")
        self.assertEqual(process.returncode, 1, process.stderr)
        process = self.run_cli(CASES[:1], "--min-priority-accuracy", "1")
        self.assertEqual(process.returncode, 0, process.stderr)
        process = self.run_cli([dict(CASES[0], expected={"category": "access", "priority": "high"})],
                               "--min-priority-accuracy", "1")
        self.assertEqual(process.returncode, 1, process.stderr)

    def test_bedrock_requires_opt_in_before_ticket_creation(self):
        self.server.classifier = "Bedrock"
        process = self.run_cli(CASES[:1])
        self.assertEqual(process.returncode, 2)
        self.assertIn("--allow-bedrock", process.stderr)
        self.assertEqual(self.server.payloads, [])
        process = self.run_cli(CASES[:1], "--allow-bedrock")
        self.assertEqual(process.returncode, 0, process.stderr)

    def test_classifier_source_must_match_health(self):
        self.server.classifier = "Bedrock"
        self.server.source_override = "demo"
        process = self.run_cli(CASES[:1], "--allow-bedrock")
        self.assertEqual(process.returncode, 1, process.stderr)
        report = json.loads(process.stdout)
        self.assertEqual(report["summary"]["invalid_classifications"], 1)
        self.assertEqual(report["summary"]["category_correct"], 0)
        self.assertEqual(report["cases"][0]["actual"]["source"], "demo")
        self.assertEqual(report["cases"][0]["status"], "invalid_classification")

    def test_invalid_dataset_does_not_send_requests(self):
        invalid = dict(CASES[0], expected={"category": [], "priority": "normal"})
        process = self.run_cli([invalid])
        self.assertEqual(process.returncode, 2)
        self.assertIn("invalid expected labels", process.stderr)
        self.assertEqual(self.server.payloads, [])


if __name__ == "__main__":
    unittest.main()
