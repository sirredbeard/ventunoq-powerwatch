#!/usr/bin/env python3
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import tempfile
import time

binary = str(Path(sys.argv[1] if len(sys.argv) > 1 else "publish/ventunoq-powerwatch").resolve())


def records(path):
    complete = path.read_bytes().split(b"\n")[:-1]
    return [json.loads(line) for line in complete]


def wait_for(predicate, timeout=12):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if predicate():
            return
        time.sleep(0.05)
    raise AssertionError("timed out")


def run(path):
    return subprocess.Popen([binary, "--log", str(path)], stdout=subprocess.DEVNULL,
                            stderr=subprocess.PIPE)


with tempfile.TemporaryDirectory(prefix="powerwatch-test-") as directory:
    path = Path(directory) / "powerwatch.jsonl"
    first = run(path)
    try:
        wait_for(lambda: path.exists() and len(records(path)) >= 4)
        busy = subprocess.run([binary, "--log", str(path)], capture_output=True, timeout=5)
        assert busy.returncode != 0, "a second writer acquired the log"
        os.kill(first.pid, signal.SIGTERM)
        assert first.wait(timeout=5) == 0, first.stderr.read().decode()
        original = path.read_bytes()
        initial = records(path)
        assert initial[0]["kind"] == "start" and initial[0]["data"]["previous"]["clean"] is None
        assert initial[-1]["kind"] == "stop"
        samples = [r for r in initial if r["kind"] == "sample"]
        assert len(samples) >= 3
        for sample in samples:
            assert sample["boot_id"] and sample["wall_time"] and sample["uptime_seconds"] > 0
            assert sample["data"]["ina232"]
            rail = sample["data"]["ina232"][0]
            assert rail["bus_voltage_mv"] and rail["current_ma"] is not None and rail["power_uw"] is not None
            assert sample["data"]["thermal"] and sample["data"]["cpufreq"]
            assert sample["data"]["meminfo"]["MemTotal"] > 0
            assert sample["data"]["ucsi"]
        spacing = [b["uptime_seconds"] - a["uptime_seconds"] for a, b in zip(samples, samples[1:])]
        assert all(0.7 <= value <= 1.3 for value in spacing), spacing

        copy = Path(directory) / "torn.jsonl"
        torn = b'{"kind":"sample","wall_time":"broken'
        copy.write_bytes(original + torn)
        second = run(copy)
        try:
            wait_for(lambda: len(records(copy)) >= len(initial) + 2)
            os.kill(second.pid, signal.SIGTERM)
            assert second.wait(timeout=5) == 0, second.stderr.read().decode()
        finally:
            if second.poll() is None:
                second.kill()
                second.wait()
        repaired = copy.read_bytes()
        assert repaired.startswith(original)
        recovered = records(copy)[len(initial)]
        previous = recovered["data"]["previous"]
        assert recovered["kind"] == "start" and previous["clean"] is False
        assert previous["last_wall_time"] == initial[-1]["wall_time"]
        assert previous["truncated_bytes"] == len(torn)

        third = run(copy)
        try:
            wait_for(lambda: len(records(copy)) >= len(initial) + 5)
            os.kill(third.pid, signal.SIGTERM)
            assert third.wait(timeout=5) == 0, third.stderr.read().decode()
        finally:
            if third.poll() is None:
                third.kill()
                third.wait()
        next_start = [r for r in records(copy) if r["kind"] == "start"][-1]
        assert next_start["data"]["previous"]["clean"] is True
        assert next_start["data"]["previous"]["truncated_bytes"] == 0

        crashed = Path(directory) / "crashed.jsonl"
        interrupted = run(crashed)
        try:
            wait_for(lambda: crashed.exists() and len(records(crashed)) >= 2)
            interrupted.kill()
            interrupted.wait()
        finally:
            if interrupted.poll() is None:
                interrupted.kill()
                interrupted.wait()
        last_good = records(crashed)[-1]
        resumed = run(crashed)
        try:
            wait_for(lambda: len([r for r in records(crashed) if r["kind"] == "start"]) == 2)
            os.kill(resumed.pid, signal.SIGTERM)
            assert resumed.wait(timeout=5) == 0, resumed.stderr.read().decode()
        finally:
            if resumed.poll() is None:
                resumed.kill()
                resumed.wait()
        after_crash = [r for r in records(crashed) if r["kind"] == "start"][-1]["data"]["previous"]
        assert after_crash["clean"] is False
        assert after_crash["last_wall_time"] == last_good["wall_time"]

        bad = Path(directory) / "bad.jsonl"
        corrupt = b'{"bad":}\n'
        bad.write_bytes(corrupt)
        failed = subprocess.run([binary, "--log", str(bad)], capture_output=True, timeout=5)
        assert failed.returncode != 0 and bad.read_bytes() == corrupt
        print(f"PASS: {len(samples)} live samples, cadence {spacing}, exclusive writer, torn copy, clean and killed restarts, invalid complete record")
    finally:
        if first.poll() is None:
            first.kill()
            first.wait()
