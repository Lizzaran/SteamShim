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
from unittest.mock import Mock, patch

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


def check_browser_login(release, archive_path):
    """Exercise sign-in and download without installing Playwright or contacting Valve."""
    page = Mock()
    page.is_closed.return_value = False
    client = Mock()
    context = SimpleNamespace(new_page=lambda: page, request=client)
    source = partner_sdk.SOURCE_PAGE
    archive = archive_path.read_bytes()
    html = f'<a href="{release["url"]}">Download</a>'.encode()

    def response(url, status, data=b""):
        result = Mock(url=url, status=status)
        result.body.return_value = data
        return result

    redirect = response(source, 302)
    signed_out = response(source, 200, b"<html>sign in</html>")
    signed_in = response(source, 200, html)
    download = response(release["url"], 200, archive)
    client.get.side_effect = [redirect, signed_out, signed_in, download]
    with (
        contextlib.redirect_stdout(io.StringIO()),
        patch.object(partner_sdk, "_browser_context", return_value=contextlib.nullcontext(context)) as launch,
        patch.object(partner_sdk, "resolve_cookie", side_effect=AssertionError("unexpected cookie access")),
        patch.object(partner_sdk.time, "sleep") as sleep,
    ):
        command = ["download", "--login", "--all"]
        require(partner_sdk.main(command) == 0, "reuse a verified SDK without login")
        launch.assert_not_called()
        archive_path.write_bytes(b"corrupt")
        require(partner_sdk.main(command) == 0 and archive_path.read_bytes() == archive, "repair archive")
        launch.assert_called_once()
        page.goto.assert_called_once_with(source, wait_until="domcontentloaded")
        page.close.assert_called_once()
        require(sleep.call_count == 2, "wait for the authenticated download list")
        client.get.assert_called_with(release["url"], max_redirects=0, timeout=300000)
        for result in (redirect, signed_out, signed_in, download):
            result.dispose.assert_called_once()

        client.get.side_effect = [signed_in]
        require(
            partner_sdk.main(["sync", "--version", "9.99", "--login"]) == 0,
            "sync with interactive login and an already verified archive",
        )

        client.get.side_effect = [signed_in]
        require(partner_sdk.main(["refresh", "--login"]) == 0, "refresh with interactive login")
        client.get.side_effect = [signed_in, response(release["url"], 302)]
        with contextlib.redirect_stderr(io.StringIO()) as errors:
            require(partner_sdk.main(command + ["--force"]) == 1, "reject archive redirect")
        require("HTTP 302" in errors.getvalue(), "report archive redirect")
        unlisted = response(source, 200, b'<a href="/downloads/steamworks_sdk_100.zip">old</a>')
        client.get.side_effect = [unlisted]
        with contextlib.redirect_stderr(io.StringIO()) as errors:
            require(partner_sdk.main(command + ["--force"]) == 1, "reject unlisted archive")
        require("missing from partner download list" in errors.getvalue(), "report missing SDK")
        require(archive_path.read_bytes() == archive, "failed download preserves verified cache")
        attempts = iter((partner_sdk.PartnerSdkError("transient login fetch"), html))

        def flaky_fetch(*args, **kwargs):
            value = next(attempts)
            if isinstance(value, Exception):
                raise value
            return value

        require(
            len(partner_sdk._wait_for_login(page, flaky_fetch, timeout=1)) == 1,
            "login polling retries a transient fetch error",
        )
        page.is_closed.return_value = True
        expect_error(lambda: partner_sdk._wait_for_login(page, None), "cancelled")
        expect_error(lambda: partner_sdk._wait_for_login(page, None, timeout=0), "timed out")

    client.get.reset_mock()
    expect_error(lambda: partner_sdk._browser_bytes(client, "https://evil.example/"), "outside")
    client.get.assert_not_called()
    redirect = response(source, 302)
    redirect.headers = {
        "location": "https://partner.steamgames.com?goto=%2Fdownloads%2Flist"
    }
    normalized = response(
        "https://partner.steamgames.com?goto=%2Fdownloads%2Flist", 200, html
    )
    normalized.url = "https://partner.steamgames.com/?goto=%2Fdownloads%2Flist"
    client.get.side_effect = [redirect, normalized]
    require(
        partner_sdk._browser_bytes(client, source) == html,
        "same-origin list redirects tolerate Playwright URL normalization",
    )
    second_hop = response(
        "https://partner.steamgames.com?goto=%2Fdownloads%2Flist", 302
    )
    second_hop.headers = {"location": "/?goto=%2Fdownloads%2Flist"}
    final = response("https://partner.steamgames.com/?goto=%2Fdownloads%2Flist", 200, html)
    client.get.side_effect = [redirect, second_hop, final]
    require(
        partner_sdk._browser_bytes(client, source) == html,
        "same-origin list redirect chains are followed",
    )
    with (
        contextlib.redirect_stdout(io.StringIO()),
        patch.object(partner_sdk, "request_bytes", return_value=archive) as fetch,
        patch.object(partner_sdk, "resolve_cookie", return_value="fake-session"),
    ):
        require(partner_sdk.main(["download", "--all", "--force"]) == 0, "cookie download")
        fetch.assert_called_once_with(release["url"], cookie="fake-session", timeout=300)


def check_sync_inventory():
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory)
        zips = root / "zips"
        zips.mkdir()
        inventory_path = root / "partner-releases.json"

        retired_archive = zips / "steamworks_sdk_160.zip"
        make_archive(
            retired_archive,
            {"sdk/public/steam/isteamretired.h": "class ISteamRetired { public: virtual void Ping() = 0; };\n"},
        )
        retired_bytes = retired_archive.read_bytes()
        retired_sha = hashlib.sha256(retired_bytes).hexdigest()
        old_archive = zips / "steamworks_sdk_165.zip"
        make_archive(
            old_archive,
            {"sdk/public/steam/isteamold.h": "class ISteamOld { public: virtual void Ping() = 0; };\n"},
        )
        old_bytes = old_archive.read_bytes()
        old_sha = hashlib.sha256(old_bytes).hexdigest()
        inventory_path.write_text(
            json.dumps(
                {
                    "schema": partner_sdk.SCHEMA,
                    "source": partner_sdk.SOURCE_PAGE,
                    "note": "test inventory",
                    "releases": [
                        {
                            "label": "1.60",
                            "archive": retired_archive.name,
                            "url": "https://partner.steamgames.com/downloads/"
                            + retired_archive.name,
                            "bytes": len(retired_bytes),
                            "sha256": retired_sha,
                        },
                        {
                            "label": "1.65",
                            "archive": old_archive.name,
                            "url": "https://partner.steamgames.com/downloads/"
                            + old_archive.name,
                            "bytes": len(old_bytes),
                            "sha256": old_sha,
                        }
                    ],
                }
            )
            + "\n",
            encoding="utf-8",
        )

        new_archive = root / "steamworks_sdk_166.zip"
        make_archive(
            new_archive,
            {"sdk/public/steam/isteamnew.h": "class ISteamNew { public: virtual void Ping() = 0; };\n"},
        )
        new_bytes = new_archive.read_bytes()
        new_sha = hashlib.sha256(new_bytes).hexdigest()
        html = (
            '<a href="/downloads/steamworks_sdk_165.zip">old</a>'
            '<a href="/downloads/steamworks_sdk_166.zip">new</a>'
        ).encode()

        def fetch(url, cookie=None, timeout=None):
            if url == partner_sdk.SOURCE_PAGE:
                return html
            if url.endswith("/steamworks_sdk_166.zip"):
                return new_bytes
            if url.endswith("/steamworks_sdk_165.zip"):
                return old_bytes
            raise AssertionError(f"unexpected request for {url}")

        with (
            patch.object(partner_sdk, "INVENTORY", inventory_path),
            patch.object(partner_sdk, "ZIPS", zips),
            patch.object(partner_sdk, "resolve_cookie", return_value="fake-session"),
            patch.object(partner_sdk, "request_bytes", side_effect=fetch),
            contextlib.redirect_stdout(io.StringIO()),
        ):
            original = inventory_path.read_text(encoding="utf-8")
            with contextlib.redirect_stderr(io.StringIO()) as errors:
                require(
                    partner_sdk.main(["refresh", "--write-inventory"]) == 1,
                    "refresh must not write an inventory with unpinned releases",
                )
            require(
                "refusing to write a partially pinned inventory" in errors.getvalue()
                and inventory_path.read_text(encoding="utf-8") == original,
                "a refused refresh leaves the lockfile untouched",
            )
            require(
                partner_sdk.main(["sync", "--all", "--write-inventory"]) == 0,
                "sync must discover, download and pin the live inventory",
            )
            written = json.loads(inventory_path.read_text(encoding="utf-8"))
            (zips / "steamworks_sdk_165.zip").write_bytes(b"corrupt")
            require(
                partner_sdk.main(["sync", "--write-inventory"]) == 0,
                "default sync must repair a corrupt cached archive",
            )
            require(
                (zips / "steamworks_sdk_165.zip").read_bytes() == old_bytes,
                "default sync did not restore the corrupt cached archive",
            )
            require(
                partner_sdk.main(
                    ["sync", "--all", "--write-inventory", "--prune"]
                )
                == 0,
                "prune must be an explicit sync operation",
            )
            pruned = json.loads(inventory_path.read_text(encoding="utf-8"))
            retained = json.loads(inventory_path.read_text(encoding="utf-8"))
            retained["releases"].append(
                {
                    "label": "1.59",
                    "archive": "steamworks_sdk_159.zip",
                    "url": "https://partner.steamgames.com/downloads/"
                    + "steamworks_sdk_159.zip",
                    "bytes": 1,
                    "sha256": "2" * 64,
                }
            )
            inventory_path.write_text(
                json.dumps(retained, indent=2) + "\n", encoding="utf-8"
            )
            with contextlib.redirect_stderr(io.StringIO()) as errors:
                require(
                    partner_sdk.main(["sync", "--all", "--write-inventory"]) == 1,
                    "sync must not download a retained release missing from the live list",
                )
            require(
                "missing from the live partner list" in errors.getvalue()
                and "1.59" in errors.getvalue()
                and "--prune --write-inventory" in errors.getvalue(),
                "the unlisted retained release is reported",
            )
            malformed = json.loads(inventory_path.read_text(encoding="utf-8"))
            for key, value in (("sha256", 123), ("bytes", True)):
                bad = json.loads(json.dumps(malformed))
                bad["releases"][-1][key] = value
                bad_text = json.dumps(bad, indent=2) + "\n"
                inventory_path.write_text(bad_text, encoding="utf-8")
                with contextlib.redirect_stderr(io.StringIO()) as errors:
                    require(
                        partner_sdk.main(["sync", "--all", "--write-inventory"]) == 1,
                        f"sync must reject a malformed {key} value",
                    )
                require(
                    inventory_path.read_text(encoding="utf-8") == bad_text
                    and errors.getvalue().startswith("ERROR: ")
                    and "invalid" in errors.getvalue(),
                    f"a malformed {key} value is reported without being replaced",
                )
            for corrupt in ('{"schema":"unsupported"}', "{"):
                inventory_path.write_text(corrupt, encoding="utf-8")
                with contextlib.redirect_stderr(io.StringIO()) as errors:
                    require(
                        partner_sdk.main(["sync", "--all", "--write-inventory"]) == 1,
                        "sync must not replace an unreadable lockfile",
                    )
                require(
                    inventory_path.read_text(encoding="utf-8") == corrupt
                    and errors.getvalue().startswith("ERROR: "),
                    "an unreadable lockfile is preserved instead of being replaced",
                )

        by_label = {item["label"]: item for item in written["releases"]}
        require(
            sorted(by_label) == ["1.60", "1.65", "1.66"]
            and by_label["1.60"]["sha256"] == retired_sha
            and by_label["1.60"]["bytes"] == len(retired_bytes)
            and by_label["1.65"]["sha256"] == old_sha
            and by_label["1.65"]["bytes"] == len(old_bytes)
            and by_label["1.66"]["sha256"] == new_sha
            and by_label["1.66"]["bytes"] == len(new_bytes),
            "sync must preserve retired and cached hashes and pin the new archive",
        )
        require(
            sorted(item["label"] for item in pruned["releases"]) == ["1.65", "1.66"],
            "prune must remove only releases absent from the live list",
        )
        require(
            (zips / "steamworks_sdk_166.zip").read_bytes() == new_bytes,
            "sync must store the downloaded archive in the cache",
        )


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
        # Sync preserves retired pins unless --prune is explicit; this catches
        # a truncated lockfile while still allowing new releases to be added.
        len(checked_in["releases"]) >= 66
        and all(len(item.get("sha256", "")) == 64 for item in checked_in["releases"])
        and all(isinstance(item.get("bytes"), int) for item in checked_in["releases"]),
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
        partner_sdk.load_inventory = lambda path=None: inventory
        try:
            check_browser_login(inventory["releases"][0], archive_path)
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
            original_header = (target / "isteamtest.h").read_bytes()
            (target / "isteamtest.h").write_bytes(b"tampered")
            expect_error(
                lambda: partner_sdk.metadata_report(
                    SimpleNamespace(
                        version=["9.99"],
                        all=False,
                        output=root / "tampered-headers.json",
                    )
                ),
                "extracted header",
            )
            (target / "isteamtest.h").write_bytes(original_header)
            (target / "win64/steam_api64.dll").write_bytes(b"tampered")
            expect_error(
                lambda: partner_sdk.metadata_report(
                    SimpleNamespace(
                        version=["9.99"],
                        all=False,
                        output=root / "tampered.json",
                    )
                ),
                "does not match",
            )
            (target / "win64/steam_api64.dll").write_bytes(b"fake-win64")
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

    check_sync_inventory()
    print("PASS: partner SDK inventory, interactive login, cookie selection, validation and cache checks")


if __name__ == "__main__":
    main()
