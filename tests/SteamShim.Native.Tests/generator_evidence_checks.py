#!/usr/bin/env python3
"""Checks that generation binds every catalog method to matching ABI history."""

import json
import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
RERUN_MESSAGE = "rerun tools/steam-tools.ps1 abi-history"


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def load_json(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def write_json(path, value):
    path.write_text(json.dumps(value, indent=2) + "\n", encoding="utf-8")


def prepare_workspace(temp):
    shutil.copytree(
        ROOT / "tools",
        temp / "tools",
        ignore=shutil.ignore_patterns("__pycache__"),
    )
    shutil.copytree(ROOT / "build/metadata", temp / "build/metadata")
    (temp / "src/SteamShim.Native/Generated").mkdir(parents=True)
    return temp


def reset_metadata(temp):
    for name in ("abi-history.json", "steam-methods.json", "abi-overrides.json"):
        shutil.copyfile(
            ROOT / "build/metadata" / name, temp / "build/metadata" / name
        )


def run_generator(temp):
    env = dict(os.environ)
    env["STEAMSHIM_GENERATION_REPORTS"] = str(temp / "artifacts/reports/generation")
    env["PYTHONDONTWRITEBYTECODE"] = "1"
    return subprocess.run(
        [sys.executable, str(temp / "tools/internal/generate.py")],
        cwd=temp,
        capture_output=True,
        text=True,
        env=env,
    )


def find_catalog_method(catalog, interface, slot):
    for method in catalog:
        if method["interface"] == interface and method["slot"] == slot:
            return method
    raise AssertionError(f"catalog method {interface}/{slot} not found")


def expect_history_error(temp, mutate, detail):
    reset_metadata(temp)
    mutate(temp)
    result = run_generator(temp)
    output = result.stdout + result.stderr
    require(
        result.returncode != 0,
        f"generation unexpectedly succeeded for {detail}: {output}",
    )
    require(
        "ABI history evidence" in output and RERUN_MESSAGE in output,
        f"error for {detail} does not point at rerunning derive: {output}",
    )


def main():
    with tempfile.TemporaryDirectory() as directory:
        temp = prepare_workspace(Path(directory))

        # The checked-in catalog and history generate cleanly, and the curated
        # override stays effective next to the derived gate.
        reset_metadata(temp)
        result = run_generator(temp)
        require(result.returncode == 0, result.stdout + result.stderr)
        gates = load_json(temp / "artifacts/reports/generation/abi-gates.json")
        ticket_gate = next(
            gate
            for gate in gates["gates"]
            if gate["interface"] == "ISteamUser023" and gate["slot"] == 13
        )
        require(
            ticket_gate["manualMinimumVersion"] == 23
            and ticket_gate["derivedMinimumVersion"] == 22
            and ticket_gate["effectiveMinimumVersion"] == 23,
            ticket_gate,
        )

        def rename_method(workspace):
            path = workspace / "build/metadata/steam-methods.json"
            catalog = load_json(path)
            find_catalog_method(catalog, "ISteamApps009", 0)["method"] = (
                "BIsSubscribedRenamed"
            )
            write_json(path, catalog)

        expect_history_error(temp, rename_method, "stale base method name")

        def change_signature(workspace):
            path = workspace / "build/metadata/steam-methods.json"
            catalog = load_json(path)
            find_catalog_method(catalog, "ISteamApps009", 0)["signature"] = (
                "bool BIsSubscribed( int nExtra )"
            )
            write_json(path, catalog)

        expect_history_error(temp, change_signature, "stale base signature")

        def flip_stable_flag(workspace):
            path = workspace / "build/metadata/abi-history.json"
            history = load_json(path)
            entry = history["catalogGates"]["ISteamApps009"]["1"]
            require(entry["abiStable"] is True, entry)
            entry["abiStable"] = False
            write_json(path, history)

        expect_history_error(temp, flip_stable_flag, "stale stable flag")

        def break_layout_coverage(workspace):
            path = workspace / "build/metadata/abi-history.json"
            history = load_json(path)
            entry = history["catalogGates"]["ISteamUGC021"]["5"]
            require(entry["layoutIncompatibleVersions"], entry)
            entry["layoutIncompatibleVersions"] = entry[
                "layoutIncompatibleVersions"
            ][:-1]
            entry["incompatibleVersions"] = entry["incompatibleVersions"][:-1]
            entry["derivedMinimumVersion"] = entry["incompatibleVersions"][-1] + 1
            write_json(path, history)

        expect_history_error(temp, break_layout_coverage, "incomplete layout changes")

        def add_stale_gate(workspace):
            path = workspace / "build/metadata/abi-history.json"
            history = load_json(path)
            history["catalogGates"]["ISteamApps009"]["999"] = dict(
                history["catalogGates"]["ISteamApps009"]["0"]
            )
            write_json(path, history)

        expect_history_error(temp, add_stale_gate, "stale history entry")

        # Curated overrides remain an independent input: changing one must
        # not require or rewrite the header-derived history.
        reset_metadata(temp)
        overrides_path = temp / "build/metadata/abi-overrides.json"
        overrides = load_json(overrides_path)
        quota = next(
            gate
            for gate in overrides["gates"]
            if gate["interface"] == "ISteamRemoteStorage016" and gate["slot"] == 20
        )
        quota["minimumVersion"] = 15
        write_json(overrides_path, overrides)
        result = run_generator(temp)
        require(result.returncode == 0, result.stdout + result.stderr)
        gates = load_json(temp / "artifacts/reports/generation/abi-gates.json")
        quota_gate = next(
            gate
            for gate in gates["gates"]
            if gate["interface"] == "ISteamRemoteStorage016" and gate["slot"] == 20
        )
        require(
            quota_gate["manualMinimumVersion"] == 15
            and quota_gate["effectiveMinimumVersion"] == 15,
            quota_gate,
        )

    print("PASS: generator binds base catalog methods to matching ABI history evidence")


if __name__ == "__main__":
    main()
