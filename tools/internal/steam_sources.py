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
            raise SourceError(
                f"{label}: cached snapshot provenance does not match the manifest "
                "commit or header hashes; rerun the download"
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
