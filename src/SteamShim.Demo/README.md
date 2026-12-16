# Solar Run

Ein kleines C#-Spiel für Windows x64. Sammle mit dem Schiff alle Kristalle möglichst schnell.
Die Zeit läuft ab der ersten Bewegung. Das Spiel pausiert, wenn das Steam-Overlay offen ist
oder das Fenster den Fokus verliert.

| Eingabe | Aktion |
| --- | --- |
| WASD oder Pfeiltasten | Fliegen |
| R | Strecke neu starten |
| Tab | Zwischen Sunset Ridge (8 Kristalle) und Aurora Pass (12 Kristalle, DLC) wechseln |
| F2 oder „Freunde öffnen“ | Steam-Freundesliste im Overlay aufrufen |
| F3 oder „Windows-Details“ | Zwischen der allgemeinen Diagnose und den einzelnen Windows-Richtlinien wechseln |
| Umschalt + Tab | Steam-Overlay umschalten, sofern das Standardkürzel eingestellt ist |
| Esc | Beenden |

## Lokal starten

Steam starten und anmelden. Die Demo benötigt eine OpenGL-fähige Grafikkarte. Für den Build
die .NET-Version aus `global.json` und die C++-Buildtools von Visual Studio installieren.
Die folgenden Befehle laufen vom Repository-Stamm mit PowerShell 7 auf Windows x64.

```powershell
./build-release.ps1 Demo
./artifacts/demo/SteamShim.Demo.exe
```

Der Befehl baut nur die Demo mit App-ID 480. Er prüft die Paketdateien und die Signatur
auch dann, wenn die EXE vom letzten Build wiederverwendet wird. Für den Build muss
Steam nicht laufen. Das Verzeichnis `release/` bleibt unverändert.

| Option | Wirkung |
| --- | --- |
| `Demo -Check` | Führt zusätzlich die Offline-Tests des Spiels aus. |
| `Demo -Clean` | Kompiliert mit frischen Zwischendateien und einem neuen Schlüsselpaar. |
| `Demo -Zip` | Packt ausschließlich die sechs Spieldateien in `artifacts/SteamShim.Demo-win-x64.zip`. |

Die Optionen sind kombinierbar. Der Schnelltest vergleicht SHA-256-Werte der Projektdateien,
der Build-Einstellungen, des öffentlichen Schlüssels und der Paketdateien. Er berücksichtigt
auch die SDK-Version und den Git-Stand. Bei Änderungen wird das Spiel vor dem Austausch in
einem temporären Ordner veröffentlicht und geprüft. Nach einem Wechsel der lokal installierten
C++-Toolchain empfiehlt sich `Demo -Clean`.

Der Release-Publish optimiert die Dateigröße und lässt die PDB und die Importbibliothek
aus dem Paket. Im Publish-Ordner gehören EXE,
`.exe.sha256`, `.exe.sig`, `raylib.dll`, `steam_api64.dll` und bei App 480 auch
`steam_appid.txt` zusammen. Für das Spielen ist keine separate .NET-Installation nötig.
Die beiden Entwicklungsbefehle `dotnet build` und `dotnet run` verwenden einen separaten
verwalteten Build mit mitgelieferter Runtime. Für diesen Build melden EXE-Prüfsumme und
Signatur jeweils `development`. Das Verzeichnis `native-build` enthält nur Zwischenergebnisse.

Die Demo hat keine Abhängigkeit von SteamShim, seinem Loader oder seinem Overlay. Sie ruft die
flache Steamworks-API der Valve-DLL direkt auf. Das Paket `Facepunch.Steamworks.Native` liefert
die native Bibliothek. Für x64 heißt sie `steam_api64.dll`. Die Signatur lässt sich so prüfen.

```powershell
Get-AuthenticodeSignature ./artifacts/demo/steam_api64.dll |
    Format-List Status, SignerCertificate
```

## Lizenzen und DLC

Standardmäßig läuft die Demo mit Valves Beispiel-App Spacewar (480) und der Test-DLC-ID 110902.
Steam kann deshalb Spacewar im Spielerstatus anzeigen. Die öffentliche Test-ID belegt keine
eigene kommerzielle Spiellizenz. Aurora Pass ist eine eingebaute zweite Strecke mit eigener
Farbpalette und anderem Kristallmuster. Sie ist nur mit positivem Lizenz- und Installationsstatus
verfügbar. Die Demo kauft, installiert und aktiviert keinen DLC.

- Beim interaktiven Start ruft die Demo `SteamAPI_RestartAppIfNecessary` auf. Die lokale
  `steam_appid.txt` für 480 deaktiviert den Neustart gemäß [Valve-Dokumentation](https://partner.steamgames.com/doc/sdk/api#SteamAPI_RestartAppIfNecessary).
  Die Datei muss genau die ASCII-Ziffern `480` enthalten, optional mit LF oder CRLF am Ende.
  Zusätzliche Leerzeichen, BOM und UTF-16 werden abgewiesen.
- Nach `SteamAPI_InitFlat` müssen die laufende App-ID, `BIsSubscribed()` und
  `BIsSubscribedApp(Spiel-ID)` passen. Spieler und Lizenzinhaber müssen von Steam bestätigt
  werden. Die Demo prüft das Format der beiden SteamIDs für persönliche Konten und verlangt
  dasselbe Steam-Universum. Ein abweichender [Lizenzinhaber](https://partner.steamgames.com/doc/api/ISteamApps#GetAppOwner)
  ist bei bestätigter Familienfreigabe zulässig. Die fremde SteamID wird nicht gespeichert.
  Eine [zeitlich begrenzte Testversion](https://partner.steamgames.com/doc/api/ISteamApps#BIsTimedTrial)
  wird gesperrt, sobald die gemeldete Spielzeit die erlaubte Zeit erreicht.
  Die Demo akzeptiert eine vom Client bestätigte Lizenz auch im Offline-Modus.
- Die DLC-Freigabe benötigt zusätzlich `BIsSubscribedApp(DLC-ID)` und
  [`BIsDlcInstalled(DLC-ID)`](https://partner.steamgames.com/doc/api/ISteamApps#BIsDlcInstalled).
  Die Demo aktualisiert die Werte einmal pro Sekunde und zusätzlich beim Empfang von
  [Lizenzänderungen](https://partner.steamgames.com/doc/api/ISteamUser#LicensesUpdated_t)
  und [DLC-Installationen](https://partner.steamgames.com/doc/api/ISteamApps#DlcInstalled_t).
  Die Meldung löst eine neue Abfrage aus. Erst deren Ergebnis entscheidet über die Freigabe.
  Eine verlorene Freigabe setzt den betroffenen Lauf zurück.
- Die erste gültige Spiellizenz bindet den Lauf an das angemeldete Konto. Nach einem
  Kontowechsel oder einem [Kommunikationsfehler mit dem lokalen Steam-Client](https://partner.steamgames.com/doc/api/ISteamUser#IPCFailure_t)
  verwirft das Spiel die Lizenzdaten und verlangt einen Neustart. Der normale Steam-Offlinemodus
  bleibt nutzbar.
- Die API wird vor OpenGL initialisiert. Die [Overlay-Ereignisse](https://partner.steamgames.com/doc/features/overlay)
  verarbeitet die Demo in jedem Frame per Manual Dispatch.

Für eine eigene Steamworks-App die beiden IDs beim Publish setzen. Das Zielverzeichnis
sollte neu sein. Die Demo verweigert bei einer eigenen App-ID den Start mit einer
zurückgebliebenen `steam_appid.txt`. Der Befehl erzeugt ausschließlich lokale Dateien.

```powershell
dotnet publish src/SteamShim.Demo -c Release -r win-x64 -o artifacts/demo-partner `
    -p:SteamAppId=$meineAppId -p:SteamDlcId=$meineDlcId
```

## Automatische Tests

Die Offline-Tests laufen ohne Steam und ohne Fenster. Jeder Test hat einen eigenen
temporären Ordner. MSTest, der Konsolenbefehl und der Windows-Workflow führen dieselben
Fälle aus. Dazu gehören Lizenzwechsel, Ablaufzeiten, beide Strecken, Pausen, CLI-Optionen,
JSON-Berichte und Dateisignaturen.

```powershell
# Alle Fälle oder einen einzelnen Test ausführen
dotnet test tests/SteamShim.Demo.Tests -c Release
dotnet test tests/SteamShim.Demo.Tests -c Release --filter Name=TrialExpiresExactlyAtTheLimit

# Maschinenlesbares Ergebnis mit einem Eintrag pro Testfall
dotnet test tests/SteamShim.Demo.Tests -c Release --logger "trx;LogFileName=demo.trx"

# Dieselben Tests als Konsolenprogramm mit Anzahl der Prüfungen
dotnet run --project tests/SteamShim.Demo.Tests -c Release

# Offline-Tests und NativeAOT-Paket zusammen prüfen
./build-release.ps1 Demo -Check

# Nur das bereits veröffentlichte Paket prüfen
./tests/SteamShim.Demo.Tests/Check-Publish.ps1

# Die folgenden Befehle setzen einen laufenden Steam-Client voraus.
# Den echten Steam-Client ohne Spielfenster abfragen
$demo = './artifacts/demo/SteamShim.Demo.exe'
$state = & $demo --probe --report artifacts/demo-state.json | ConvertFrom-Json
$state.status
$state.steam.appLicensed
$state.steam.ownLicense
$state.steam.trial
$state.steam.dlcStatus
$state.dlcUnlocked
$state.integrity.signature
$state.integrity.failure
$state.integrity.windows
$state.licenseChecks
$state.licenseEvents

# Fenster starten, Overlay anfordern und einen lokalen Bericht schreiben
& $demo --seconds 8 --open-overlay --report artifacts/demo-window.json | Out-Null

# Lizenz, DLC-Status, Overlay-Ereignis und PNG-Aufnahme prüfen
./tests/SteamShim.Demo.Tests/Check-Publish.ps1 -LiveOverlay
```

Der Pakettest startet temporäre Kopien der EXE mit ungültigen oder fehlenden Dateien.
Er vergleicht den Exitcode mit dem JSON-Status und prüft, ob die Ausgabe auf stdout mit
der Berichtsdatei übereinstimmt. Mit `-LiveOverlay` läuft anschließend das veröffentlichte
Spiel acht Sekunden. Der Test löscht seinen Bericht und die PNG-Aufnahme beim Aufräumen.

`--probe` gibt ein JSON-Objekt auf stdout aus und öffnet kein Fenster. Bei einer eigenen
App fordert der Test keinen Neustart über Steam an. Die Verfügbarkeit des Overlays
lässt sich zuverlässig erst im gerenderten Fenster prüfen. Die Steam-Bibliothek kann eigene
Meldungen auf stderr schreiben.

`--report DATEI.json` ersetzt die lokale Datei während des Spiels etwa zweimal pro Sekunde
und liefert beim Beenden einen letzten Stand. Relative Pfade beziehen sich auf das
Aufrufverzeichnis. `--seconds 1..3600` begrenzt die Laufzeit des Fensters.
`--capture DATEI.png` speichert einmalig das Spielfenster. `--open-overlay` fordert einmalig
die Freundesliste an, sobald das Overlay bereit ist. Diese drei Optionen brauchen ein Fenster.

**Datenschutz** – Der Bericht und Bildschirmaufnahmen können den Spielernamen und die
SteamID enthalten. Die Demo versendet diese Dateien nicht.

Das JSON enthält `schemaVersion: 1`. Die SteamID ist ein String, um Rundungsfehler zu vermeiden.
Ohne erfolgreiche Abfrage ist `steam` gleich `null`. `overlayRequested` zeigt den Aufruf an,
`overlayEvents` zählt tatsächliche Zustandswechsel und `overlayActive` zeigt den aktuellen Zustand.
Für die Zusatzstrecke separat `dlcUnlocked` prüfen. Wenn die Abfrage erfolgreich war,
liefert `steam.dlcStatus` den Grund als `baseGameLocked`, `notLicensed`, `notInstalled` oder `ready`.
Die Zähler `licenseChecks` und `licenseEvents` zeigen die Anzahl der Lizenzabfragen und der
eingegangenen Lizenz- und DLC-Meldungen. Mehrere Meldungen pro Frame führen zu einer Abfrage.
`integrity.failure` enthält den ersten Sperrgrund oder bei erfolgreicher Prüfung `null`.

| Exitcode | Bedeutung |
| --- | --- |
| 0 | Grundspiel freigegeben |
| 1 | Ausführungs- oder Dateifehler |
| 2 | Steam, Schnittstellen oder App-ID-Datei nicht verfügbar bzw. ungültig, einschließlich `steamIpcFailure` |
| 3 | Paketprüfung fehlgeschlagen oder erforderliche DLL-Richtlinien inaktiv |
| 4 | `wrongApp`, `noLicense`, `invalidAccount`, `accountChanged`, `ownerMismatch` oder `trialExpired` |
| 5 | Steam-Neustart angefordert |
| 64 | Ungültige Argumente |

## Lokale Integritätsprüfung

Jedes direkte `dotnet publish` erzeugt im Speicher ein neues ECDSA-Schlüsselpaar (P-256). Der öffentliche
Schlüssel wird in die EXE eincompiliert. Der private Schlüssel signiert die fertige EXE mit SHA-256
und wird danach verworfen. Der schnelle Wiederholungsbuild über `build-release.ps1 Demo`
verwendet das vollständig signierte Paket und speichert keinen privaten Schlüssel. Die
abgetrennte Signatur in `.exe.sig` ist eine lokale Paketprüfung. Sie ist kein Windows-Authenticode-Zertifikat.

Die Demo verifiziert die Signatur unabhängig vom Inhalt der `.exe.sha256`. Beide Prüfungen
müssen erfolgreich sein. Eine neu berechnete Prüfsumme reicht für eine veränderte EXE nicht aus.
Die DLLs müssen den festgelegten SHA-256-Werten der jeweiligen NuGet-Version entsprechen.
Während der Laufzeit hält die Demo die geprüften Dateien gegen regulären Schreib- und Löschzugriff
gesperrt. Sie lädt die Steam-API über den absoluten Dateipfad.

Wer die gesamte EXE ersetzen kann, kann auch die Selbstprüfung ersetzen. Deshalb prüft
`Check-Publish.ps1` die Signatur zusätzlich vor dem Start mit einem separat aufbewahrten Schlüssel.
Die Standarddatei für Release liegt unter
`artifacts/managed/obj/SteamShim.Demo/native-build/Release/net11.0-windows/win-x64/DemoSigningKey.pub`.
Bei einem neuen Publish wird diese Datei ersetzt. Für archivierte Builds die zugehörige
öffentliche Schlüsseldatei separat aufbewahren und dem Test über `-PublicKeyFile` übergeben.

## Windows-Schutz und Grenzen

Die Demo beschränkt die [DLL-Suchpfade](https://learn.microsoft.com/windows/win32/dlls/dynamic-link-library-security)
auf das Anwendungsverzeichnis und System32. Sie fordert die Windows-Richtlinien gegen
[Netzwerk-DLLs und Dateien mit niedriger Integritätsstufe](https://learn.microsoft.com/windows/win32/api/winnt/ns-winnt-process_mitigation_image_load_policy)
an, bevorzugt System32 und deaktiviert [ältere Erweiterungspunkte](https://learn.microsoft.com/defender-endpoint/exploit-protection-reference#disable-extension-points).
Die Einstellungen gelten nur für diesen Prozess. Die Demo liest die wirksamen Richtlinien
zurück. Fehlt eine dieser Einschränkungen, bleibt das Spiel gesperrt.
[Control Flow Guard](https://learn.microsoft.com/windows/win32/secbp/control-flow-guard)
ist für die veröffentlichte NativeAOT-Version erforderlich. Den Prozessstatus zeigt F3 an.
Bei ungültiger EXE, fehlerhafter Signatur, fehlenden Windows-Richtlinien oder einer falschen
Grafikbibliothek lädt die Demo weder Steam noch die Grafik. Ein interaktiver Start zeigt dann
eine Windows-Meldung an. Wenn nur die Steam-Bibliothek abweicht, bleibt die Spieldiagnose sichtbar.

Diese Maßnahmen begrenzen bestimmte DLL-Ladewege. Sie erkennen keine beliebige Manipulation
des Prozessspeichers. Es gibt keine pauschale Ausnahme nach dem Dateinamen des Overlays.

`managedDebuggerAttached` ist die passive .NET-Anzeige `Debugger.IsAttached`. Sie deckt native
Debugger nicht zuverlässig ab. Im NativeAOT-Fenster und im Feld `nativeDebugger` steht deshalb
`notChecked`. Für Hooks, DLL-Injection und Emulatoren steht ebenfalls `notChecked`.
Eine andere Steam-DLL ergibt `integrity.steamApi = "mismatch"`. Daraus lässt sich weder
Goldberg noch ein anderer konkreter Emulator ableiten.

Es erfolgt kein EXE-Upload. Der [Steam-DRM-Wrapper](https://partner.steamgames.com/doc/features/drm)
ist nicht angewendet. Valve dokumentiert keine Unterstützung für .NET und keine gesonderte
NativeAOT-Freigabe. Die Lizenzentscheidungen beruhen auf den lokalen Steam-API-Antworten.
