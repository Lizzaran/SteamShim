#!/usr/bin/env python3
"""Checks for persisted local SDK snapshots and their history inclusion."""

import json
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools"))

import derive_abi_history  # noqa: E402
import register_snapshot  # noqa: E402


HEADER = """#define STEAMTEST_INTERFACE_VERSION "SteamTest001"

class ISteamTest
{
public:
    virtual void Ping() = 0;
};
"""

TRACKED_HEADERS = [
    "isteamlocal.h",
    "steam_api_common.h",
    "steamclientpublic.h",
    "steamnetworkingtypes.h",
    "steamtypes.h",
]


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def write_manifest(path, snapshots):
    path.write_text(
        json.dumps(
            {
                "schema": "steamshim.sdk-sources/1",
                "repository": "https://github.com/rlabrecque/SteamworksSDK",
                "headerDirectory": "public/steam",
                "headers": TRACKED_HEADERS,
                "snapshots": snapshots,
            },
            indent=2,
        )
        + "\n",
        encoding="utf-8",
    )


def write_sdk(sdk, overrides=None):
    target = sdk / "sdk" / "public" / "steam"
    target.mkdir(parents=True, exist_ok=True)
    overrides = overrides or {}
    for name in TRACKED_HEADERS:
        content = overrides.get(name)
        if content is None:
            content = HEADER if name == "isteamlocal.h" else f"// {name}\n"
        (target / name).write_text(content, encoding="utf-8")


def expect_error(action, fragment):
    try:
        action()
    except register_snapshot.SnapshotError as error:
        require(fragment in str(error), f"expected {fragment!r} in {error!r}")
        return
    raise AssertionError(f"expected SnapshotError containing {fragment!r}")


def main():
    with tempfile.TemporaryDirectory() as directory:
        temp = Path(directory)
        manifest = temp / "sdk-sources.json"
        cache = temp / "sdk-headers"
        sdk = temp / "local-sdk"
        write_manifest(
            manifest,
            [{"label": "1.0", "commit": "0123456789abcdef0123456789abcdef01234567"}],
        )
        write_sdk(sdk)
        original_manifest = manifest.read_bytes()

        dry = register_snapshot.register_snapshot(
            sdk, "local-1", manifest, cache, dry_run=True
        )
        require(dry["dryRun"] and dry["headers"] == len(TRACKED_HEADERS), dry)
        require(manifest.read_bytes() == original_manifest, "dry run changed manifest")
        require(not cache.exists(), "dry run created cache")

        registered = register_snapshot.register_snapshot(
            sdk, "local-1", manifest, cache
        )
        require(not registered["replaced"], registered)
        data = json.loads(manifest.read_text(encoding="utf-8"))
        require(
            [entry["label"] for entry in data["snapshots"]] == ["1.0", "local-1"],
            data["snapshots"],
        )
        require(
            data["snapshots"][1] == {"label": "local-1", "local": True},
            data["snapshots"][1],
        )
        for name in TRACKED_HEADERS:
            require(
                (cache / "local-1" / name).read_bytes()
                == next(sdk.rglob(name)).read_bytes(),
                f"cached header mismatch for {name}",
            )

        write_sdk(sdk, {"isteamlocal.h": HEADER.replace("Ping", "Pong")})
        updated = register_snapshot.register_snapshot(
            sdk, "local-1", manifest, cache
        )
        require(updated["replaced"], updated)
        data = json.loads(manifest.read_text(encoding="utf-8"))
        require(
            [entry["label"] for entry in data["snapshots"]] == ["1.0", "local-1"],
            data["snapshots"],
        )
        require(
            "Pong" in (cache / "local-1" / "isteamlocal.h").read_text(encoding="utf-8"),
            "re-registration did not refresh the cached header",
        )

        expect_error(
            lambda: register_snapshot.register_snapshot(
                sdk, "1.0", manifest, cache
            ),
            "reserved by an archive snapshot",
        )
        expect_error(
            lambda: register_snapshot.register_snapshot(
                sdk, "../escape", manifest, cache
            ),
            "must use letters",
        )
        (next(sdk.rglob("steamtypes.h"))).unlink()
        before_missing = manifest.read_bytes()
        expect_error(
            lambda: register_snapshot.register_snapshot(
                sdk, "missing", manifest, cache
            ),
            "missing tracked headers",
        )
        require(manifest.read_bytes() == before_missing, "missing header changed manifest")
        require(not (cache / "missing").exists(), "missing header created cache")

        # A local manifest entry must be included by a normal derive run with
        # --download, without a commit and without a --snapshot argument.
        local_manifest = temp / "local-only.json"
        local_cache = temp / "local-cache"
        write_sdk(sdk)
        write_manifest(local_manifest, [])
        register_snapshot.register_snapshot(
            sdk, "local-only", local_manifest, local_cache
        )
        targets = temp / "struct-targets.json"
        targets.write_text(
            json.dumps({"schema": "steamshim.struct-targets/1", "targets": []}) + "\n",
            encoding="utf-8",
        )
        output = temp / "abi-history.json"
        original_catalog = derive_abi_history.steam_catalog.load_all_methods
        original_targets = derive_abi_history.STRUCT_TARGETS
        derive_abi_history.steam_catalog.load_all_methods = lambda: ([], [])
        derive_abi_history.STRUCT_TARGETS = targets
        try:
            derive_abi_history.main(
                [
                    "--manifest",
                    str(local_manifest),
                    "--cache",
                    str(local_cache),
                    "--output",
                    str(output),
                    "--download",
                ]
            )
        finally:
            derive_abi_history.steam_catalog.load_all_methods = original_catalog
            derive_abi_history.STRUCT_TARGETS = original_targets
        history = json.loads(output.read_text(encoding="utf-8"))
        require(history["sources"][0]["label"] == "local-only", history["sources"])
        require(
            history["interfaces"]["ISteamTest"]["ISteamTest001"]["evidence"]
            == ["local-only"],
            history["interfaces"],
        )

    print("PASS: persisted local SDK snapshot registration and history inclusion checks")


if __name__ == "__main__":
    main()
