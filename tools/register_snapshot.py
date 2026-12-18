#!/usr/bin/env python3
"""Persist a local SDK snapshot in sdk-sources.json and the header cache.

The archive snapshots in sdk-sources.json are fetched from their recorded
commit. A locally supplied SDK is copied into the artifacts cache and recorded
as a local snapshot entry, so later evidence runs include it without repeating
--snapshot. Only header contents are cached; no local path is recorded.
"""

import argparse
import json
import re
import shutil
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
MANIFEST = ROOT / "build/metadata/sdk-sources.json"
CACHE = ROOT / "artifacts/sdk-headers"
SCHEMA = "steamshim.sdk-sources/1"
LABEL_PATTERN = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]*$")


class SnapshotError(Exception):
    """A local snapshot cannot be registered without losing evidence."""


def load_manifest(path):
    data = json.loads(path.read_text(encoding="utf-8-sig"))
    if data.get("schema") != SCHEMA:
        raise SnapshotError(f"{path}: unsupported schema {data.get('schema')!r}")
    headers = data.get("headers")
    snapshots = data.get("snapshots")
    if (
        not isinstance(headers, list)
        or not headers
        or not all(isinstance(name, str) and name for name in headers)
    ):
        raise SnapshotError(f"{path}: headers must be a non-empty list of names")
    if not isinstance(snapshots, list):
        raise SnapshotError(f"{path}: snapshots must be a list")
    labels = set()
    for snapshot in snapshots:
        if not isinstance(snapshot, dict):
            raise SnapshotError(f"{path}: invalid snapshot entry {snapshot!r}")
        label = snapshot.get("label")
        if not isinstance(label, str) or not label:
            raise SnapshotError(f"{path}: snapshot without a label")
        if label in labels:
            raise SnapshotError(f"{path}: duplicate snapshot label {label!r}")
        labels.add(label)
        local = snapshot.get("local")
        if local is None:
            if not isinstance(snapshot.get("commit"), str) or not snapshot["commit"]:
                raise SnapshotError(
                    f"{path}: archive snapshot {label!r} has no commit"
                )
        elif local is not True:
            raise SnapshotError(
                f"{path}: local snapshot {label!r} must have local: true"
            )
    return data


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
):
    """Validate and persist one local SDK snapshot; return a summary dict."""
    validate_label(label)
    sdk = Path(sdk).resolve()
    if not sdk.is_dir():
        raise SnapshotError(f"{sdk}: SDK directory does not exist")
    manifest_path = Path(manifest_path)
    cache_path = Path(cache_path)
    manifest = load_manifest(manifest_path)

    existing = None
    for index, snapshot in enumerate(manifest["snapshots"]):
        if snapshot["label"] != label:
            continue
        if snapshot.get("local") is not True:
            raise SnapshotError(
                f"snapshot label {label!r} is reserved by an archive snapshot in "
                f"{manifest_path}"
            )
        existing = index
        break

    headers = manifest["headers"]
    contents = collect_headers(sdk, headers)
    cache_root, target = cache_target(cache_path, label)
    if not dry_run:
        if not cache_path.exists():
            cache_path.mkdir(parents=True, exist_ok=True)
        if target.exists():
            shutil.rmtree(target)
        target.mkdir(parents=True)
        for name in headers:
            (target / name).write_bytes(contents[name])
        entry = {"label": label, "local": True}
        if existing is None:
            manifest["snapshots"].append(entry)
        else:
            manifest["snapshots"][existing] = entry
        manifest_path.write_bytes(
            (json.dumps(manifest, indent=2, ensure_ascii=False) + "\n").encode(
                "utf-8"
            )
        )
    return {
        "label": label,
        "headers": len(headers),
        "cache": str(target),
        "manifest": str(manifest_path),
        "replaced": existing is not None,
        "dryRun": bool(dry_run),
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
    args = parser.parse_args(argv)
    try:
        summary = register_snapshot(
            args.sdk,
            args.label,
            args.manifest,
            args.cache,
            dry_run=args.dry_run,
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
