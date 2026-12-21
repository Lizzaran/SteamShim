#!/usr/bin/env python3
"""Inventory and cache Steamworks SDK archives from Valve's partner site.

Use --login for a temporary interactive session, STEAM_PARTNER_COOKIE or
--cookie-file for an existing session, or --from-dir for downloaded archives.
Archive names are reduced to stable labels (1.00 ... 1.65a), and
every extracted header/DLL is recorded in the generated metadata report.
"""

import argparse
import hashlib
import json
import os
import re
import shutil
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
import zipfile
from contextlib import contextmanager
from functools import partial
from html.parser import HTMLParser
from pathlib import Path

import steam_sdk
import steam_sources

ROOT = Path(__file__).resolve().parents[2]
INVENTORY = ROOT / "build/metadata/partner-releases.json"
CACHE = ROOT / "artifacts/cache/partner-sdk"
ZIPS = CACHE / "zips"
EXTRACTED = CACHE / "extracted"
REPORT = ROOT / "artifacts/reports/partner-sdk/releases.json"
SOURCE_PAGE = "https://partner.steamgames.com/downloads/list"
SCHEMA = "steamshim.partner-releases/1"
PAGE_SCHEMA = "steamshim.partner-sdk-metadata/2"
ARCHIVE_NAME = re.compile(r"^steamworks_sdk_(\d{3})([a-z]?)\.zip$")


class PartnerSdkError(Exception):
    """The partner inventory or an archive cannot be used safely."""


def label_from_archive(name):
    match = ARCHIVE_NAME.fullmatch(name)
    if not match:
        raise PartnerSdkError(f"not a Steamworks SDK archive name: {name!r}")
    return f"{int(match[1][0])}.{match[1][1:]}{match[2]}"


def archive_from_label(label):
    match = re.fullmatch(r"(\d+)\.(\d+)([a-z]?)", label)
    if not match or len(match[1]) != 1 or len(match[2]) != 2:
        raise PartnerSdkError(f"not a Steamworks SDK release label: {label!r}")
    return f"steamworks_sdk_{match[1]}{match[2]}{match[3]}.zip"


def release_key(release):
    match = re.fullmatch(r"(\d+)\.(\d+)([a-z]?)", release["label"])
    if not match:
        return (999, 999, "")
    return (int(match[1]), int(match[2]), match[3])


def sha256_file(path):
    digest = hashlib.sha256()
    with Path(path).open("rb") as handle:
        for block in iter(lambda: handle.read(1024 * 1024), b""):
            digest.update(block)
    return digest.hexdigest()


def write_json(path, value):
    steam_sources.atomic_write_bytes(
        Path(path), (json.dumps(value, indent=2, ensure_ascii=True) + "\n").encode()
    )


class _DownloadLinks(HTMLParser):
    def __init__(self):
        super().__init__(convert_charrefs=True)
        self.paths = set()

    def handle_starttag(self, tag, attrs):
        if tag.lower() != "a":
            return
        for key, value in attrs:
            if key.lower() != "href" or not value:
                continue
            parsed = urllib.parse.urlsplit(value)
            if parsed.scheme and parsed.scheme != "https":
                continue
            if parsed.netloc and parsed.netloc != "partner.steamgames.com":
                continue
            match = re.fullmatch(r"/downloads/(steamworks_sdk_\d{3}[a-z]?\.zip)", parsed.path)
            if match:
                self.paths.add(match[1])


def parse_release_links(html):
    """Return release records for the SDK archive links in a downloaded page."""
    parser = _DownloadLinks()
    parser.feed(html)
    releases = []
    for archive in sorted(parser.paths, key=lambda name: release_key({"label": label_from_archive(name)})):
        releases.append(
            {
                "label": label_from_archive(archive),
                "archive": archive,
                "url": f"https://partner.steamgames.com/downloads/{archive}",
            }
        )
    if not releases:
        raise PartnerSdkError(
            "the page contains no Steamworks SDK archive links; is the partner "
            "session still signed in?"
        )
    return releases


def load_inventory(path=INVENTORY):
    try:
        document = json.loads(Path(path).read_text(encoding="utf-8"))
    except FileNotFoundError as error:
        raise PartnerSdkError(
            f"missing release inventory {path}; run 'partner-sdk sync --all --write-inventory' "
            "with an authenticated page or use build/metadata/partner-releases.json"
        ) from error
    except (OSError, UnicodeError, json.JSONDecodeError) as error:
        raise PartnerSdkError(
            f"{path}: cannot read release inventory: {error}"
        ) from error
    if not isinstance(document, dict) or document.get("schema") != SCHEMA:
        raise PartnerSdkError(f"{path}: unsupported inventory schema")
    releases = document.get("releases")
    if not isinstance(releases, list) or not releases:
        raise PartnerSdkError(f"{path}: releases must be a non-empty list")
    labels = set()
    archives = set()
    for release in releases:
        if not isinstance(release, dict):
            raise PartnerSdkError(f"{path}: release entries must be objects")
        label = release.get("label")
        archive = release.get("archive")
        if not isinstance(label, str) or not isinstance(archive, str):
            raise PartnerSdkError(f"{path}: release lacks label or archive")
        if archive_from_label(label) != archive:
            raise PartnerSdkError(f"{path}: label {label!r} does not match {archive!r}")
        expected_url = f"https://partner.steamgames.com/downloads/{archive}"
        if release.get("url") != expected_url:
            raise PartnerSdkError(f"{path}: unexpected URL for {label}")
        for key, seen in (("label", labels), ("archive", archives)):
            value = release[key]
            if value in seen:
                raise PartnerSdkError(f"{path}: duplicate release {key} {value!r}")
            seen.add(value)
        for key in ("sha256", "bytes", "headers"):
            if key not in release:
                continue
            value = release[key]
            if key == "sha256":
                if not isinstance(value, str) or not re.fullmatch(r"[0-9a-f]{64}", value):
                    raise PartnerSdkError(f"{path}: invalid SHA-256 for {label}")
            elif isinstance(value, bool) or not isinstance(value, int) or value < 0:
                raise PartnerSdkError(f"{path}: invalid {key} for {label}")
    document["releases"] = sorted(releases, key=release_key)
    return document


def inventory_from_cache():
    releases = []
    for path in sorted(ZIPS.glob("steamworks_sdk_*.zip")):
        archive = path.name
        releases.append(
            {
                "label": label_from_archive(archive),
                "archive": archive,
                "url": f"https://partner.steamgames.com/downloads/{archive}",
                "bytes": path.stat().st_size,
                "sha256": sha256_file(path),
            }
        )
    if not releases:
        raise PartnerSdkError(f"no Steamworks SDK archives under {ZIPS}")
    return {
        "schema": SCHEMA,
        "source": SOURCE_PAGE,
        "note": (
            "Archive lockfile generated from the authenticated partner download "
            "list; hashes allow a browser-downloaded or cookie-downloaded cache "
            "to be verified without checking credentials into the repository."
        ),
        "releases": sorted(releases, key=release_key),
    }


def cookie_header_from_file(path):
    text = Path(path).read_text(encoding="utf-8-sig")
    cookies = []
    for line in text.splitlines():
        line = line.strip()
        if not line:
            continue
        if line.startswith("#HttpOnly_"):
            line = line[len("#HttpOnly_"):]
        elif line.startswith("#"):
            continue
        fields = line.split("\t")
        if len(fields) == 7:
            domain, _, cookie_path, _, _, name, value = fields
            if "steamgames.com" in domain and name:
                cookies.append(f"{name}={value}")
        elif "\t" not in line and line.lower().startswith("cookie:"):
            cookies.append(line.split(":", 1)[1].strip())
        elif "\t" not in line:
            cookies.append(line)
    if not cookies:
        raise PartnerSdkError(f"{path}: no usable partner cookies found")
    header = "; ".join(cookies)
    if "\r" in header or "\n" in header:
        raise PartnerSdkError("cookie header contains a line break")
    return header


def resolve_cookie(args):
    if getattr(args, "cookie_file", None):
        return cookie_header_from_file(args.cookie_file)
    header = os.environ.get("STEAM_PARTNER_COOKIE", "")
    if "\r" in header or "\n" in header:
        raise PartnerSdkError("STEAM_PARTNER_COOKIE contains a line break")
    return header


def _allowed_partner_url(url):
    parsed = urllib.parse.urlsplit(url)
    try:
        port = parsed.port
    except ValueError:
        return False
    return (
        parsed.scheme == "https"
        and parsed.hostname == "partner.steamgames.com"
        and port in (None, 443)
        and parsed.username is None
        and parsed.password is None
    )


class _SafePartnerRedirectHandler(urllib.request.HTTPRedirectHandler):
    """Follow redirects only while they stay on the authenticated HTTPS origin."""

    def redirect_request(self, request, fp, code, msg, headers, newurl):
        if not _allowed_partner_url(newurl):
            raise PartnerSdkError(
                "refusing redirect outside https://partner.steamgames.com "
                "so the partner session cookie is not disclosed"
            )
        return super().redirect_request(request, fp, code, msg, headers, newurl)


_PARTNER_OPENER = urllib.request.build_opener(_SafePartnerRedirectHandler())


def request_bytes(url, cookie=None, timeout=120):
    if not _allowed_partner_url(url):
        raise PartnerSdkError("refusing to send a request outside the partner site")
    headers = {"User-Agent": "SteamShim partner-sdk/1"}
    if cookie:
        headers["Cookie"] = cookie
    request = urllib.request.Request(url, headers=headers)
    try:
        with _PARTNER_OPENER.open(request, timeout=timeout) as response:
            final_url = response.geturl()
            body = response.read()
    except urllib.error.HTTPError as error:
        raise PartnerSdkError(f"HTTP {error.code} while fetching {url}") from error
    except (urllib.error.URLError, TimeoutError, OSError) as error:
        raise PartnerSdkError(f"cannot fetch {url}: {error}") from error
    if not _allowed_partner_url(final_url):
        raise PartnerSdkError(
            f"{url} ended outside https://partner.steamgames.com; the session may have expired"
        )
    return body


def _browser_bytes(client, url, timeout=120, redirects=0, list_page=None):
    """Keep the session in the browser's HTTP client, including HttpOnly cookies."""
    if not _allowed_partner_url(url):
        raise PartnerSdkError("refusing to send a request outside the partner site")
    if list_page is None:
        list_page = url == SOURCE_PAGE
    response = client.get(url, max_redirects=0, timeout=timeout * 1000)
    try:
        if 300 <= response.status < 400:
            location = getattr(response, "headers", {}).get("location")
            if (
                list_page
                and isinstance(location, str)
                and redirects < 3
            ):
                target = urllib.parse.urljoin(url, location)
                if _allowed_partner_url(target):
                    return _browser_bytes(
                        client, target, timeout, redirects + 1, list_page=True
                    )
            # A signed-out request for the list redirects to the Steamworks home page.
            if list_page:
                return b""
            raise PartnerSdkError(f"HTTP {response.status} or unexpected URL while fetching {url}")
        if response.status != 200 or (
            not list_page and response.url != url
        ) or (list_page and not _allowed_partner_url(response.url)):
            raise PartnerSdkError(f"HTTP {response.status} or unexpected URL while fetching {url}")
        return response.body()
    finally:
        # Playwright otherwise retains every ZIP until the browser closes.
        response.dispose()


def _wait_for_login(page, fetch, timeout=600):
    print("Sign in to Steamworks in the temporary window. Close it to cancel.", flush=True)
    page.goto(SOURCE_PAGE, wait_until="domcontentloaded")
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if page.is_closed():
            raise PartnerSdkError("Steamworks sign-in cancelled")
        try:
            html = fetch(SOURCE_PAGE, timeout=15)
            return parse_release_links(html.decode("utf-8-sig", errors="replace"))
        except PartnerSdkError:
            # Login pages can also arrive as HTTP 200. Only SDK links prove access.
            time.sleep(3)
    raise PartnerSdkError("timed out waiting for access to the Steamworks SDK download list")


@contextmanager
def _browser_context():
    """Keep Playwright optional and use a non-persistent profile for one command."""
    try:
        from playwright.sync_api import Error, sync_playwright
    except ImportError:
        raise PartnerSdkError("--login requires Playwright. Run python -m pip install playwright") from None

    try:
        with sync_playwright() as playwright:
            for channel in ("chrome", "msedge", None):
                try:
                    browser = playwright.chromium.launch(channel=channel, headless=False)
                    break
                except Error:
                    continue
            else:
                raise PartnerSdkError(
                    "cannot launch Chrome or Edge. Try python -m playwright install chromium"
                )
            try:
                yield browser.new_context(accept_downloads=False, no_viewport=True)
            finally:
                browser.close()
    except Error:
        # Playwright diagnostics can include request details. Keep them out of logs.
        raise PartnerSdkError("Steamworks browser session closed or request failed. Retry --login.") from None


@contextmanager
def browser_login():
    with _browser_context() as context:
        page = context.new_page()
        fetch = partial(_browser_bytes, context.request)
        releases = _wait_for_login(page, fetch)
        page.close()
        print(f"Signed in. Found {len(releases)} partner SDK archives.", flush=True)
        yield releases, fetch


def verify_zip(path, expected_sha=None, expected_bytes=None):
    path = Path(path)
    actual_bytes = path.stat().st_size
    if expected_bytes is not None and actual_bytes != expected_bytes:
        raise PartnerSdkError(
            f"{path.name}: expected {expected_bytes} bytes, got {actual_bytes}"
        )
    actual_sha = sha256_file(path)
    if expected_sha is not None and actual_sha != expected_sha:
        raise PartnerSdkError(f"{path.name}: SHA-256 does not match the inventory")
    try:
        with zipfile.ZipFile(path) as archive:
            bad = archive.testzip()
            if bad is not None:
                raise PartnerSdkError(f"{path.name}: CRC failure in {bad}")
    except zipfile.BadZipFile as error:
        raise PartnerSdkError(
            f"{path.name}: not a ZIP archive; the partner session may have "
            "returned the login page"
        ) from error
    return actual_sha


def select_releases(inventory, requested, include_all):
    releases = inventory["releases"]
    if include_all:
        return releases
    wanted = set(requested or [])
    by_label = {release["label"]: release for release in releases}
    if wanted:
        unknown = sorted(wanted - set(by_label))
        if unknown:
            raise PartnerSdkError("unknown SDK releases: " + ", ".join(unknown))
        return [release for release in releases if release["label"] in wanted]
    selected = []
    for release in releases:
        target = ZIPS / release["archive"]
        if target.is_file():
            try:
                verify_zip(target, release.get("sha256"), release.get("bytes"))
                continue
            except PartnerSdkError:
                pass
        selected.append(release)
    return selected


def _discover_releases(args):
    if args.login:
        with browser_login() as (releases, _):
            return releases
    if args.html_file:
        html = Path(args.html_file).read_text(encoding="utf-8-sig", errors="replace")
    else:
        cookie = resolve_cookie(args)
        if not cookie:
            raise PartnerSdkError(
                "refreshing the partner page needs an authenticated session: use --login, set "
                "STEAM_PARTNER_COOKIE, pass --cookie-file, or save the signed-in "
                "page and pass --html-file"
            )
        html = request_bytes(SOURCE_PAGE, cookie).decode("utf-8-sig", errors="replace")
    return parse_release_links(html)


def _previous_inventory():
    if not INVENTORY.exists():
        return {}
    # Do not silently treat an unreadable lockfile as empty: a later sync
    # --write-inventory would drop every reviewed historical PIN.
    return {
        release["archive"]: release
        for release in load_inventory(INVENTORY)["releases"]
    }


def _merge_discovered_inventory(discovered, previous, prune=False):
    releases = []
    discovered_archives = set()
    for release in discovered:
        discovered_archives.add(release["archive"])
        merged = dict(release)
        old = previous.get(release["archive"])
        if old:
            for key in ("bytes", "sha256", "headers"):
                if key in old:
                    merged[key] = old[key]
        releases.append(merged)
    if not prune:
        # A temporary absence from the live page must not silently delete a
        # verified PIN. Retired entries stay until an explicit --prune.
        for archive, old in previous.items():
            if archive not in discovered_archives:
                releases.append(dict(old))
    return {
        "schema": SCHEMA,
        "source": SOURCE_PAGE,
        "note": (
            "Archive lockfile generated from the authenticated partner download "
            "list; hashes allow a browser-downloaded or cookie-downloaded cache "
            "to be verified without checking credentials into the repository."
        ),
        "releases": sorted(releases, key=release_key),
    }


def refresh_inventory(args):
    discovered = _discover_releases(args)
    inventory = _merge_discovered_inventory(
        discovered, _previous_inventory(), prune=args.prune
    )
    releases = inventory["releases"]
    if args.write_inventory:
        unpinned = [
            release["label"]
            for release in releases
            if not release.get("sha256") or release.get("bytes") is None
        ]
        if unpinned:
            raise PartnerSdkError(
                "refusing to write a partially pinned inventory; use "
                "'partner-sdk sync --all --write-inventory' to download and pin "
                "these releases: " + ", ".join(unpinned)
            )
        write_json(INVENTORY, inventory)
    print(f"Partner download list contains {len(releases)} SDK archives.")
    for release in releases:
        print(f"  {release['label']:6} {release['archive']}")
    if args.write_inventory:
        print(f"Wrote {INVENTORY}")
    return inventory


def download_releases(args):
    inventory = load_inventory()
    selected = select_releases(inventory, args.version, args.all)
    ZIPS.mkdir(parents=True, exist_ok=True)
    if args.from_dir:
        source_dir = Path(args.from_dir).resolve()
        for release in selected:
            source = source_dir / release["archive"]
            target = ZIPS / release["archive"]
            if not source.is_file():
                print(f"MISSING {release['archive']} in {source_dir}", file=sys.stderr)
                if args.all:
                    raise PartnerSdkError(f"missing {release['archive']} in {source_dir}")
                continue
            verify_zip(source, release.get("sha256"), release.get("bytes"))
            if not target.exists() or sha256_file(target) != sha256_file(source):
                temporary = target.with_name(target.name + ".part")
                shutil.copy2(source, temporary)
                os.replace(temporary, target)
            print(f"STAGED {release['archive']}")
        return
    pending = []
    for release in selected:
        target = ZIPS / release["archive"]
        if target.is_file() and not args.force:
            try:
                verify_zip(target, release.get("sha256"), release.get("bytes"))
                print(f"CACHED {release['archive']}")
                continue
            except PartnerSdkError:
                pass
        pending.append(release)
    if not pending:
        return

    if args.login:
        with browser_login() as (discovered, fetch):
            available = {item["url"] for item in discovered}
            missing = [item["label"] for item in pending if item["url"] not in available]
            if missing:
                raise PartnerSdkError("missing from partner download list: " + ", ".join(missing))
            _download_archives(pending, fetch)
        return

    cookie = resolve_cookie(args)
    if not cookie:
        raise PartnerSdkError(
            "use --login, set STEAM_PARTNER_COOKIE, pass --cookie-file, "
            "or stage downloaded archives with --from-dir <Downloads>"
        )
    _download_archives(pending, partial(request_bytes, cookie=cookie))


def _download_archives(releases, fetch):
    for release in releases:
        target = ZIPS / release["archive"]
        print(f"DOWNLOAD {release['archive']}", flush=True)
        data = fetch(release["url"], timeout=300)
        temporary = target.with_name(target.name + ".part")
        try:
            temporary.write_bytes(data)
            digest = verify_zip(temporary, release.get("sha256"), release.get("bytes"))
            os.replace(temporary, target)
        except BaseException:
            temporary.unlink(missing_ok=True)
            raise
        print(f"STORED {release['archive']} {len(data)} bytes sha256={digest[:12]}...")


def _sync_inventory(args, previous, discovered, fetch):
    inventory = _merge_discovered_inventory(discovered, previous, prune=args.prune)
    selected = select_releases(inventory, args.version, args.all)
    pending = []
    for release in selected:
        target = ZIPS / release["archive"]
        if target.is_file():
            try:
                actual = verify_zip(
                    target, release.get("sha256"), release.get("bytes")
                )
            except PartnerSdkError:
                pending.append(release)
                continue
            release["bytes"] = target.stat().st_size
            release["sha256"] = actual
            continue
        pending.append(release)

    if pending:
        discovered_labels = {release["label"] for release in discovered}
        unlisted = [
            release["label"]
            for release in pending
            if release["label"] not in discovered_labels
        ]
        if unlisted:
            raise PartnerSdkError(
                "cannot download retained releases missing from the live partner "
                "list: "
                + ", ".join(unlisted)
                + "; restore their cached archives or run 'sync --prune --write-inventory' to drop them"
            )
        ZIPS.mkdir(parents=True, exist_ok=True)
        _download_archives(pending, fetch)
        for release in pending:
            target = ZIPS / release["archive"]
            actual = verify_zip(target, release.get("sha256"), release.get("bytes"))
            release["bytes"] = target.stat().st_size
            release["sha256"] = actual

    if args.write_inventory:
        unpinned = [
            release["label"]
            for release in inventory["releases"]
            if not release.get("sha256") or release.get("bytes") is None
        ]
        if unpinned:
            raise PartnerSdkError(
                "refusing to write a partially pinned inventory; download and "
                "select these releases first: " + ", ".join(unpinned)
            )
        write_json(INVENTORY, inventory)
        print(f"Wrote {INVENTORY} ({len(inventory['releases'])} releases).")
    print(
        f"Partner inventory: {len(inventory['releases'])} releases, "
        f"{len(selected)} selected, {len(pending)} downloaded."
    )
    return inventory


def sync_releases(args):
    previous = _previous_inventory()
    if args.login:
        with browser_login() as (discovered, fetch):
            return _sync_inventory(args, previous, discovered, fetch)
    cookie = resolve_cookie(args)
    if not cookie:
        raise PartnerSdkError(
            "syncing the partner download list needs an authenticated session: "
            "use --login, set STEAM_PARTNER_COOKIE, or pass --cookie-file"
        )
    html = request_bytes(SOURCE_PAGE, cookie).decode("utf-8-sig", errors="replace")
    discovered = parse_release_links(html)
    return _sync_inventory(
        args, previous, discovered, partial(request_bytes, cookie=cookie)
    )


def _replace_directory(staging, target):
    old = None
    if target.exists():
        old = target.with_name(target.name + ".old")
        if old.exists():
            shutil.rmtree(old)
        os.replace(target, old)
    try:
        os.replace(staging, target)
    except BaseException:
        if old is not None and old.exists():
            os.replace(old, target)
        raise
    if old is not None:
        shutil.rmtree(old, ignore_errors=True)


def extract_releases(args):
    inventory = load_inventory()
    selected = select_releases(inventory, args.version, args.all)
    EXTRACTED.mkdir(parents=True, exist_ok=True)
    for release in selected:
        archive_path = ZIPS / release["archive"]
        if not archive_path.is_file():
            if args.all:
                raise PartnerSdkError(f"archive not cached: {archive_path}")
            continue
        verify_zip(archive_path, release.get("sha256"), release.get("bytes"))
        target = EXTRACTED / release["label"]
        staging = Path(tempfile.mkdtemp(prefix=f".{release['label']}-", dir=EXTRACTED))
        header_names = []
        try:
            with zipfile.ZipFile(archive_path) as archive:
                for info in archive.infolist():
                    member = info.filename
                    if member.startswith("sdk/public/steam/") and member.count("/") == 3 and member.endswith(".h"):
                        name = member.rsplit("/", 1)[1]
                        if not re.fullmatch(r"[A-Za-z0-9_][A-Za-z0-9_.-]*\.h", name):
                            raise PartnerSdkError(f"{release['archive']}: unsafe header name {name!r}")
                        (staging / name).write_bytes(archive.read(info))
                        header_names.append(name)
                    elif member == "sdk/redistributable_bin/steam_api.dll":
                        (staging / "win32").mkdir(exist_ok=True)
                        (staging / "win32/steam_api.dll").write_bytes(archive.read(info))
                    elif member == "sdk/redistributable_bin/win64/steam_api64.dll":
                        (staging / "win64").mkdir(exist_ok=True)
                        (staging / "win64/steam_api64.dll").write_bytes(archive.read(info))
            if not any(name.startswith("isteam") for name in header_names):
                raise PartnerSdkError(f"{release['archive']}: no isteam*.h headers in public/steam")
            _replace_directory(staging, target)
        except BaseException:
            shutil.rmtree(staging, ignore_errors=True)
            raise
        print(f"EXTRACTED {release['label']} headers={len(header_names)} -> {target}")


def metadata_report(args):
    inventory = load_inventory()
    selected = select_releases(inventory, args.version, args.all)
    records = []
    missing = []
    for release in selected:
        archive_path = ZIPS / release["archive"]
        directory = EXTRACTED / release["label"]
        if not archive_path.is_file() or not directory.is_dir():
            missing.append(release["label"])
            continue
        digest = verify_zip(archive_path, release.get("sha256"), release.get("bytes"))
        archive_headers = {}
        archive_dlls = {}
        with zipfile.ZipFile(archive_path) as archive:
            for member in archive.namelist():
                if (
                    member.startswith("sdk/public/steam/")
                    and member.count("/") == 3
                    and member.endswith(".h")
                ):
                    name = member.rsplit("/", 1)[1]
                    if not re.fullmatch(r"[A-Za-z0-9_][A-Za-z0-9_.-]*\.h", name):
                        raise PartnerSdkError(
                            f"{release['archive']}: unsafe header name {name!r}"
                        )
                    archive_headers[name] = archive.read(member)
            for member, relative in (
                ("sdk/redistributable_bin/win64/steam_api64.dll", "win64/steam_api64.dll"),
                ("sdk/redistributable_bin/steam_api.dll", "win32/steam_api.dll"),
            ):
                try:
                    archive_dlls[relative] = archive.read(member)
                except KeyError:
                    continue
        extracted_headers = {
            path.name: path for path in directory.glob("*.h")
        }
        if set(extracted_headers) != set(archive_headers):
            raise PartnerSdkError(
                f"{release['label']}: extracted headers do not match {release['archive']}"
            )
        for name, data in archive_headers.items():
            if extracted_headers[name].read_bytes() != data:
                raise PartnerSdkError(
                    f"{release['label']}: extracted header {name} does not match "
                    f"{release['archive']}"
                )
        headers = sorted(archive_headers)
        warnings = []
        parsed = steam_sdk.parse_headers(release["label"], directory, headers, warnings)
        extracted_dlls = {
            path.relative_to(directory).as_posix(): path
            for path in directory.glob("*/*.dll")
        }
        if set(extracted_dlls) != set(archive_dlls):
            raise PartnerSdkError(
                f"{release['label']}: extracted DLLs do not match {release['archive']}"
            )
        dlls = {}
        for relative, data in sorted(archive_dlls.items()):
            path = extracted_dlls[relative]
            expected = hashlib.sha256(data).hexdigest()
            if path.stat().st_size != len(data) or sha256_file(path) != expected:
                raise PartnerSdkError(
                    f"{release['label']}: extracted {relative} does not match "
                    f"{release['archive']}"
                )
            dlls[relative] = {"bytes": len(data), "sha256": expected}
        records.append(
            {
                "label": release["label"],
                "archive": release["archive"],
                "archiveSha256": digest,
                "archiveBytes": archive_path.stat().st_size,
                "headers": {
                    name: steam_sdk.header_digest(archive_headers[name])
                    for name in headers
                },
                "dlls": dlls,
                "interfaces": sorted(parsed["interfaces"]),
                "warnings": warnings,
            }
        )
    if missing and args.all:
        raise PartnerSdkError("missing cached releases: " + ", ".join(missing))
    report = {
        "schema": PAGE_SCHEMA,
        "generatedBy": "tools/internal/partner_sdk.py metadata",
        "releases": records,
        "summary": {
            "releases": len(records),
            "archiveBytes": sum(record["archiveBytes"] for record in records),
            "headers": sum(len(record["headers"]) for record in records),
            "interfaces": sum(len(record["interfaces"]) for record in records),
            "uniqueInterfaces": len(
                {interface for record in records for interface in record["interfaces"]}
            ),
            "missing": missing,
        },
    }
    output = Path(args.output)
    write_json(output, report)
    print(
        f"Wrote {output}: {len(records)} releases, "
        f"{report['summary']['headers']} headers, "
        f"{report['summary']['uniqueInterfaces']} unique interface versions."
    )


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    subparsers = parser.add_subparsers(dest="command", required=True)

    def add_session(command_parser):
        source = command_parser.add_mutually_exclusive_group()
        source.add_argument("--login", action="store_true", help="Open a temporary Steamworks sign-in window")
        source.add_argument("--cookie-file", help="Netscape cookie jar or raw Cookie header")
        return source

    refresh = subparsers.add_parser("refresh", help="Read the authenticated partner list")
    add_session(refresh).add_argument("--html-file", help="Previously saved partner downloads page")
    refresh.add_argument("--write-inventory", action="store_true")
    refresh.add_argument(
        "--prune",
        action="store_true",
        help="Drop previously pinned releases that are missing from the live list",
    )
    refresh.set_defaults(func=refresh_inventory)

    def add_selection(command_parser):
        command_parser.add_argument("--all", action="store_true", help="Select every inventory release")
        command_parser.add_argument("--version", action="append", default=[], metavar="LABEL")

    download = subparsers.add_parser("download", help="Download or stage signed-in browser archives")
    add_selection(download)
    add_session(download).add_argument("--from-dir", help="Directory holding archives downloaded by the browser")
    download.add_argument("--force", action="store_true")
    download.set_defaults(func=download_releases)

    sync = subparsers.add_parser(
        "sync",
        help="Discover live releases, sync the inventory and download missing archives",
    )
    add_selection(sync)
    add_session(sync)
    sync.add_argument(
        "--write-inventory",
        action="store_true",
        help="Write discovered releases and verified archive hashes to the inventory",
    )
    sync.add_argument(
        "--prune",
        action="store_true",
        help="Drop previously pinned releases that are missing from the live list",
    )
    sync.set_defaults(func=sync_releases)

    extract = subparsers.add_parser("extract", help="Extract headers and API DLLs from cached archives")
    add_selection(extract)
    extract.set_defaults(func=extract_releases)

    report = subparsers.add_parser("metadata", help="Hash and parse cached SDKs into a metadata report")
    add_selection(report)
    report.add_argument("--output", type=Path, default=REPORT)
    report.set_defaults(func=metadata_report)

    args = parser.parse_args(argv)
    try:
        args.func(args)
    except PartnerSdkError as error:
        print(f"ERROR: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
