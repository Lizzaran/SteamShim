#!/usr/bin/env python3
"""Persist a local SDK snapshot in sdk-sources.json and the header cache.

The archive snapshots in sdk-sources.json are fetched from their recorded
commit. A locally supplied SDK is copied into the artifacts cache and recorded
as a local snapshot entry, so later evidence runs include it without repeating
--snapshot. Only header contents are cached; no local path is recorded.
"""

import argparse
import json
import os
import re
import shutil
import sys
import tempfile
import uuid
from pathlib import Path

import steam_sdk
import steam_sources

ROOT = Path(__file__).resolve().parents[2]
MANIFEST = ROOT / "build/metadata/sdk-sources.json"
CACHE = ROOT / "artifacts/cache/sdk-headers"
SCHEMA = steam_sources.SCHEMA
LABEL_PATTERN = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]*$")


class SnapshotError(Exception):
    """A local snapshot cannot be registered without losing evidence."""


def load_manifest(path):
    try:
        return steam_sources.load_manifest(path)
    except steam_sources.SourceError as error:
        raise SnapshotError(str(error)) from error


def validate_label(label):
    if not isinstance(label, str) or not LABEL_PATTERN.fullmatch(label):
        raise SnapshotError(
            f"snapshot label {label!r} must use letters, digits, '.', '_' or '-'"
        )


def collect_headers(sdk, header_names):
    """Return {name: bytes} for every tracked header under the SDK directory."""
    files = {}
    missing = []
    for name in header_names:
        paths = sorted(
            {path.resolve() for path in sdk.rglob(name) if path.is_file()}
        )
        if not paths:
            missing.append(name)
            continue
        contents = [path.read_bytes() for path in paths]
        if any(content != contents[0] for content in contents[1:]):
            raise SnapshotError(
                f"{name}: multiple different copies exist under {sdk}: "
                + ", ".join(str(path) for path in paths)
            )
        files[name] = contents[0]
    if missing:
        raise SnapshotError(
            "SDK directory is missing tracked headers: " + ", ".join(missing)
        )
    return files


def cache_target(cache, label):
    root = cache.resolve()
    target = (cache / label).resolve()
    if target.parent != root:
        raise SnapshotError(f"snapshot label {label!r} escapes the header cache")
    return root, target


def register_snapshot(
    sdk,
    label,
    manifest_path=MANIFEST,
    cache_path=CACHE,
    dry_run=False,
    partial=False,
    baseline_only=False,
    require_existing_match=False,
):
    """Validate and persist one local SDK snapshot; return a summary dict.

    The manifest-level ``headers`` list is a fixed baseline and is never
    extended by a registration. Each snapshot records its own header set in
    its ``headers`` entry, so snapshots with different header inventories can
    coexist. A full snapshot must contain every baseline header; with
    ``partial`` only the baseline headers present in the SDK are recorded.
    ``baseline_only`` additionally omits discovered extra isteam*.h files, which
    lets a historical release contribute evidence for the tracked families
    without importing every optional interface family into the same snapshot.
    ``require_existing_match`` turns registration into a cache rehydration:
    the label must already be a local snapshot and the supplied headers must
    have exactly the reviewed header set and hashes. This prevents rebuilding
    a missing cache from an extracted SDK that no longer matches the manifest.
    """
    validate_label(label)
    if baseline_only and not partial:
        raise SnapshotError("baseline_only requires partial registration")
    sdk = Path(sdk).resolve()
    if not sdk.is_dir():
        raise SnapshotError(f"{sdk}: SDK directory does not exist")
    manifest_path = Path(manifest_path)
    cache_path = Path(cache_path)
    manifest = load_manifest(manifest_path)

    existing = None
    existing_entry = None
    for index, snapshot in enumerate(manifest["snapshots"]):
        if snapshot["label"] != label:
            continue
        if snapshot.get("local") is not True:
            raise SnapshotError(
                f"snapshot label {label!r} is reserved by an archive snapshot in "
                f"{manifest_path}"
            )
        existing = index
        existing_entry = snapshot
        break

    try:
        discovered = steam_sources.discover_headers(sdk, f"SDK directory {sdk}")
    except steam_sources.SourceError as error:
        raise SnapshotError(str(error)) from error
    if partial:
        baseline_present = steam_sources.present_headers(
            sdk, manifest["headers"]
        )
        headers = sorted(
            set(baseline_present) | (set() if baseline_only else set(discovered))
        )
        if not headers:
            raise SnapshotError(
                f"SDK directory contains no tracked headers: {sdk}"
            )
    else:
        headers = sorted(set(manifest["headers"]) | set(discovered))
    contents = collect_headers(sdk, headers)
    hashes = {
        name: steam_sdk.header_digest(contents[name])
        for name in sorted(contents)
    }
    if require_existing_match:
        if existing_entry is None:
            raise SnapshotError(
                f"snapshot label {label!r} is not registered in {manifest_path}; "
                "cannot recreate an existing cache for it"
            )
        if (
            existing_entry.get("headers") != headers
            or existing_entry.get("files") != hashes
        ):
            raise SnapshotError(
                f"snapshot label {label!r} in {manifest_path} does not match the "
                "supplied SDK; refusing to replace reviewed evidence"
            )
    cache_root, target = cache_target(cache_path, label)
    if not dry_run:
        manifest = json.loads(json.dumps(manifest))
        entry = {
            "label": label,
            "local": True,
            "headers": headers,
            "files": hashes,
        }
        if existing is None:
            manifest["snapshots"].append(entry)
        else:
            manifest["snapshots"][existing] = entry
        manifest_bytes = (
            json.dumps(manifest, indent=2, ensure_ascii=False) + "\n"
        ).encode("utf-8")
        staging = None
        backup = None
        installed = False
        moved_old = False
        try:
            cache_root.mkdir(parents=True, exist_ok=True)
            staging = Path(
                tempfile.mkdtemp(prefix=f".{label}.staging-", dir=cache_root)
            )
            for name in headers:
                (staging / name).write_bytes(contents[name])
            metadata = steam_sources.build_snapshot_metadata(
                label, None, True, hashes
            )
            (staging / steam_sources.SNAPSHOT_METADATA).write_text(
                json.dumps(metadata, indent=2, ensure_ascii=False) + "\n",
                encoding="utf-8",
            )
            for name in headers:
                written = (staging / name).read_bytes()
                if (
                    written != contents[name]
                    or steam_sdk.header_digest(written) != hashes[name]
                ):
                    raise SnapshotError(
                        f"{label}: staged header {name} failed verification"
                    )
            if target.exists():
                backup = cache_root / f".{label}.{uuid.uuid4().hex}.old"
                os.replace(target, backup)
                moved_old = True
            os.replace(staging, target)
            staging = None
            installed = True
            try:
                steam_sources.atomic_write_bytes(manifest_path, manifest_bytes)
            except Exception:
                shutil.rmtree(target, ignore_errors=True)
                installed = False
                if moved_old and backup is not None:
                    os.replace(backup, target)
                    backup = None
                    moved_old = False
                raise
            if moved_old and backup is not None:
                shutil.rmtree(backup, ignore_errors=True)
                backup = None
                moved_old = False
        except Exception as error:
            if staging is not None:
                shutil.rmtree(staging, ignore_errors=True)
            if installed and target.exists():
                shutil.rmtree(target, ignore_errors=True)
            if moved_old and backup is not None and backup.exists():
                os.replace(backup, target)
                backup = None
                moved_old = False
            if isinstance(error, SnapshotError):
                raise
            raise SnapshotError(
                f"could not register snapshot {label!r}: {error}"
            ) from error
    return {
        "label": label,
        "headers": len(headers),
        "cache": str(target),
        "manifest": str(manifest_path),
        "replaced": existing is not None,
        "dryRun": bool(dry_run),
        "partial": bool(partial),
        "cacheRoot": str(cache_root),
    }


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--sdk", type=Path, required=True, help="SDK header directory")
    parser.add_argument("--label", required=True, help="Unique snapshot label")
    parser.add_argument("--manifest", type=Path, default=MANIFEST)
    parser.add_argument("--cache", type=Path, default=CACHE)
    parser.add_argument(
        "--dry-run",
        action="store_true",
        help="Validate headers, label and manifest without writing",
    )
    parser.add_argument(
        "--partial",
        action="store_true",
        help=(
            "Record only the baseline headers present in the SDK instead of "
            "requiring every manifest-level tracked header"
        ),
    )
    parser.add_argument(
        "--baseline-only",
        action="store_true",
        help=(
            "With --partial, record only baseline headers present in the SDK "
            "and omit additional discovered isteam*.h files"
        ),
    )
    parser.add_argument(
        "--require-existing-match",
        action="store_true",
        help=(
            "Require an existing local snapshot whose headers and hashes match "
            "the SDK; use this to recreate a missing cache without changing "
            "reviewed manifest evidence"
        ),
    )
    args = parser.parse_args(argv)
    try:
        summary = register_snapshot(
            args.sdk,
            args.label,
            args.manifest,
            args.cache,
            dry_run=args.dry_run,
            partial=args.partial,
            baseline_only=args.baseline_only,
            require_existing_match=args.require_existing_match,
        )
    except SnapshotError as error:
        print(f"ERROR: {error}", file=sys.stderr)
        return 1
    if summary["dryRun"]:
        print(
            f"Would register local SDK snapshot {summary['label']}: "
            f"{summary['headers']} headers, cache {summary['cache']}"
        )
    else:
        action = "Updated" if summary["replaced"] else "Registered"
        print(
            f"{action} local SDK snapshot {summary['label']}: "
            f"{summary['headers']} headers in {summary['cache']} "
            f"(manifest {summary['manifest']})"
        )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
