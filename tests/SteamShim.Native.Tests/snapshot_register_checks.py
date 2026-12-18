#!/usr/bin/env python3
"""Checks for persisted local SDK snapshots and their history inclusion."""

import contextlib
import io
import json
import sys
import tempfile
import urllib.error
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools/internal"))

import derive_abi_history  # noqa: E402
import import_catalog  # noqa: E402
import register_snapshot  # noqa: E402
import steam_catalog  # noqa: E402
import steam_sdk  # noqa: E402
import steam_sources  # noqa: E402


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


def expect_source_error(action, fragment):
    try:
        action()
    except steam_sources.SourceError as error:
        require(fragment in str(error), f"expected {fragment!r} in {error!r}")
        return
    raise AssertionError(f"expected SourceError containing {fragment!r}")


class FakeResponse:
    def __init__(self, body):
        self.body = body

    def __enter__(self):
        return self

    def __exit__(self, *arguments):
        return False

    def read(self):
        return self.body


def write_archive_manifest(path, snapshots, headers=None):
    data = {
        "schema": "steamshim.sdk-sources/1",
        "repository": "https://github.com/rlabrecque/SteamworksSDK",
        "headerDirectory": "public/steam",
        "headers": headers if headers is not None else TRACKED_HEADERS,
        "snapshots": snapshots,
    }
    path.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8")
    return data


def test_new_header_flow(temp):
    root = temp / "new-header"
    manifest = root / "sdk-sources.json"
    base_manifest = root / "base-sdk-sources.json"
    cache = root / "cache"
    sdk = root / "sdk"
    imported = root / "imported-methods.json"
    history_output = root / "abi-history.json"
    targets = root / "struct-targets.json"
    root.mkdir(parents=True)
    write_manifest(manifest, [])
    base_manifest.write_bytes(manifest.read_bytes())
    write_sdk(sdk)
    header_directory = sdk / "sdk" / "public" / "steam"
    new_header = header_directory / "isteamnewthing.h"
    new_header_text = """#define STEAMNEWTHING_INTERFACE_VERSION "SteamNewThing001"

class ISteamNewThing
{
public:
    virtual void Fresh() = 0;
};
"""
    new_header.write_text(new_header_text, encoding="utf-8")
    targets.write_text(
        json.dumps({"schema": "steamshim.struct-targets/1", "targets": []}) + "\n",
        encoding="utf-8",
    )

    summary = register_snapshot.register_snapshot(
        sdk, "new-family", manifest, cache
    )
    require(summary["headers"] == len(TRACKED_HEADERS) + 1, summary)
    data = json.loads(manifest.read_text(encoding="utf-8"))
    require(
        data["headers"]
        == sorted(set(TRACKED_HEADERS) | {"isteamnewthing.h"}),
        data["headers"],
    )
    entry = data["snapshots"][0]
    require(
        entry["headers"]
        == sorted(set(TRACKED_HEADERS) | {"isteamnewthing.h"}),
        entry,
    )
    require(
        entry["files"]["isteamnewthing.h"]
        == steam_sdk.header_digest(new_header_text),
        entry["files"],
    )
    require(
        (cache / "new-family" / "isteamnewthing.h").read_text(encoding="utf-8")
        == new_header_text,
        "new header was not cached",
    )

    with contextlib.redirect_stdout(io.StringIO()):
        import_catalog.main(
            [
                "--sdk",
                str(header_directory),
                "--label",
                "new-family",
                "--output",
                str(imported),
                "--include-new-families",
            ]
        )
    imported_document = steam_catalog.load_imported_document(imported)
    require(
        "ISteamNewThing001" in imported_document["interfaces"],
        imported_document["interfaces"].keys(),
    )
    new_methods = imported_document["interfaces"]["ISteamNewThing001"]["methods"]
    require(
        len(new_methods) == 1
        and new_methods[0]["method"] == "Fresh"
        and new_methods[0]["signature"] == "void Fresh()"
        and new_methods[0]["slot"] == 0,
        new_methods,
    )

    original_catalog = steam_catalog.load_all_methods
    original_targets = derive_abi_history.STRUCT_TARGETS
    base_methods, _ = steam_catalog.load_base_methods()
    flattened = steam_catalog.flatten_imported(imported_document)
    try:
        steam_catalog.load_all_methods = lambda: (base_methods + flattened, [])
        derive_abi_history.STRUCT_TARGETS = targets
        with contextlib.redirect_stdout(io.StringIO()):
            derive_abi_history.main(
                [
                    "--manifest",
                    str(manifest),
                    "--cache",
                    str(cache),
                    "--output",
                    str(history_output),
                    "--download",
                ]
            )
        history = json.loads(history_output.read_text(encoding="utf-8"))
        require(
            "isteamnewthing.h" in history["sources"][0]["headers"],
            history["sources"][0]["headers"],
        )
        require(
            "ISteamNewThing" in history["interfaces"]
            and "ISteamNewThing001" in history["interfaces"]["ISteamNewThing"],
            history["interfaces"].keys(),
        )
        gate = history["catalogGates"]["ISteamNewThing001"]["0"]
        require(
            gate["method"] == "Fresh"
            and gate["signature"] == "void Fresh()",
            gate,
        )

        steam_catalog.load_all_methods = lambda: ([], [])
        snapshot_manifest = base_manifest
        adhoc_output = root / "snapshot-history.json"
        with contextlib.redirect_stdout(io.StringIO()):
            derive_abi_history.main(
                [
                    "--manifest",
                    str(snapshot_manifest),
                    "--output",
                    str(adhoc_output),
                    "--snapshot",
                    f"adhoc={header_directory}",
                ]
            )
        adhoc_history = json.loads(adhoc_output.read_text(encoding="utf-8"))
        require(
            "isteamnewthing.h" in adhoc_history["sources"][0]["headers"]
            and "ISteamNewThing001"
            in adhoc_history["interfaces"]["ISteamNewThing"],
            adhoc_history["sources"],
        )

        headers_root = root / "headers-root"
        archive_directory = headers_root / "1.0"
        archive_directory.mkdir(parents=True)
        for path in header_directory.glob("*.h"):
            (archive_directory / path.name).write_bytes(path.read_bytes())
        root_output = root / "root-history.json"
        with contextlib.redirect_stdout(io.StringIO()):
            derive_abi_history.main(
                [
                    "--manifest",
                    str(snapshot_manifest),
                    "--output",
                    str(root_output),
                    "--headers-root",
                    str(headers_root),
                ]
            )
        root_history = json.loads(root_output.read_text(encoding="utf-8"))
        require(
            "isteamnewthing.h" in root_history["sources"][0]["headers"]
            and "ISteamNewThing001"
            in root_history["interfaces"]["ISteamNewThing"],
            root_history["sources"],
        )
    finally:
        steam_catalog.load_all_methods = original_catalog
        derive_abi_history.STRUCT_TARGETS = original_targets


def test_cache_integrity_and_downloads(temp):
    root = temp / "cache-integrity"
    root.mkdir(parents=True)
    header_text = """#define STEAMTEST_INTERFACE_VERSION "SteamTest001"

class ISteamTest
{
public:
    virtual void Ping() = 0;
};
"""
    digest = steam_sdk.header_digest(header_text)
    manifest_path = root / "sdk-sources.json"
    cache = root / "cache"
    snapshot = {
        "label": "archive",
        "commit": "a" * 40,
        "headers": ["isteamtest.h"],
        "files": {"isteamtest.h": digest},
    }
    manifest = write_archive_manifest(
        manifest_path, [snapshot], headers=["isteamtest.h"]
    )
    label_directory = cache / "archive"
    label_directory.mkdir(parents=True)
    (label_directory / "isteamtest.h").write_text(header_text, encoding="utf-8")
    steam_sources.write_snapshot_metadata(
        label_directory,
        steam_sources.build_snapshot_metadata(
            "archive", "a" * 40, False, {"isteamtest.h": digest}
        ),
    )
    require(
        steam_sources.verify_cached_snapshot(
            "archive", label_directory, manifest, snapshot
        )
        == ["isteamtest.h"],
        "verified cache returned wrong header set",
    )

    (label_directory / "isteamtest.h").write_text(
        header_text.replace("Ping", "Pong"), encoding="utf-8"
    )
    expect_source_error(
        lambda: steam_sources.verify_cached_snapshot(
            "archive", label_directory, manifest, snapshot
        ),
        "failed integrity verification",
    )
    (label_directory / "isteamtest.h").write_text(header_text, encoding="utf-8")

    changed_commit = json.loads(json.dumps(manifest))
    changed_commit["snapshots"][0]["commit"] = "b" * 40
    expect_source_error(
        lambda: steam_sources.verify_cached_snapshot(
            "archive",
            label_directory,
            changed_commit,
            changed_commit["snapshots"][0],
        ),
        "provenance does not match",
    )

    missing_header = root / "missing-header"
    missing_header.mkdir()
    expect_source_error(
        lambda: steam_sources.verify_cached_snapshot(
            "archive", missing_header, manifest, snapshot
        ),
        "missing",
    )
    no_hashes = {"label": "archive", "commit": "a" * 40, "headers": ["isteamtest.h"]}
    no_metadata = root / "no-metadata"
    no_metadata.mkdir()
    (no_metadata / "isteamtest.h").write_text(header_text, encoding="utf-8")
    expect_source_error(
        lambda: steam_sources.verify_cached_snapshot(
            "archive",
            no_metadata,
            {"headers": ["isteamtest.h"], "snapshots": [no_hashes]},
            no_hashes,
        ),
        "no matching provenance",
    )

    duplicate = root / "duplicate"
    (duplicate / "nested").mkdir(parents=True)
    (duplicate / "isteamtest.h").write_text(header_text, encoding="utf-8")
    (duplicate / "nested" / "isteamtest.h").write_text(
        header_text.replace("Ping", "Pong"), encoding="utf-8"
    )
    try:
        steam_sdk.parse_headers("duplicate", duplicate, ["isteamtest.h"], [])
    except ValueError as error:
        require("multiple different copies" in str(error), str(error))
    else:
        raise AssertionError("duplicate differing headers were not rejected")
    try:
        steam_sdk.parse_headers(
            "missing", label_directory, ["isteamtest.h", "isteamother.h"], []
        )
    except ValueError as error:
        require("required header isteamother.h is missing" in str(error), str(error))
    else:
        raise AssertionError("a missing required header was not rejected")

    download_manifest_path = root / "download-sources.json"
    download_snapshot = {
        "label": "download",
        "commit": "c" * 40,
        "headers": ["isteamtest.h"],
        "files": {"isteamtest.h": digest},
    }
    download_manifest = write_archive_manifest(
        download_manifest_path,
        [download_snapshot],
        headers=["isteamtest.h"],
    )
    download_cache = root / "download-cache"
    warnings = []
    with mock.patch.object(
        derive_abi_history.urllib.request,
        "urlopen",
        return_value=FakeResponse(b"not a header"),
    ):
        expect_source_error(
            lambda: derive_abi_history.download_headers(
                download_manifest, download_cache, warnings
            ),
            "failed integrity verification",
        )
    require(
        not (download_cache / "download" / "isteamtest.h").exists(),
        "failed download wrote a header",
    )

    def missing_at_source(url, timeout=60):
        raise urllib.error.HTTPError(url, 404, "Not Found", {}, None)

    with mock.patch.object(
        derive_abi_history.urllib.request,
        "urlopen",
        side_effect=missing_at_source,
    ):
        expect_source_error(
            lambda: derive_abi_history.download_headers(
                download_manifest, download_cache, warnings
            ),
            "not present at source commit",
        )
    require(
        not (download_cache / "download" / "isteamtest.h").exists(),
        "a missing source header created a cache file",
    )

    with mock.patch.object(
        derive_abi_history.urllib.request,
        "urlopen",
        return_value=FakeResponse(header_text.encode("utf-8")),
    ):
        derive_abi_history.download_headers(
            download_manifest, download_cache, warnings
        )
    downloaded = download_cache / "download" / "isteamtest.h"
    require(
        downloaded.read_text(encoding="utf-8") == header_text,
        "downloaded header content mismatch",
    )
    require(
        steam_sources.load_snapshot_metadata(download_cache / "download")
        == steam_sources.build_snapshot_metadata(
            "download", "c" * 40, False, {"isteamtest.h": digest}
        ),
        "download metadata mismatch",
    )
    downloaded.write_text("truncated", encoding="utf-8")
    with mock.patch.object(
        derive_abi_history.urllib.request,
        "urlopen",
        return_value=FakeResponse(header_text.encode("utf-8")),
    ):
        derive_abi_history.download_headers(
            download_manifest, download_cache, warnings
        )
    require(
        downloaded.read_text(encoding="utf-8") == header_text,
        "corrupted cache header was not replaced",
    )

    new_commit_manifest = json.loads(json.dumps(download_manifest))
    new_commit_manifest["snapshots"][0]["commit"] = "d" * 40
    with mock.patch.object(
        derive_abi_history.urllib.request,
        "urlopen",
        return_value=FakeResponse(header_text.encode("utf-8")),
    ) as urlopen:
        derive_abi_history.download_headers(
            new_commit_manifest, download_cache, warnings
        )
        require(
            urlopen.call_count == 1,
            "changed commit reused the old cache without refetching",
        )
    require(
        steam_sources.load_snapshot_metadata(download_cache / "download")[
            "commit"
        ]
        == "d" * 40,
        "changed commit did not refresh cache provenance",
    )
    download_manifest_path.write_text(
        json.dumps(new_commit_manifest, indent=2) + "\n", encoding="utf-8"
    )

    atomic_target = root / "atomic.txt"
    with mock.patch.object(
        steam_sources.os, "replace", side_effect=OSError("simulated replace failure")
    ):
        try:
            steam_sources.atomic_write_bytes(atomic_target, b"value")
        except OSError as error:
            require("simulated" in str(error), str(error))
        else:
            raise AssertionError("atomic replacement failure was not reported")
    require(not atomic_target.exists(), "failed atomic write created its target")
    require(
        not list(root.glob(".atomic.txt.*")),
        "failed atomic write left a temporary file",
    )

    verify_output = root / "verify-only.json"
    with contextlib.redirect_stdout(io.StringIO()):
        derive_abi_history.main(
            [
                "--manifest",
                str(download_manifest_path),
                "--cache",
                str(download_cache),
                "--output",
                str(verify_output),
                "--download-only",
            ]
        )
    require(not verify_output.exists(), "--download-only wrote history output")


def test_register_rollback(temp):
    root = temp / "rollback"
    root.mkdir(parents=True)
    manifest = root / "sdk-sources.json"
    cache = root / "cache"
    sdk = root / "sdk"
    write_manifest(manifest, [])
    write_sdk(sdk)
    register_snapshot.register_snapshot(sdk, "rollback", manifest, cache)
    old_manifest = manifest.read_bytes()
    old_header = (cache / "rollback" / "isteamlocal.h").read_bytes()
    local_header = next(sdk.rglob("isteamlocal.h"))
    local_header.write_text(HEADER.replace("Ping", "Pong"), encoding="utf-8")

    with mock.patch.object(
        Path, "write_bytes", side_effect=OSError("simulated staging failure")
    ):
        expect_error(
            lambda: register_snapshot.register_snapshot(
                sdk, "rollback", manifest, cache
            ),
            "could not register snapshot",
        )
    require(
        manifest.read_bytes() == old_manifest,
        "staging failure changed the manifest",
    )
    require(
        (cache / "rollback" / "isteamlocal.h").read_bytes() == old_header,
        "staging failure changed the old cache",
    )
    require(
        sorted(path.name for path in cache.iterdir()) == ["rollback"],
        "staging failure left temporary cache directories",
    )

    def fail_manifest(path, data):
        raise OSError("simulated manifest failure")

    with mock.patch.object(
        steam_sources, "atomic_write_bytes", side_effect=fail_manifest
    ):
        expect_error(
            lambda: register_snapshot.register_snapshot(
                sdk, "rollback", manifest, cache
            ),
            "could not register snapshot",
        )
    require(
        manifest.read_bytes() == old_manifest,
        "manifest failure changed the manifest",
    )
    require(
        (cache / "rollback" / "isteamlocal.h").read_bytes() == old_header,
        "manifest failure did not restore the old cache",
    )
    require(
        sorted(path.name for path in cache.iterdir()) == ["rollback"],
        "manifest failure left temporary cache directories",
    )
    updated = register_snapshot.register_snapshot(
        sdk, "rollback", manifest, cache
    )
    require(updated["replaced"], updated)
    require(
        "Pong" in (cache / "rollback" / "isteamlocal.h").read_text(encoding="utf-8"),
        "replacement after failure did not update the cache",
    )


def main():
    with tempfile.TemporaryDirectory() as directory:
        temp = Path(directory)
        test_new_header_flow(temp)
        test_cache_integrity_and_downloads(temp)
        test_register_rollback(temp)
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
        local_entry = data["snapshots"][1]
        require(
            local_entry["label"] == "local-1"
            and local_entry["local"] is True
            and local_entry["headers"] == sorted(TRACKED_HEADERS)
            and sorted(local_entry["files"]) == sorted(TRACKED_HEADERS),
            local_entry,
        )
        require(
            data["headers"] == sorted(TRACKED_HEADERS),
            data["headers"],
        )
        require(
            steam_sources.load_snapshot_metadata(cache / "local-1")
            == steam_sources.build_snapshot_metadata(
                "local-1", None, True, local_entry["files"]
            ),
            "registered snapshot cache metadata mismatch",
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
        local_entry = data["snapshots"][1]
        require(
            local_entry["files"]["isteamlocal.h"]
            == steam_sdk.header_digest(
                (cache / "local-1" / "isteamlocal.h").read_bytes()
            ),
            "re-registration did not refresh the recorded header hash",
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
