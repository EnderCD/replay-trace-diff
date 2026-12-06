#!/usr/bin/env python3
import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

PROJECT = Path(__file__).resolve().parent
DLL = PROJECT / "bin/Release/net8.0/ReplayTraceDiff.dll"
COMMAND = [os.environ.get("DOTNET", "dotnet"), str(DLL)]


def frame(tick, inputs=None, state=None):
    return {"tick": tick, "inputs": inputs, "state": state or {}}


def trace(*frames):
    return "\n".join(map(json.dumps, frames)) + "\n"


class ReplayTraceDiffTests(unittest.TestCase):
    def compare(self, left, right):
        with tempfile.TemporaryDirectory() as folder:
            a, b = Path(folder) / "a.ndjson", Path(folder) / "b.ndjson"
            a.write_bytes(left.encode("utf-8") if isinstance(left, str) else left)
            b.write_bytes(right.encode("utf-8") if isinstance(right, str) else right)
            process = subprocess.run([*COMMAND, str(a), str(b)], text=True,
                                     encoding="utf-8", capture_output=True, timeout=10)
        events = [json.loads(line) for line in process.stdout.splitlines()]
        return process.returncode, events, process.stderr

    def test_empty_and_blank_logs_match(self):
        code, events, err = self.compare("", "\n \n")
        self.assertEqual((code, err), (0, ""))
        self.assertEqual(events[-1]["compared"], 0)
        self.assertTrue(events[-1]["identical"])

    def test_object_reordering_and_bom(self):
        a = '\ufeff{"tick":8,"inputs":{"x":{"a":1,"b":2},"y":[true,null]},"state":{"j":"b","i":"a"}}'
        b = '{"state":{"i":"a","j":"b"},"inputs":{"y":[true,null],"x":{"b":2,"a":1}},"tick":8}'
        code, events, _ = self.compare(a, b)
        self.assertEqual(code, 0)
        self.assertEqual(events[-1]["compared"], 1)

    def test_array_order_and_numeric_spelling_count_as_input_drift(self):
        code, events, _ = self.compare(
            trace(frame(1, [1, 2]), frame(2, 1)),
            trace(frame(1, [2, 1]), frame(2, 1.0)),
        )
        self.assertEqual(code, 1)
        self.assertEqual([e["tick"] for e in events[:-1]], [1, 2])
        self.assertEqual(events[-1]["inputDrift"], 2)
        self.assertEqual(events[-1]["stateDrift"], 0)

    def test_alignment_and_trailing_missing_ticks(self):
        code, events, _ = self.compare(
            trace(frame(0), frame(3), frame(9)), trace(frame(2), frame(3), frame(8)),
        )
        self.assertEqual(code, 1)
        self.assertEqual([(e["kind"], e["tick"]) for e in events[:-1]], [
            ("missing_candidate", 0), ("missing_baseline", 2),
            ("missing_baseline", 8), ("missing_candidate", 9),
        ])
        self.assertEqual(events[-1]["compared"], 1)
        self.assertEqual(events[-1]["missingBaseline"], 2)
        self.assertEqual(events[-1]["missingCandidate"], 2)

    def test_state_drift_sorted_and_reconverges_after_gap(self):
        a = trace(frame(0, True, {"z": "a", "m": "a"}), frame(1), frame(2, True, {"m": "a"}))
        b = trace(frame(0, False, {"m": "b", "a": "b"}), frame(2, False, {"m": "a"}))
        code, events, _ = self.compare(a, b)
        self.assertEqual(code, 1)
        self.assertEqual(events[1]["subsystems"], [
            {"subsystem": "a", "kind": "missing_baseline"},
            {"subsystem": "m", "kind": "changed"},
            {"subsystem": "z", "kind": "missing_candidate"},
        ])
        self.assertEqual(events[-2], {"kind": "state_reconverged", "tick": 2, "firstDivergentTick": 0})
        self.assertEqual(events[-1]["reconvergences"], 1)
        self.assertIsNone(events[-1]["unresolvedStateDriftFrom"])

    def test_unresolved_drift_not_cleared_by_missing_tick(self):
        code, events, _ = self.compare(trace(frame(0, state={"a": "x"}), frame(1)),
                                       trace(frame(0, state={"a": "y"})))
        self.assertEqual(code, 1)
        self.assertEqual(events[-1]["unresolvedStateDriftFrom"], 0)
        self.assertEqual(events[-1]["reconvergences"], 0)

    def test_duplicate_and_out_of_order_ticks_rejected(self):
        for other in (2, 1):
            with self.subTest(other=other):
                code, events, err = self.compare(trace(frame(2), frame(other)), trace(frame(2)))
                self.assertEqual(code, 2)
                self.assertFalse(any(e["kind"] == "summary" for e in events))
                self.assertIn("baseline line 2: ticks must be strictly increasing", err)

    def test_duplicate_keys_and_invalid_state_rejected(self):
        for raw, diagnostic in [
            ('{"tick":0,"inputs":{"a":[{"x":1,"x":2}]},"state":{}}', "duplicate object property"),
            ('{"tick":0,"inputs":{},"state":{"x":7}}', "fingerprints must be strings"),
            ('{"tick":-1,"inputs":{},"state":{}}', "tick must be a nonnegative"),
            ('{"tick":0,"state":{}}', "missing inputs"),
            (r'{"tick":0,"inputs":"\uD800","state":{}}', "invalid JSON string encoding"),
            ('not-json', "invalid JSON"),
            (b'\xff', "invalid UTF-8"),
        ]:
            with self.subTest(raw=raw):
                code, events, err = self.compare("", raw)
                self.assertEqual((code, events), (2, []))
                self.assertIn(diagnostic, err)

    def test_output_is_deterministic_and_private(self):
        a = trace(frame(1, ["secret input"], {"world": "secret fingerprint"}))
        b = trace(frame(1, [], {"world": "replacement"}))
        first = self.compare(a, b)
        self.assertEqual(first, self.compare(a, b))
        self.assertNotIn("secret", json.dumps(first[1]))
        self.assertNotIn("replacement", json.dumps(first[1]))

    def test_missing_file_and_usage_return_two(self):
        for args in ([], ["no-such-a.ndjson", "no-such-b.ndjson"]):
            result = subprocess.run([*COMMAND, *args], capture_output=True, timeout=10)
            self.assertEqual(result.returncode, 2)
            self.assertEqual(result.stdout, b"")
            self.assertTrue(result.stderr)


if __name__ == "__main__":
    unittest.main(verbosity=2)
