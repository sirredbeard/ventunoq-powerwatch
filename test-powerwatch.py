#!/usr/bin/env python3
import json
import hashlib
import os
from pathlib import Path
import signal
import subprocess
import sys
import tempfile
import time
import uuid
import zipfile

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


def run(path, archive=None):
    args = [binary, "--log", str(path)]
    if archive:
        args += ["--archive", str(archive)]
    return subprocess.Popen(args, stdout=subprocess.DEVNULL,
                            stderr=subprocess.PIPE)


with tempfile.TemporaryDirectory(prefix="powerwatch-test-") as directory:
    capture = Path(directory) / "pstore"
    for _ in range(2):
        result = subprocess.run([binary, "--capture-pstore", str(capture)], capture_output=True, timeout=20)
        assert result.returncode == 0, result.stderr.decode()
    captures = list(capture.glob("*/status.json"))
    assert len(captures) == 2 and all("sources" in json.loads(p.read_text()) for p in captures)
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

        old_boot = "11111111-1111-4111-8111-111111111111"
        next_boot = "22222222-2222-4222-8222-222222222222"
        historical = [dict(record, boot_id=old_boot) for record in initial if record["kind"] != "stop"]
        last = historical[-1]
        historical.append({
            "kind": "start", "boot_id": next_boot, "wall_time": last["wall_time"],
            "uptime_seconds": 1.0,
            "data": {"previous": {"clean": False, "last_boot_id": old_boot,
                                  "last_kind": last["kind"], "last_wall_time": last["wall_time"],
                                  "truncated_bytes": 0}}
        })
        history = Path(directory) / "history.jsonl"
        history.write_text("".join(json.dumps(record) + "\n" for record in historical))
        prefix = history.read_bytes()
        archive = Path(directory) / "archive"
        monitored = run(history, archive)
        try:
            incidents = archive / "incidents.jsonl"
            verdicts = archive / "boot-verdicts.jsonl"
            wait_for(lambda: incidents.exists() and any(
                item["previous_boot_id"] == old_boot for item in records(incidents)))
            wait_for(lambda: verdicts.exists() and any(
                item["previous_boot_id"] == old_boot for item in records(verdicts)))
            wait_for(lambda: any(item["kind"] == "sample" for item in records(history)[len(historical):]))
            wait_for(lambda: any(item["kind"] == "sample" and
                     item["data"]["extended"]["latest"] is not None
                     for item in records(history)[len(historical):]), timeout=20)
            extended = next(item["data"]["extended"]["latest"]
                            for item in records(history)[len(historical):]
                            if item["kind"] == "sample" and item["data"]["extended"]["latest"] is not None)
            assert extended["hwmon"] and extended["power_supply"] and extended["regulators"]
            assert extended["firmware"]["reboot_reason_cells"]
            assert extended["observed_end_uptime_seconds"] >= extended["observed_start_uptime_seconds"]
            ntp = extended["clock"]["kernel_ntp"]
            assert 0 <= ntp["state"] <= 5 and ntp["synchronized"] == (ntp["state"] != 5)
            assert isinstance(ntp["max_error_us"], int) and isinstance(ntp["estimated_error_us"], int)
            previous_journal = subprocess.run(
                ["journalctl", "-b", "-1", "-n", "1", "-o", "json", "--no-pager"],
                capture_output=True, timeout=10)
            if previous_journal.returncode == 0 and previous_journal.stdout.strip():
                boot = str(uuid.UUID(json.loads(previous_journal.stdout)["_BOOT_ID"]))
                wait_for(lambda: (archive / "journals" / (boot + ".jsonl")).is_file(), timeout=60)
            os.kill(monitored.pid, signal.SIGSTOP)
            time.sleep(3)
            os.kill(monitored.pid, signal.SIGCONT)
            wait_for(lambda: any(item["kind"] == "gap" for item in records(history)))
            os.kill(monitored.pid, signal.SIGTERM)
            assert monitored.wait(timeout=10) == 0, monitored.stderr.read().decode()
        finally:
            if monitored.poll() is None:
                os.kill(monitored.pid, signal.SIGCONT)
                monitored.kill()
                monitored.wait()
        assert history.read_bytes().startswith(prefix)
        segments = archive / "segments"
        def mirror_bytes():
            return b"".join(part.read_bytes() for part in sorted(segments.glob("*.jsonl")))
        assert mirror_bytes() == history.read_bytes()
        incident = next(item for item in records(incidents) if item["previous_boot_id"] == old_boot)
        assert incident["samples"] >= 1 and incident["ranges"]["voltage_mv"]["min"] is not None
        verdict = next(item for item in records(verdicts) if item["previous_boot_id"] == old_boot)
        assert verdict["service_stop"] == "unclean" and verdict["boot_shutdown"] == "unknown"
        bundle = Path(directory) / "incident.zip"
        bundled = subprocess.run([binary, "--bundle", incident["id"], "--archive", str(archive),
                                  "--output", str(bundle)], capture_output=True, timeout=20)
        assert bundled.returncode == 0, bundled.stderr.decode()
        with zipfile.ZipFile(bundle) as z:
            assert json.loads(z.read("incident.json"))["id"] == incident["id"]
            sliced = [json.loads(line) for line in z.read("powerwatch-slice.jsonl").splitlines()]
            assert sliced and all(item["boot_id"] == old_boot for item in sliced)

        mirror = sorted(segments.glob("*.jsonl"))[-1]
        lines = mirror.read_bytes().splitlines(keepends=True)
        mirror.write_bytes(b"".join(lines[:-2]))
        starts = sum(item["kind"] == "start" for item in records(history))
        resumed = run(history, archive)
        try:
            wait_for(lambda: sum(item["kind"] == "start" for item in records(history)) > starts)
            os.kill(resumed.pid, signal.SIGTERM)
            assert resumed.wait(timeout=10) == 0, resumed.stderr.read().decode()
        finally:
            if resumed.poll() is None:
                os.kill(resumed.pid, signal.SIGTERM)
                assert resumed.wait(timeout=10) == 0, resumed.stderr.read().decode()
        assert mirror_bytes() == history.read_bytes()
        assert len([item for item in records(incidents) if item["previous_boot_id"] == old_boot]) == 1

        before = history.read_bytes()
        altered = mirror.read_bytes().replace(b'"kind":"sample"', b'"kind":"sAmple"', 1)
        assert altered != mirror.read_bytes()
        mirror.write_bytes(altered)
        failed = subprocess.run([binary, "--log", str(history), "--archive", str(archive)],
                                capture_output=True, timeout=20)
        assert failed.returncode != 0 and b"differs" in failed.stderr
        assert history.read_bytes() == before and mirror.read_bytes() == altered

        large = Path(directory) / "large.jsonl"
        fixture = dict(samples[0], padding="x" * 64000)
        row = (json.dumps(fixture) + "\n").encode()
        stop = (json.dumps(initial[-1]) + "\n").encode()
        with large.open("wb") as stream:
            for _ in range((68 * 1024 * 1024 // len(row)) + 1):
                stream.write(row)
            stream.write(stop)
        size = large.stat().st_size
        rolling = Path(directory) / "rolling"
        process = run(large, rolling)
        try:
            wait_for(lambda: large.stat().st_size > size, timeout=90)
            os.kill(process.pid, signal.SIGTERM)
            assert process.wait(timeout=15) == 0, process.stderr.read().decode()
        finally:
            if process.poll() is None:
                process.kill()
                process.wait()
        parts = sorted((rolling / "segments").glob("*.jsonl"))
        assert len(parts) >= 2
        def digest(paths):
            h = hashlib.sha256()
            for path in paths:
                with path.open("rb") as stream:
                    for chunk in iter(lambda: stream.read(1024 * 1024), b""):
                        h.update(chunk)
            return h.digest()
        assert digest(parts) == digest([large])
        print(f"PASS: cadence {spacing}, extended probes, recovery, history, rotated archive, gap, incident, verdict and bundle")
    finally:
        if first.poll() is None:
            first.kill()
            first.wait()
