"""SDK snapshot manifest, header hashes, and atomic cache helpers.

The evidence tools share the manifest schema in build/metadata/sdk-sources.json
and the header cache under artifacts/sdk-headers. A snapshot entry records the
header names it contains and the SHA-256 of each header's parsed UTF-8 text.
A cache directory also carries a small provenance record so a changed manifest
commit or a replaced header set cannot silently reuse stale files.
"""

import json
import os
import re
import tempfile
from pathlib import Path

import steam_sdk


SCHEMA = "steamshim.sdk-sources/1"
CACHE_SCHEMA = "steamshim.sdk-cache/1"
SNAPSHOT_METADATA = ".snapshot.json"
HEADER_NAME = re.compile(r"^[A-Za-z0-9_][A-Za-z0-9_.-]*$")
SHA256_HEX = re.compile(r"^[0-9a-f]{64}$")


class SourceError(ValueError):
    """A snapshot manifest or header cache violates its integrity contract."""


def validate_header_name(name, context):
    if (
        not isinstance(name, str)
        or not name
        or not HEADER_NAME.fullmatch(name)
        or ".." in name
    ):
        raise SourceError(f"{context}: invalid header name {name!r}")


def discover_headers(directory, context):
    """Return the discovered isteam*.h names after validating each name.

    Discovery is the only place where a snapshot directory contributes names
    without a prior manifest entry, so every name is checked before it can
    reach the manifest, a history document, or a cache provenance record.
    """
    names = steam_sdk.discover_headers(directory)
    for name in names:
        validate_header_name(name, context)
    return names


def present_headers(directory, header_names):
    """Return the tracked header names that exist under a snapshot directory."""
    directory = Path(directory)
    return [
        name
        for name in header_names
        if any(path.is_file() for path in directory.rglob(name))
    ]


def load_manifest(path):
    """Load and validate an SDK sources manifest."""
    path = Path(path)
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
    except json.JSONDecodeError as error:
        raise SourceError(f"{path}: invalid JSON: {error}") from error
    if not isinstance(data, dict):
        raise SourceError(f"{path}: manifest must be an object")
    if data.get("schema") != SCHEMA:
        raise SourceError(f"{path}: unsupported schema {data.get('schema')!r}")
    headers = data.get("headers")
    snapshots = data.get("snapshots")
    if (
        not isinstance(headers, list)
        or not headers
        or not all(isinstance(name, str) and name for name in headers)
    ):
        raise SourceError(f"{path}: headers must be a non-empty list of names")
    if len(set(headers)) != len(headers):
        raise SourceError(f"{path}: headers contains duplicate names")
    for name in headers:
        validate_header_name(name, path)
    if not isinstance(snapshots, list):
        raise SourceError(f"{path}: snapshots must be a list")
    labels = set()
    for snapshot in snapshots:
        if not isinstance(snapshot, dict):
            raise SourceError(f"{path}: invalid snapshot entry {snapshot!r}")
        label = snapshot.get("label")
        if not isinstance(label, str) or not label:
            raise SourceError(f"{path}: snapshot without a label")
        if label in labels:
            raise SourceError(f"{path}: duplicate snapshot label {label!r}")
        labels.add(label)
        local = snapshot.get("local")
        if local is None:
            if not isinstance(snapshot.get("commit"), str) or not snapshot["commit"]:
                raise SourceError(
                    f"{path}: archive snapshot {label!r} has no commit"
                )
        elif local is not True:
            raise SourceError(
                f"{path}: local snapshot {label!r} must have local: true"
            )
        if local is True and snapshot.get("commit") is not None:
            raise SourceError(
                f"{path}: local snapshot {label!r} must not record a commit"
            )
        entry_headers = snapshot.get("headers")
        if entry_headers is not None:
            if (
                not isinstance(entry_headers, list)
                or not entry_headers
                or not all(isinstance(name, str) and name for name in entry_headers)
            ):
                raise SourceError(
                    f"{path}: snapshot {label!r} headers must be a non-empty "
                    "list of names"
                )
            if len(set(entry_headers)) != len(entry_headers):
                raise SourceError(
                    f"{path}: snapshot {label!r} headers contains duplicate names"
                )
            for name in entry_headers:
                validate_header_name(name, f"{path}: snapshot {label!r}")
        files = snapshot.get("files")
        if files is not None:
            if not isinstance(files, dict) or not files:
                raise SourceError(
                    f"{path}: snapshot {label!r} files must be a non-empty object"
                )
            for name, digest in files.items():
                validate_header_name(name, f"{path}: snapshot {label!r}")
                if not isinstance(digest, str) or not SHA256_HEX.fullmatch(digest):
                    raise SourceError(
                        f"{path}: snapshot {label!r} has an invalid digest for "
                        f"{name!r}"
                    )
    return data


def find_snapshot(manifest, label):
    for snapshot in manifest.get("snapshots", []):
        if snapshot.get("label") == label:
            return snapshot
    return None


def snapshot_headers(manifest, snapshot):
    """Return the header names a snapshot promises to contain."""
    entry_headers = snapshot.get("headers")
    if entry_headers is not None:
        return list(entry_headers)
    return list(manifest["headers"])


def metadata_path(directory):
    return Path(directory) / SNAPSHOT_METADATA


def build_snapshot_metadata(label, commit, local, files):
    return {
        "schema": CACHE_SCHEMA,
        "label": label,
        "commit": commit if commit else None,
        "local": bool(local),
        "files": {name: files[name] for name in sorted(files)},
    }


def load_snapshot_metadata(directory):
    path = metadata_path(directory)
    if not path.is_file():
        return None
    try:
        data = json.loads(path.read_text(encoding="utf-8-sig"))
    except (OSError, json.JSONDecodeError) as error:
        raise SourceError(f"{path}: unusable cache metadata: {error}") from error
    if not isinstance(data, dict) or data.get("schema") != CACHE_SCHEMA:
        raise SourceError(
            f"{path}: unsupported cache metadata schema "
            f"{data.get('schema') if isinstance(data, dict) else None!r}"
        )
    files = data.get("files")
    if not isinstance(files, dict) or not files:
        raise SourceError(f"{path}: cache metadata files must be a non-empty object")
    for name, digest in files.items():
        validate_header_name(name, path)
        if not isinstance(digest, str) or not SHA256_HEX.fullmatch(digest):
            raise SourceError(f"{path}: invalid digest for {name!r}")
    return data


def atomic_write_bytes(path, data):
    """Write bytes to a sibling temporary file and replace the target."""
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    descriptor, temporary_name = tempfile.mkstemp(
        prefix=f".{path.name}.", suffix=".tmp", dir=path.parent
    )
    temporary = Path(temporary_name)
    try:
        with os.fdopen(descriptor, "wb") as handle:
            handle.write(data)
            handle.flush()
            os.fsync(handle.fileno())
        os.replace(temporary, path)
    except BaseException:
        try:
            temporary.unlink()
        except OSError:
            pass
        raise


def write_snapshot_metadata(directory, metadata):
    payload = (
        json.dumps(metadata, indent=2, ensure_ascii=False) + "\n"
    ).encode("utf-8")
    atomic_write_bytes(metadata_path(directory), payload)


def metadata_matches(metadata, snapshot, label):
    if metadata is None:
        return False
    if metadata.get("label") != label:
        return False
    expected_commit = snapshot.get("commit") if not snapshot.get("local") else None
    if metadata.get("commit") != expected_commit:
        return False
    if bool(metadata.get("local")) != (snapshot.get("local") is True):
        return False
    files = snapshot.get("files")
    if isinstance(files, dict) and metadata.get("files") != files:
        return False
    return True


def verify_cached_snapshot(label, directory, manifest, snapshot):
    """Verify one cached snapshot and return its effective header names.

    The effective set is the union of the snapshot's recorded headers and every
    isteam*.h file found in the cache directory. Every parsed file must match a
    recorded SHA-256 from the manifest (or from matching cache provenance when
    the manifest does not carry hashes).
    """
    directory = Path(directory)
    if not directory.is_dir():
        raise SourceError(
            f"{label}: snapshot cache directory is missing: {directory}"
        )
    manifest_files = snapshot.get("files")
    metadata = load_snapshot_metadata(directory)
    if isinstance(manifest_files, dict) and manifest_files:
        expected = dict(manifest_files)
        if metadata is not None and not metadata_matches(metadata, snapshot, label):
            if snapshot.get("local") is True:
                remediation = (
                    "the local snapshot cache is stale; re-register the snapshot "
                    "or remove its cache, then rerun the ABI history"
                )
            else:
                remediation = "rerun the download"
            raise SourceError(
                f"{label}: cached snapshot provenance does not match the manifest "
                f"commit or header hashes; {remediation}"
            )
    else:
        if metadata is None or not metadata_matches(metadata, snapshot, label):
            raise SourceError(
                f"{label}: manifest records no header hashes and the cache has no "
                "matching provenance; refusing to reuse unverified headers"
            )
        expected = dict(metadata["files"])
    discovered = discover_headers(directory, f"{label}: cached header")
    header_names = sorted(set(snapshot_headers(manifest, snapshot)) | set(discovered))
    for name in sorted(set(header_names) | set(expected)):
        path = directory / name
        if not path.is_file():
            raise SourceError(f"{label}: required header {name} is missing from cache")
        if name not in expected:
            raise SourceError(f"{label}: header {name} has no recorded hash")
        digest = steam_sdk.header_digest(path.read_bytes())
        if expected[name] != digest:
            raise SourceError(
                f"{label}: cached header {name} failed integrity verification"
            )
    return header_names


def validate_history_sources(manifest, sources, context="ABI history sources"):
    """Bind the history ``sources`` list to the current snapshot manifest.

    Every manifest snapshot must be represented by exactly one history source
    with the same commit (archive entries) or without a commit and marked
    local (local entries), the same per-header SHA-256 digests and no missing
    or additional headers. The order is part of the evidence because the
    derived interface lists and layout baselines follow manifest order.
    """
    if not isinstance(sources, list):
        raise SourceError(f"{context}: sources must be a list")
    records = {}
    order = []
    for index, source in enumerate(sources):
        if not isinstance(source, dict):
            raise SourceError(
                f"{context}: invalid source entry at index {index}: {source!r}"
            )
        label = source.get("label")
        if not isinstance(label, str) or not label:
            raise SourceError(
                f"{context}: source entry at index {index} has no label"
            )
        if label in records:
            raise SourceError(f"{context}: duplicate source label {label!r}")
        headers = source.get("headers")
        if not isinstance(headers, dict) or not headers:
            raise SourceError(
                f"{context}: source {label!r} must record a non-empty header "
                "hash map"
            )
        for name, digest in headers.items():
            validate_header_name(name, f"{context}: source {label!r}")
            if not isinstance(digest, str) or not SHA256_HEX.fullmatch(digest):
                raise SourceError(
                    f"{context}: source {label!r} has an invalid digest for "
                    f"{name!r}"
                )
        local = source.get("local")
        if local is not None and not isinstance(local, bool):
            raise SourceError(
                f"{context}: source {label!r} local flag must be a boolean"
            )
        commit = source.get("commit")
        if commit is not None and (not isinstance(commit, str) or not commit):
            raise SourceError(
                f"{context}: source {label!r} commit must be a non-empty string"
            )
        if local is True and commit is not None:
            raise SourceError(
                f"{context}: local source {label!r} must not record a commit"
            )
        records[label] = source
        order.append(label)

    manifest_entries = {
        snapshot["label"]: snapshot for snapshot in manifest["snapshots"]
    }
    manifest_order = [snapshot["label"] for snapshot in manifest["snapshots"]]
    problems = []
    missing = [label for label in manifest_order if label not in records]
    extra = [label for label in order if label not in manifest_entries]
    if missing:
        problems.append(
            "manifest snapshot"
            + ("s" if len(missing) > 1 else "")
            + " "
            + ", ".join(repr(label) for label in missing)
            + (" are" if len(missing) > 1 else " is")
            + " missing from the history sources"
        )
    if extra:
        problems.append(
            "history source"
            + ("s" if len(extra) > 1 else "")
            + " "
            + ", ".join(repr(label) for label in extra)
            + (" match" if len(extra) > 1 else " matches")
            + " no snapshot in sdk-sources.json"
        )
    for label in manifest_order:
        snapshot = manifest_entries[label]
        source = records.get(label)
        if source is None:
            continue
        files = snapshot.get("files")
        if not isinstance(files, dict) or not files:
            problems.append(
                f"manifest snapshot {label!r} records no per-file header hashes"
            )
            files = {}
        declared = snapshot_headers(manifest, snapshot)
        unhashed = [name for name in declared if name not in files]
        if unhashed:
            problems.append(
                f"manifest snapshot {label!r} declares "
                + ", ".join(repr(name) for name in unhashed)
                + " without a recorded hash"
            )
        history_headers = source["headers"]
        for name in sorted(set(files) - set(history_headers)):
            problems.append(
                f"manifest snapshot {label!r} header {name!r} is missing from "
                "the history source"
            )
        for name in sorted(set(history_headers) - set(files)):
            problems.append(
                f"history source {label!r} records header {name!r} that the "
                "manifest does not list"
            )
        for name in sorted(set(files) & set(history_headers)):
            if files[name] != history_headers[name]:
                problems.append(
                    f"snapshot {label!r} header {name!r} history digest "
                    f"{history_headers[name]} does not match manifest digest "
                    f"{files[name]}"
                )
        if snapshot.get("local") is True:
            if source.get("commit") is not None:
                problems.append(
                    f"manifest snapshot {label!r} is local without a commit, "
                    "but the history source records commit "
                    f"{source['commit']!r}"
                )
            elif source.get("local") is not True:
                problems.append(
                    f"manifest snapshot {label!r} is local without a commit, "
                    "but the history source is not marked local"
                )
        else:
            manifest_commit = snapshot.get("commit")
            history_commit = source.get("commit")
            if source.get("local") is True:
                problems.append(
                    f"history source {label!r} is marked local, but the manifest "
                    f"pins commit {manifest_commit!r}"
                )
            elif history_commit is None:
                problems.append(
                    f"history source {label!r} has no commit, but the manifest "
                    f"pins commit {manifest_commit!r}"
                )
            elif history_commit != manifest_commit:
                problems.append(
                    f"history source {label!r} commit {history_commit!r} does "
                    f"not match manifest commit {manifest_commit!r}"
                )
    if not missing and not extra and order != manifest_order:
        problems.append(
            "history source order "
            + ", ".join(repr(label) for label in order)
            + " does not match the manifest snapshot order "
            + ", ".join(repr(label) for label in manifest_order)
        )
    if problems:
        raise SourceError(f"{context}: " + "; ".join(problems))
