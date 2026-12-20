#!/usr/bin/env python3
"""Offline checks for the partner portal inventory and archive cache tools."""

import contextlib
import hashlib
import io
import json
import sys
import tempfile
import urllib.request
import zipfile
from pathlib import Path
from types import SimpleNamespace

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools/internal"))

import partner_sdk  # noqa: E402


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def expect_error(action, fragment):
    try:
        action()
    except partner_sdk.PartnerSdkError as error:
        require(fragment in str(error), f"expected {fragment!r} in {error!r}")
        return
    raise AssertionError(f"expected PartnerSdkError containing {fragment!r}")


def make_archive(path, members):
    with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED) as archive:
        for name, content in members.items():
            archive.writestr(name, content)


def main():
    require(
        partner_sdk.label_from_archive("steamworks_sdk_100.zip") == "1.00"
        and partner_sdk.label_from_archive("steamworks_sdk_158a.zip") == "1.58a"
        and partner_sdk.archive_from_label("1.65") == "steamworks_sdk_165.zip",
        "archive/label conversion",
    )
    expect_error(
        lambda: partner_sdk.label_from_archive("../steamworks_sdk_165.zip"),
        "not a Steamworks SDK archive name",
    )

    html = """
    <a href="/downloads/steamworks_sdk_165.zip">latest</a>
    <a href="https://partner.steamgames.com/downloads/steamworks_sdk_158a.zip">old</a>
    <a href="/downloads/steamworks_sdk_165.zip">duplicate</a>
    <a href="https://evil.example/downloads/steamworks_sdk_999.zip">other host</a>
    <a href="http://partner.steamgames.com/downloads/steamworks_sdk_999.zip">downgrade</a>
    <a href="/downloads/not_an_sdk.zip">unrelated</a>
    """
    releases = partner_sdk.parse_release_links(html)
    require(
        [(item["label"], item["archive"]) for item in releases]
        == [
            ("1.58a", "steamworks_sdk_158a.zip"),
            ("1.65", "steamworks_sdk_165.zip"),
        ],
        releases,
    )
    require(
        all(item["url"].startswith("https://partner.steamgames.com/downloads/") for item in releases),
        releases,
    )
    expect_error(
        lambda: partner_sdk.parse_release_links("<html><body>signed out</body></html>"),
        "no Steamworks SDK archive links",
    )

    checked_in = partner_sdk.load_inventory()
    require(
        len(checked_in["releases"]) == 66
        and all(len(item["sha256"]) == 64 for item in checked_in["releases"]),
        "checked-in partner archive lockfile",
    )

    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        cookie_jar = root / "cookies.txt"
        cookie_jar.write_text(
            "# Netscape HTTP Cookie File\n"
            "#HttpOnly_.steamgames.com\tTRUE\t/\tTRUE\t0\tsteamLoginSecure\tfake-session\n"
            "example.com\tFALSE\t/\tFALSE\t0\tother\tignore-me\n",
            encoding="utf-8",
        )
        header = partner_sdk.cookie_header_from_file(cookie_jar)
        require(
            "steamLoginSecure=fake-session" in header and "other" not in header,
            "Netscape cookie selection",
        )
        raw_cookie = root / "raw-cookie.txt"
        raw_cookie.write_text("Cookie: a=b; c=d\n", encoding="utf-8")
        require(
            partner_sdk.cookie_header_from_file(raw_cookie) == "a=b; c=d",
            "raw Cookie header",
        )
        request = urllib.request.Request(
            "https://partner.steamgames.com/downloads/list",
            headers={"Cookie": "fake-session"},
        )
        redirects = partner_sdk._SafePartnerRedirectHandler()
        for target in (
            "http://partner.steamgames.com/downloads/list",
            "https://evil.example/downloads/steamworks_sdk_165.zip",
            "https://partner.steamgames.com@evil.example/downloads/steamworks_sdk_165.zip",
        ):
            expect_error(
                lambda target=target: redirects.redirect_request(
                    request, None, 302, "Found", {}, target
                ),
                "refusing redirect",
            )
        same_origin = redirects.redirect_request(
            request,
            None,
            302,
            "Found",
            {},
            "https://partner.steamgames.com/downloads/steamworks_sdk_165.zip",
        )
        require(
            same_origin.full_url.endswith("/steamworks_sdk_165.zip")
            and same_origin.get_header("Cookie") == "fake-session",
            "same-origin redirect keeps the authenticated request",
        )

        zips = root / "zips"
        extracted = root / "extracted"
        zips.mkdir()
        archive_path = zips / "steamworks_sdk_999.zip"
        make_archive(
            archive_path,
            {
                "sdk/public/steam/isteamtest.h": (
                    '#define STEAMTEST_INTERFACE_VERSION "SteamTest001"\n'
                    "class ISteamTest { public: virtual int Ping() = 0; };\n"
                ),
                "sdk/public/steam/steamtypes.h": "// support header\n",
                "sdk/public/steam/../../outside.h": "// ignored\n",
                "sdk/redistributable_bin/steam_api.dll": b"fake-win32",
                "sdk/redistributable_bin/win64/steam_api64.dll": b"fake-win64",
            },
        )
        checksum = hashlib.sha256(archive_path.read_bytes()).hexdigest()
        inventory = {
            "schema": partner_sdk.SCHEMA,
            "releases": [
                {
                    "label": "9.99",
                    "archive": archive_path.name,
                    "url": "https://partner.steamgames.com/downloads/" + archive_path.name,
                    "bytes": archive_path.stat().st_size,
                    "sha256": checksum,
                }
            ],
        }
        require(
            partner_sdk.verify_zip(archive_path, checksum) == checksum,
            "archive verification",
        )
        expect_error(
            lambda: partner_sdk.verify_zip(archive_path, "0" * 64),
            "SHA-256 does not match",
        )
        html_path = zips / "not-a-zip.zip"
        html_path.write_text("<html>login</html>", encoding="utf-8")
        expect_error(
            lambda: partner_sdk.verify_zip(html_path),
            "not a ZIP archive",
        )

        original = (
            partner_sdk.ZIPS,
            partner_sdk.EXTRACTED,
            partner_sdk.load_inventory,
        )
        partner_sdk.ZIPS = zips
        partner_sdk.EXTRACTED = extracted
        partner_sdk.load_inventory = lambda: inventory
        try:
            with contextlib.redirect_stdout(io.StringIO()):
                partner_sdk.extract_releases(
                    SimpleNamespace(version=["9.99"], all=False)
                )
            target = extracted / "9.99"
            require(
                sorted(path.name for path in target.glob("*.h"))
                == ["isteamtest.h", "steamtypes.h"]
                and (target / "win32/steam_api.dll").read_bytes() == b"fake-win32"
                and (target / "win64/steam_api64.dll").read_bytes()
                == b"fake-win64"
                and not (root / "outside.h").exists(),
                "safe archive extraction",
            )
            report_path = root / "releases.json"
            with contextlib.redirect_stdout(io.StringIO()):
                partner_sdk.metadata_report(
                    SimpleNamespace(
                        version=["9.99"], all=False, output=report_path
                    )
                )
            report = json.loads(report_path.read_text(encoding="utf-8"))
            record = report["releases"][0]
            require(
                report["summary"]["releases"] == 1
                and record["label"] == "9.99"
                and record["interfaces"] == ["ISteamTest001"]
                and record["archiveSha256"] == checksum
                and record["dlls"]["win64/steam_api64.dll"]["bytes"] == 10,
                report,
            )
        finally:
            partner_sdk.ZIPS, partner_sdk.EXTRACTED, partner_sdk.load_inventory = original

    print("PASS: partner SDK inventory, cookie selection, validation and cache checks")


if __name__ == "__main__":
    main()
