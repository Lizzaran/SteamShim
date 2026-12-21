#!/usr/bin/env python3
"""Checks for persisted local SDK snapshots and their history inclusion."""

import contextlib
import io
import json
import shutil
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


def expect_cli_error(action, fragment):
    try:
        with contextlib.redirect_stderr(io.StringIO()) as captured:
            action()
    except SystemExit as error:
        require(error.code == 2, f"expected exit code 2, got {error.code}")
        text = captured.getvalue()
        require(fragment in text, f"expected {fragment!r} in {text!r}")
        return
    raise AssertionError(f"expected a command-line error containing {fragment!r}")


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


def write_history(
    path, sources, schema="steamshim.abi-history/2", struct_evidence=None
):
    if struct_evidence is None:
        struct_evidence = {"tracked": [], "manualTargets": []}
    path.write_text(
        json.dumps(
            {
                "schema": schema,
                "sources": sources,
                "structEvidence": struct_evidence,
            },
            indent=2,
        )
        + "\n",
        encoding="utf-8",
    )


def interface_header(class_name, version, method):
    return (
        f'#define {class_name[1:].upper()}_INTERFACE_VERSION "{version}"\n\n'
        f"class {class_name}\n{{\npublic:\n"
        f"    virtual void {method}() = 0;\n}};\n"
    )


def write_empty_targets(path):
    path.write_text(
        json.dumps({"schema": "steamshim.struct-targets/1", "targets": []}) + "\n",
        encoding="utf-8",
    )


def run_history(
    manifest,
    output,
    targets,
    extra_arguments=(),
    cache=None,
    catalog_methods=(),
):
    """Run the history tool with catalog involvement stubbed out."""
    original_catalog = derive_abi_history.steam_catalog.load_all_methods
    original_targets = derive_abi_history.STRUCT_TARGETS
    catalog = list(catalog_methods)
    derive_abi_history.steam_catalog.load_all_methods = lambda: (list(catalog), [])
    derive_abi_history.STRUCT_TARGETS = targets
    arguments = ["--manifest", str(manifest), "--output", str(output)]
    if cache is not None:
        arguments += ["--cache", str(cache)]
    arguments += list(extra_arguments)
    try:
        with contextlib.redirect_stdout(io.StringIO()) as captured:
            derive_abi_history.main(arguments)
        return captured.getvalue()
    finally:
        derive_abi_history.steam_catalog.load_all_methods = original_catalog
        derive_abi_history.STRUCT_TARGETS = original_targets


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
        data["headers"] == TRACKED_HEADERS,
        "registration must not extend the manifest-level baseline headers",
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
                    "--allow-unregistered-sources",
                ]
            )
        adhoc_history = json.loads(adhoc_output.read_text(encoding="utf-8"))
        adhoc_source = adhoc_history["sources"][0]
        require(
            "isteamnewthing.h" in adhoc_source["headers"]
            and "ISteamNewThing001"
            in adhoc_history["interfaces"]["ISteamNewThing"],
            adhoc_history["sources"],
        )
        require(
            adhoc_source.get("local") is True
            and adhoc_source.get("oneOff") is True
            and adhoc_source.get("fingerprint")
            == steam_sources.one_off_source_fingerprint(
                "adhoc", adhoc_source["headers"]
            ),
            adhoc_source,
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
                    "--allow-unregistered-sources",
                ]
            )
        root_history = json.loads(root_output.read_text(encoding="utf-8"))
        root_source = root_history["sources"][0]
        require(
            "isteamnewthing.h" in root_source["headers"]
            and "ISteamNewThing001"
            in root_history["interfaces"]["ISteamNewThing"],
            root_history["sources"],
        )
        require(
            root_source.get("local") is True
            and root_source.get("oneOff") is True
            and root_source.get("fingerprint")
            == steam_sources.one_off_source_fingerprint(
                "1.0", root_source["headers"]
            ),
            root_source,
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

    targets = root / "struct-targets.json"
    write_empty_targets(targets)
    verify_history = root / "verify-history.json"
    write_history(
        verify_history,
        [
            {
                "label": "download",
                "commit": "d" * 40,
                "headers": {"isteamtest.h": digest},
            }
        ],
    )
    verify_history_before = verify_history.read_bytes()
    run_history(
        download_manifest_path,
        verify_history,
        targets,
        ["--download-only"],
        download_cache,
    )
    require(
        verify_history.read_bytes() == verify_history_before,
        "--download-only rewrote history output",
    )


def test_snapshot_header_inventories(temp):
    root = temp / "header-inventories"
    root.mkdir(parents=True)
    manifest = root / "sdk-sources.json"
    cache = root / "cache"
    targets = root / "struct-targets.json"
    write_empty_targets(targets)
    write_manifest(manifest, [])

    sdk_one = root / "sdk-one"
    write_sdk(sdk_one)
    (sdk_one / "sdk/public/steam/isteamfirstnew.h").write_text(
        interface_header("ISteamFirstNew", "SteamFirstNew001", "One"),
        encoding="utf-8",
    )
    first = register_snapshot.register_snapshot(sdk_one, "local-one", manifest, cache)
    require(first["headers"] == len(TRACKED_HEADERS) + 1, first)
    data = json.loads(manifest.read_text(encoding="utf-8"))
    require(data["headers"] == TRACKED_HEADERS, data["headers"])

    # A second local SDK may contain a different set of new headers. The
    # registration of the first snapshot must not have made its new header a
    # manifest-level requirement.
    sdk_two = root / "sdk-two"
    write_sdk(sdk_two)
    (sdk_two / "sdk/public/steam/isteamsecondnew.h").write_text(
        interface_header("ISteamSecondNew", "SteamSecondNew001", "Two"),
        encoding="utf-8",
    )
    second = register_snapshot.register_snapshot(sdk_two, "local-two", manifest, cache)
    require(second["headers"] == len(TRACKED_HEADERS) + 1, second)
    data = json.loads(manifest.read_text(encoding="utf-8"))
    require(data["headers"] == TRACKED_HEADERS, data["headers"])
    entries = {entry["label"]: entry for entry in data["snapshots"]}
    require(
        entries["local-one"]["headers"]
        == sorted(set(TRACKED_HEADERS) | {"isteamfirstnew.h"}),
        entries["local-one"],
    )
    require(
        entries["local-two"]["headers"]
        == sorted(set(TRACKED_HEADERS) | {"isteamsecondnew.h"}),
        entries["local-two"],
    )

    history_output = root / "history.json"
    run_history(
        manifest,
        history_output,
        targets,
        extra_arguments=["--download"],
        cache=cache,
    )
    history = json.loads(history_output.read_text(encoding="utf-8"))
    sources = {
        source["label"]: sorted(source["headers"])
        for source in history["sources"]
    }
    require(
        sources["local-one"] == entries["local-one"]["headers"],
        sources,
    )
    require(
        sources["local-two"] == entries["local-two"]["headers"],
        sources,
    )
    require(
        "ISteamFirstNew" in history["interfaces"]
        and "ISteamSecondNew" in history["interfaces"],
        history["interfaces"].keys(),
    )

    # A one-off --snapshot may contain only the headers it needs; baseline
    # headers absent from that directory are not required.
    partial_manifest = root / "partial-sources.json"
    write_manifest(partial_manifest, [])
    partial_sdk = root / "partial-sdk"
    partial_directory = partial_sdk / "public" / "steam"
    partial_directory.mkdir(parents=True)
    (partial_directory / "isteamlocal.h").write_text(HEADER, encoding="utf-8")
    (partial_directory / "isteampartial.h").write_text(
        interface_header("ISteamPartial", "SteamPartial001", "Partial"),
        encoding="utf-8",
    )
    partial_history = root / "partial-history.json"
    run_history(
        partial_manifest,
        partial_history,
        targets,
        extra_arguments=[
            "--snapshot",
            f"partial={partial_sdk}",
            "--allow-unregistered-sources",
        ],
    )
    partial = json.loads(partial_history.read_text(encoding="utf-8"))
    require(
        sorted(partial["sources"][0]["headers"])
        == ["isteamlocal.h", "isteampartial.h"],
        partial["sources"],
    )
    require(
        "ISteamTest" in partial["interfaces"]
        and "ISteamPartial" in partial["interfaces"],
        partial["interfaces"].keys(),
    )

    # A persisted partial snapshot uses the same per-snapshot header set while
    # leaving the manifest baseline unchanged.
    partial_register_manifest = root / "partial-register-sources.json"
    write_manifest(partial_register_manifest, [])
    partial_register_sdk = root / "partial-register-sdk"
    partial_register_directory = partial_register_sdk / "public" / "steam"
    partial_register_directory.mkdir(parents=True)
    (partial_register_directory / "isteamlocal.h").write_text(
        HEADER, encoding="utf-8"
    )
    (partial_register_directory / "isteampartialtwo.h").write_text(
        interface_header("ISteamPartialTwo", "SteamPartialTwo001", "Two"),
        encoding="utf-8",
    )
    partial_cache = root / "partial-cache"
    partial_summary = register_snapshot.register_snapshot(
        partial_register_sdk,
        "partial-local",
        partial_register_manifest,
        partial_cache,
        partial=True,
    )
    require(
        partial_summary["headers"] == 2 and partial_summary["partial"],
        partial_summary,
    )
    partial_data = json.loads(
        partial_register_manifest.read_text(encoding="utf-8")
    )
    require(partial_data["headers"] == TRACKED_HEADERS, partial_data["headers"])
    require(
        partial_data["snapshots"][0]["headers"]
        == ["isteamlocal.h", "isteampartialtwo.h"],
        partial_data["snapshots"],
    )
    expect_error(
        lambda: register_snapshot.register_snapshot(
            partial_register_sdk,
            "full-local",
            partial_register_manifest,
            partial_cache,
        ),
        "missing tracked headers",
    )
    require(
        not (partial_cache / "full-local").exists(),
        "a rejected full snapshot created a cache directory",
    )

    # Historical releases contribute only the tracked baseline headers. Extra
    # optional interface families stay out of that snapshot's evidence scope.
    baseline_manifest = root / "baseline-only-sources.json"
    write_manifest(baseline_manifest, [])
    baseline_sdk = root / "baseline-only-sdk"
    baseline_directory = baseline_sdk / "public" / "steam"
    baseline_directory.mkdir(parents=True)
    (baseline_directory / "isteamlocal.h").write_text(HEADER, encoding="utf-8")
    (baseline_directory / "isteamextra.h").write_text(
        interface_header("ISteamExtra", "SteamExtra001", "Extra"), encoding="utf-8"
    )
    baseline_cache = root / "baseline-only-cache"
    baseline_summary = register_snapshot.register_snapshot(
        baseline_sdk,
        "baseline-local",
        baseline_manifest,
        baseline_cache,
        partial=True,
        baseline_only=True,
    )
    baseline_data = json.loads(baseline_manifest.read_text(encoding="utf-8"))
    require(
        baseline_summary["headers"] == 1
        and baseline_data["snapshots"][0]["headers"] == ["isteamlocal.h"]
        and not (baseline_cache / "baseline-local" / "isteamextra.h").exists(),
        (baseline_summary, baseline_data["snapshots"]),
    )
    expect_error(
        lambda: register_snapshot.register_snapshot(
            baseline_sdk,
            "baseline-without-partial",
            baseline_manifest,
            baseline_cache,
            baseline_only=True,
        ),
        "baseline_only requires partial",
    )


def test_rehydrate_existing_snapshot(temp):
    root = temp / "rehydrate-existing"
    root.mkdir(parents=True)
    manifest = root / "sdk-sources.json"
    cache = root / "cache"
    sdk = root / "sdk"
    write_manifest(manifest, [])
    write_sdk(sdk)
    label = "local-rehydrate"
    first = register_snapshot.register_snapshot(
        sdk,
        label,
        manifest,
        cache,
        partial=True,
        baseline_only=True,
    )
    require(not first["replaced"], first)
    entry = json.loads(manifest.read_text(encoding="utf-8"))["snapshots"][0]
    cache_directory = cache / label
    shutil.rmtree(cache_directory)

    restored = register_snapshot.register_snapshot(
        sdk,
        label,
        manifest,
        cache,
        partial=True,
        baseline_only=True,
        require_existing_match=True,
    )
    require(
        restored["replaced"]
        and restored["headers"] == len(entry["headers"])
        and (cache_directory / "isteamlocal.h").is_file()
        and json.loads(manifest.read_text(encoding="utf-8"))["snapshots"][0] == entry,
        (restored, entry),
    )

    # Rehydration must not invent a new snapshot.
    other_sdk = root / "other-sdk"
    write_sdk(other_sdk)
    expect_error(
        lambda: register_snapshot.register_snapshot(
            other_sdk,
            "missing-local",
            manifest,
            cache,
            partial=True,
            baseline_only=True,
            require_existing_match=True,
        ),
        "not registered",
    )
    require(not (cache / "missing-local").exists(), "rehydration created a new cache")

    # Extracted headers that no longer match the reviewed manifest must not
    # replace that evidence.
    local_header = sdk / "sdk" / "public" / "steam" / "isteamlocal.h"
    original_header = local_header.read_text(encoding="utf-8")
    shutil.rmtree(cache_directory)
    manifest_before = manifest.read_bytes()
    local_header.write_text(original_header.replace("Ping", "Pong"), encoding="utf-8")
    expect_error(
        lambda: register_snapshot.register_snapshot(
            sdk,
            label,
            manifest,
            cache,
            partial=True,
            baseline_only=True,
            require_existing_match=True,
        ),
        "does not match the supplied SDK",
    )
    require(
        manifest.read_bytes() == manifest_before and not cache_directory.exists(),
        "a rejected rehydration changed the manifest or created a cache",
    )

    local_header.write_text(original_header, encoding="utf-8")
    final = register_snapshot.register_snapshot(
        sdk,
        label,
        manifest,
        cache,
        partial=True,
        baseline_only=True,
        require_existing_match=True,
    )
    require(final["replaced"] and cache_directory.is_dir(), final)


def test_invalid_discovered_headers(temp):
    root = temp / "invalid-headers"
    root.mkdir(parents=True)
    manifest = root / "sdk-sources.json"
    cache = root / "cache"
    write_manifest(manifest, [])
    sdk = root / "sdk"
    write_sdk(sdk)
    header_directory = sdk / "sdk" / "public" / "steam"
    manifest_before = manifest.read_bytes()

    for invalid_name in ("isteamuser copy.h", "isteam..h"):
        stray = header_directory / invalid_name
        stray.write_text("// stray header\n", encoding="utf-8")
        expect_error(
            lambda: register_snapshot.register_snapshot(
                sdk, "invalid", manifest, cache
            ),
            "invalid header name",
        )
        expect_error(
            lambda: register_snapshot.register_snapshot(
                sdk, "invalid", manifest, cache, dry_run=True
            ),
            "invalid header name",
        )
        require(
            manifest.read_bytes() == manifest_before,
            "invalid discovered header changed the manifest",
        )
        require(
            not (cache / "invalid").exists(),
            "invalid discovered header created a cache directory",
        )
        stray.unlink()

    snapshot_manifest = root / "snapshot-sources.json"
    write_manifest(snapshot_manifest, [])
    partial_sdk = root / "snapshot-sdk"
    partial_directory = partial_sdk / "public" / "steam"
    partial_directory.mkdir(parents=True)
    (partial_directory / "isteamlocal.h").write_text(HEADER, encoding="utf-8")
    (partial_directory / "isteamuser copy.h").write_text(
        "// stray header\n", encoding="utf-8"
    )
    expect_source_error(
        lambda: derive_abi_history.main(
            [
                "--manifest",
                str(snapshot_manifest),
                "--output",
                str(root / "snapshot-history.json"),
                "--snapshot",
                f"adhoc={partial_sdk}",
                "--allow-unregistered-sources",
            ]
        ),
        "invalid header name",
    )
    require(
        not (root / "snapshot-history.json").exists(),
        "invalid --snapshot header wrote history output",
    )

    headers_root = root / "headers-root"
    archive_directory = headers_root / "1.0"
    archive_directory.mkdir(parents=True)
    (archive_directory / "isteamlocal.h").write_text(HEADER, encoding="utf-8")
    (archive_directory / "isteam..h").write_text(
        "// stray header\n", encoding="utf-8"
    )
    expect_source_error(
        lambda: derive_abi_history.main(
            [
                "--manifest",
                str(snapshot_manifest),
                "--output",
                str(root / "root-history.json"),
                "--headers-root",
                str(headers_root),
                "--allow-unregistered-sources",
            ]
        ),
        "invalid header name",
    )
    require(
        not (root / "root-history.json").exists(),
        "invalid --headers-root header wrote history output",
    )

    archive_entry = {
        "label": "archive",
        "commit": "a" * 40,
        "headers": ["isteamtest.h"],
        "files": {"isteamtest.h": steam_sdk.header_digest(HEADER)},
    }
    invalid_cache = root / "invalid-cache" / "archive"
    invalid_cache.mkdir(parents=True)
    (invalid_cache / "isteamtest.h").write_text(HEADER, encoding="utf-8")
    (invalid_cache / "isteam..h").write_text(
        "// stray header\n", encoding="utf-8"
    )
    expect_source_error(
        lambda: steam_sources.verify_cached_snapshot(
            "archive",
            invalid_cache,
            {"headers": ["isteamtest.h"], "snapshots": [archive_entry]},
            archive_entry,
        ),
        "invalid header name",
    )

    import_sdk = root / "import-sdk"
    import_directory = import_sdk / "public" / "steam"
    import_directory.mkdir(parents=True)
    (import_directory / "isteamlocal.h").write_text(HEADER, encoding="utf-8")
    (import_directory / "isteamuser copy.h").write_text(
        "// stray header\n", encoding="utf-8"
    )
    expect_source_error(
        lambda: import_catalog.main(
            [
                "--sdk",
                str(import_sdk),
                "--output",
                str(root / "imported.json"),
                "--include-new-families",
            ]
        ),
        "invalid header name",
    )
    require(
        not (root / "imported.json").exists(),
        "invalid discovered header wrote imported catalog output",
    )


def test_download_only_verifies_local_snapshot_cache(temp):
    root = temp / "download-only-local"
    root.mkdir(parents=True)
    manifest_path = root / "sdk-sources.json"
    cache = root / "sdk-headers"
    output = root / "history.json"
    targets = root / "struct-targets.json"
    write_empty_targets(targets)
    digest = steam_sdk.header_digest(HEADER)
    local_entry = {
        "label": "local-x",
        "local": True,
        "headers": ["isteamtest.h"],
        "files": {"isteamtest.h": digest},
    }
    write_archive_manifest(manifest_path, [local_entry], headers=["isteamtest.h"])
    write_history(
        output,
        [{"label": "local-x", "local": True, "headers": {"isteamtest.h": digest}}],
    )
    output_before = output.read_bytes()

    # An absent local cache is the only case the verification pass may skip.
    captured = run_history(
        manifest_path, output, targets, ["--download-only"], cache
    )
    require(
        output.read_bytes() == output_before,
        "--download-only rewrote the history output",
    )
    require("Verified 0" in captured, captured)
    require(
        "local-x" in captured and "skipped" in captured,
        captured,
    )
    require(
        not cache.exists(),
        "download-only created a cache directory for a local snapshot",
    )

    archive_entry = {
        "label": "archive",
        "commit": "a" * 40,
        "headers": ["isteamtest.h"],
        "files": {"isteamtest.h": digest},
    }
    write_archive_manifest(
        manifest_path,
        [archive_entry, local_entry],
        headers=["isteamtest.h"],
    )
    write_history(
        output,
        [
            {
                "label": "archive",
                "commit": "a" * 40,
                "headers": {"isteamtest.h": digest},
            },
            {"label": "local-x", "local": True, "headers": {"isteamtest.h": digest}},
        ],
    )
    archive_cache = cache / "archive"
    archive_cache.mkdir(parents=True)
    (archive_cache / "isteamtest.h").write_text(HEADER, encoding="utf-8")
    steam_sources.write_snapshot_metadata(
        archive_cache,
        steam_sources.build_snapshot_metadata(
            "archive", "a" * 40, False, {"isteamtest.h": digest}
        ),
    )
    captured = run_history(
        manifest_path, output, targets, ["--download-only"], cache
    )
    require("Verified 1" in captured, captured)
    require(
        "local-x" in captured and "skipped" in captured,
        captured,
    )

    # A present local cache is verified and counted like archive evidence.
    local_cache = cache / "local-x"
    local_cache.mkdir(parents=True)
    (local_cache / "isteamtest.h").write_text(HEADER, encoding="utf-8")
    steam_sources.write_snapshot_metadata(
        local_cache,
        steam_sources.build_snapshot_metadata(
            "local-x", None, True, {"isteamtest.h": digest}
        ),
    )
    captured = run_history(
        manifest_path, output, targets, ["--download-only"], cache
    )
    require("Verified 2" in captured, captured)
    require("skipped" not in captured, captured)

    # Provenance that disagrees with the manifest is stale, not merely a
    # mismatched file; the local cache must be refreshed before reuse.
    steam_sources.write_snapshot_metadata(
        local_cache,
        steam_sources.build_snapshot_metadata(
            "local-x", None, True, {"isteamtest.h": "0" * 64}
        ),
    )
    expect_source_error(
        lambda: run_history(
            manifest_path, output, targets, ["--download-only"], cache
        ),
        "provenance does not match",
    )
    steam_sources.write_snapshot_metadata(
        local_cache,
        steam_sources.build_snapshot_metadata(
            "local-x", None, True, {"isteamtest.h": digest}
        ),
    )

    # A changed header in the present local cache is corrupt evidence.
    (local_cache / "isteamtest.h").write_text(
        HEADER.replace("Ping", "Pong"), encoding="utf-8"
    )
    expect_source_error(
        lambda: run_history(
            manifest_path, output, targets, ["--download-only"], cache
        ),
        "failed integrity verification",
    )


def test_download_only_rejects_stale_history(temp):
    root = temp / "download-only-history"
    root.mkdir(parents=True)
    manifest_path = root / "sdk-sources.json"
    history_path = root / "history.json"
    cache = root / "cache"
    targets = root / "struct-targets.json"
    write_empty_targets(targets)
    digest = steam_sdk.header_digest(HEADER)
    snapshots = [
        {
            "label": "first",
            "commit": "a" * 40,
            "headers": ["isteamtest.h"],
            "files": {"isteamtest.h": digest},
        },
        {
            "label": "second",
            "commit": "b" * 40,
            "headers": ["isteamtest.h"],
            "files": {"isteamtest.h": digest},
        },
    ]
    sources = [
        {"label": "first", "commit": "a" * 40, "headers": {"isteamtest.h": digest}},
        {"label": "second", "commit": "b" * 40, "headers": {"isteamtest.h": digest}},
    ]
    write_archive_manifest(manifest_path, snapshots, headers=["isteamtest.h"])
    write_history(history_path, sources)
    for label, commit in (("first", "a" * 40), ("second", "b" * 40)):
        directory = cache / label
        directory.mkdir(parents=True)
        (directory / "isteamtest.h").write_text(HEADER, encoding="utf-8")
        steam_sources.write_snapshot_metadata(
            directory,
            steam_sources.build_snapshot_metadata(
                label, commit, False, {"isteamtest.h": digest}
            ),
    )

    def verify():
        return run_history(
            manifest_path, history_path, targets, ["--download-only"], cache
        )

    history_before = history_path.read_bytes()
    require("Verified 2" in verify(), "matching history and cache were not verified")
    require(
        history_path.read_bytes() == history_before,
        "--download-only rewrote the history output",
    )

    def clone(value):
        return json.loads(json.dumps(value))

    def expect_stale(changed_snapshots, changed_sources, fragment):
        write_archive_manifest(
            manifest_path, changed_snapshots, headers=["isteamtest.h"]
        )
        write_history(history_path, changed_sources)
        try:
            verify()
        except steam_sources.SourceError as error:
            text = str(error)
            require(fragment in text, f"expected {fragment!r} in {text!r}")
            require(
                "rerun tools/steam-tools.ps1 abi-history" in text,
                f"missing rerun guidance in {text!r}",
            )
            return
        raise AssertionError(f"stale history was accepted: {fragment}")

    changed = clone(snapshots)
    changed[0]["commit"] = "c" * 40
    expect_stale(changed, clone(sources), "commit")

    changed = clone(snapshots)
    changed[0]["files"]["isteamtest.h"] = "0" * 64
    expect_stale(changed, clone(sources), "does not match manifest digest")

    changed = clone(sources)
    changed[0]["headers"]["isteamtest.h"] = "1" * 64
    expect_stale(clone(snapshots), changed, "does not match manifest digest")

    changed = clone(snapshots)
    changed[0]["headers"].append("isteamother.h")
    changed[0]["files"]["isteamother.h"] = "2" * 64
    expect_stale(changed, clone(sources), "missing from the history source")

    changed = clone(sources)
    changed[0]["headers"]["isteamother.h"] = "2" * 64
    expect_stale(clone(snapshots), changed, "manifest does not list")

    changed = clone(sources)
    changed[0]["headers"] = {}
    expect_stale(clone(snapshots), changed, "non-empty header hash map")

    expect_stale(
        clone(snapshots),
        clone(sources)[1:],
        "missing from the history sources",
    )

    changed = clone(sources)
    changed.append(
        {
            "label": "third",
            "commit": "c" * 40,
            "headers": {"isteamtest.h": digest},
        }
    )
    expect_stale(clone(snapshots), changed, "matches no snapshot")

    expect_stale(clone(snapshots)[:1], clone(sources), "matches no snapshot")

    expect_stale(
        [clone(snapshots)[1], clone(snapshots)[0]],
        clone(sources),
        "order",
    )

    changed = clone(snapshots)
    changed[0] = {
        "label": "first",
        "local": True,
        "headers": ["isteamtest.h"],
        "files": {"isteamtest.h": digest},
    }
    expect_stale(changed, clone(sources), "is local without a commit")

    changed = clone(sources)
    changed[0] = {
        "label": "first",
        "local": True,
        "headers": {"isteamtest.h": digest},
    }
    expect_stale(clone(snapshots), changed, "is marked local")

    history_path.unlink()
    write_archive_manifest(manifest_path, snapshots, headers=["isteamtest.h"])
    expect_source_error(verify, "ABI history evidence is missing")

    write_history(history_path, sources, schema="steamshim.abi-history/1")
    expect_source_error(verify, "unsupported schema")

    history_path.write_text(
        json.dumps({"schema": "steamshim.abi-history/2"}) + "\n", encoding="utf-8"
    )
    expect_source_error(verify, "sources must be a list")


def test_history_binding_and_local_cache(temp):
    root = temp / "history-binding"
    root.mkdir(parents=True)
    manifest = root / "sdk-sources.json"
    cache = root / "cache"
    targets = root / "struct-targets.json"
    output = root / "abi-history.json"
    write_empty_targets(targets)
    write_manifest(manifest, [])
    sdk = root / "sdk"
    write_sdk(sdk)
    register_snapshot.register_snapshot(sdk, "local-one", manifest, cache)

    run_history(manifest, output, targets, ["--download"], cache)
    history = json.loads(output.read_text(encoding="utf-8"))
    source = history["sources"][0]
    require(
        source["label"] == "local-one"
        and source.get("local") is True
        and "commit" not in source,
        source,
    )
    require(
        "Verified 1" in run_history(
            manifest, output, targets, ["--download-only"], cache
        ),
        "local cache was not verified",
    )

    # Re-registering the local snapshot changes the manifest and cache while
    # the history still records the old header digest. The verification pass
    # must reject that stale history and point at the derive command.
    local_header = next(sdk.rglob("isteamlocal.h"))
    local_header.write_text(HEADER.replace("Ping", "Pong"), encoding="utf-8")
    register_snapshot.register_snapshot(sdk, "local-one", manifest, cache)
    expect_source_error(
        lambda: run_history(
            manifest, output, targets, ["--download-only"], cache
        ),
        "rerun tools/steam-tools.ps1 abi-history",
    )

    run_history(manifest, output, targets, ["--download"], cache)
    refreshed = json.loads(output.read_text(encoding="utf-8"))["sources"][0]
    require(
        refreshed["headers"]["isteamlocal.h"]
        == steam_sdk.header_digest(HEADER.replace("Ping", "Pong")),
        refreshed,
    )
    require(
        "Verified 1" in run_history(
            manifest, output, targets, ["--download-only"], cache
        ),
        "refreshed history was not verified",
    )

    cached_header = cache / "local-one" / "isteamlocal.h"
    cached_header.write_text("tampered", encoding="utf-8")
    expect_source_error(
        lambda: run_history(
            manifest, output, targets, ["--download-only"], cache
        ),
        "failed integrity verification",
    )

    shutil.rmtree(cache / "local-one")
    captured = run_history(manifest, output, targets, ["--download-only"], cache)
    require("Verified 0" in captured, captured)
    require(
        "local-one" in captured and "skipped" in captured,
        captured,
    )


def test_history_struct_target_binding(temp):
    root = temp / "history-struct-targets"
    root.mkdir(parents=True)
    manifest_path = root / "sdk-sources.json"
    history_path = root / "history.json"
    cache = root / "cache"
    targets_path = root / "struct-targets.json"
    digest = steam_sdk.header_digest(HEADER)
    snapshot = {
        "label": "first",
        "commit": "a" * 40,
        "headers": ["isteamtest.h"],
        "files": {"isteamtest.h": digest},
    }
    write_archive_manifest(manifest_path, [snapshot], headers=["isteamtest.h"])
    cache_directory = cache / "first"
    cache_directory.mkdir(parents=True)
    (cache_directory / "isteamtest.h").write_text(HEADER, encoding="utf-8")
    steam_sources.write_snapshot_metadata(
        cache_directory,
        steam_sources.build_snapshot_metadata(
            "first", "a" * 40, False, {"isteamtest.h": digest}
        ),
    )
    target = {
        "name": "TestLayout_t",
        "methods": [
            {"interface": "ISteamTest001", "slot": 0, "method": "Ping"}
        ],
        "reason": "Ping reads a caller-owned TestLayout_t.",
    }

    def write_targets(targets):
        targets_path.write_text(
            json.dumps(
                {"schema": "steamshim.struct-targets/1", "targets": targets}
            )
            + "\n",
            encoding="utf-8",
        )

    catalog_method = {
        "interface": "ISteamTest001",
        "slot": 0,
        "method": "Ping",
        "signature": "void Ping()",
        "classification": "adapted_forward",
    }
    history = {
        "schema": "steamshim.abi-history/2",
        "sources": [
            {
                "label": "first",
                "commit": "a" * 40,
                "headers": {"isteamtest.h": digest},
            }
        ],
        "structEvidence": {
            "tracked": ["TestLayout_t"],
            "manualTargets": [
                {
                    "name": "TestLayout_t",
                    "reason": target["reason"],
                    "methods": target["methods"],
                }
            ],
        },
        "catalogGates": {
            "ISteamTest001": {
                "0": {
                    "structDependencies": [
                        {
                            "name": "TestLayout_t",
                            "byValue": False,
                            "layoutSensitive": True,
                            "manual": True,
                        }
                    ]
                }
            }
        },
    }

    def write_target_history(evidence=None):
        if evidence is None:
            evidence = history
        history_path.write_text(
            json.dumps(evidence, indent=2) + "\n", encoding="utf-8"
        )

    def verify(catalog=None):
        return run_history(
            manifest_path,
            history_path,
            targets_path,
            ["--download-only"],
            cache,
            catalog_methods=[catalog_method] if catalog is None else [catalog],
        )

    def expect_target_error(mutate, fragment):
        write_targets([target])
        write_target_history()
        mutate()
        try:
            verify()
        except steam_sources.SourceError as error:
            text = str(error)
            require("ABI history evidence" in text, text)
            require(
                "rerun tools/steam-tools.ps1 abi-history" in text,
                f"missing rerun guidance in {text!r}",
            )
            require(fragment in text, f"expected {fragment!r} in {text!r}")
            return
        raise AssertionError(f"stale struct target evidence was accepted: {fragment}")

    write_targets([target])
    write_target_history()
    require(
        "Verified 1" in verify(),
        "matching struct target evidence was not verified",
    )

    # Removing a target leaves stale manual/layout-sensitive flags.
    expect_target_error(lambda: write_targets([]), "manualTargets")

    # Adding a target is not covered by the existing tracked set or deps.
    def add_target():
        write_targets(
            [
                target,
                {
                    "name": "ExtraLayout_t",
                    "methods": [
                        {
                            "interface": "ISteamTest001",
                            "slot": 1,
                            "method": "Ping",
                        }
                    ],
                    "reason": "Extra layout target.",
                },
            ]
        )

    expect_target_error(add_target, "manualTargets")

    # Changing a target record also requires a new derive run.
    def change_target():
        changed = json.loads(json.dumps(target))
        changed["reason"] = "Ping reads a different caller-owned layout."
        write_targets([changed])

    expect_target_error(change_target, "manualTargets")

    # A catalog classification change invalidates recorded manual dependencies.
    write_targets([target])
    write_target_history()
    direct = dict(catalog_method, classification="direct_forwarder")
    try:
        verify(direct)
    except steam_sources.SourceError as error:
        text = str(error)
        require("ABI history evidence" in text, text)
        require("rerun tools/steam-tools.ps1 abi-history" in text, text)
        require("direct forwarder" in text, text)
    else:
        raise AssertionError(
            "direct forwarder classification was accepted with layout deps"
        )

    # Missing struct evidence must not silently skip the binding.
    def drop_struct_evidence():
        evidence = json.loads(json.dumps(history))
        evidence.pop("structEvidence")
        write_target_history(evidence)

    expect_target_error(drop_struct_evidence, "structEvidence")


def test_one_off_source_opt_in(temp):
    root = temp / "one-off"
    root.mkdir(parents=True)
    manifest = root / "sdk-sources.json"
    cache = root / "cache"
    targets = root / "struct-targets.json"
    history_output = root / "abi-history.json"
    write_manifest(manifest, [])
    write_empty_targets(targets)
    sdk = root / "sdk"
    header_directory = sdk / "public" / "steam"
    header_directory.mkdir(parents=True)
    (header_directory / "isteamlocal.h").write_text(HEADER, encoding="utf-8")
    (header_directory / "isteampartial.h").write_text(
        interface_header("ISteamPartial", "SteamPartial001", "Partial"),
        encoding="utf-8",
    )

    snapshot_arguments = ["--snapshot", f"adhoc={sdk}"]
    expect_cli_error(
        lambda: run_history(manifest, history_output, targets, snapshot_arguments),
        "--allow-unregistered-sources",
    )
    require(
        not history_output.exists(),
        "rejected one-off snapshot wrote history output",
    )
    run_history(
        manifest,
        history_output,
        targets,
        snapshot_arguments + ["--allow-unregistered-sources"],
    )
    history = json.loads(history_output.read_text(encoding="utf-8"))
    source = history["sources"][0]
    require(
        source["label"] == "adhoc"
        and source.get("local") is True
        and source.get("oneOff") is True
        and "commit" not in source
        and source.get("fingerprint")
        == steam_sources.one_off_source_fingerprint("adhoc", source["headers"]),
        source,
    )
    require("ISteamPartial" in history["interfaces"], history["interfaces"].keys())

    # The verifier accepts an explicitly marked one-off source.
    captured = run_history(
        manifest, history_output, targets, ["--download-only"], cache
    )
    require("Verified 0" in captured, captured)

    # An unmarked one-off source is still rejected by the verifier.
    unmarked = json.loads(json.dumps(history))
    unmarked["sources"][0].pop("oneOff")
    unmarked["sources"][0].pop("fingerprint")
    history_output.write_text(
        json.dumps(unmarked, indent=2) + "\n", encoding="utf-8"
    )
    expect_source_error(
        lambda: run_history(
            manifest, history_output, targets, ["--download-only"], cache
        ),
        "matches no snapshot",
    )

    # A tampered fingerprint is rejected even with the marker present.
    tampered = json.loads(json.dumps(history))
    tampered["sources"][0]["fingerprint"] = "0" * 64
    history_output.write_text(
        json.dumps(tampered, indent=2) + "\n", encoding="utf-8"
    )
    expect_source_error(
        lambda: run_history(
            manifest, history_output, targets, ["--download-only"], cache
        ),
        "fingerprint does not match",
    )

    # A non-manifest --headers-root label follows the same opt-in contract.
    root_sdk = root / "root-sdk"
    write_sdk(root_sdk)
    root_header_directory = root_sdk / "sdk" / "public" / "steam"
    (root_header_directory / "isteampartial.h").write_text(
        interface_header("ISteamPartial", "SteamPartial001", "Partial"),
        encoding="utf-8",
    )
    headers_root = root / "headers-root"
    archive = headers_root / "adhoc-root"
    archive.mkdir(parents=True)
    for path in root_header_directory.glob("*.h"):
        (archive / path.name).write_bytes(path.read_bytes())
    root_output = root / "root-history.json"
    expect_cli_error(
        lambda: run_history(
            manifest,
            root_output,
            targets,
            ["--headers-root", str(headers_root)],
        ),
        "--allow-unregistered-sources",
    )
    require(
        not root_output.exists(),
        "rejected one-off headers root wrote history output",
    )
    run_history(
        manifest,
        root_output,
        targets,
        ["--headers-root", str(headers_root), "--allow-unregistered-sources"],
    )
    root_history = json.loads(root_output.read_text(encoding="utf-8"))
    root_source = root_history["sources"][0]
    require(
        root_source["label"] == "adhoc-root"
        and root_source.get("local") is True
        and root_source.get("oneOff") is True
        and root_source.get("fingerprint")
        == steam_sources.one_off_source_fingerprint(
            "adhoc-root", root_source["headers"]
        ),
        root_source,
    )
    require("ISteamPartial" in root_history["interfaces"], root_history["interfaces"])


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
        test_snapshot_header_inventories(temp)
        test_rehydrate_existing_snapshot(temp)
        test_invalid_discovered_headers(temp)
        test_download_only_verifies_local_snapshot_cache(temp)
        test_download_only_rejects_stale_history(temp)
        test_history_binding_and_local_cache(temp)
        test_history_struct_target_binding(temp)
        test_one_off_source_opt_in(temp)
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

    print(
        "PASS: SDK snapshot registration, header-set, validation, "
        "download-only and history inclusion checks"
    )


if __name__ == "__main__":
    main()
