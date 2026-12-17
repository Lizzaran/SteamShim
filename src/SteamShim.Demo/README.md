# Solar Run

Ein kleines C#-Spiel für Windows x86 und x64. Sammle mit dem Schiff alle Kristalle möglichst schnell.
Die Zeit läuft ab der ersten Bewegung. Das Spiel pausiert, wenn das Steam-Overlay offen ist
oder das Fenster den Fokus verliert.

| Eingabe | Aktion |
| --- | --- |
| WASD oder Pfeiltasten | Fliegen |
| R | Strecke neu starten |
| Tab | Zwischen Sunset Ridge (8 Kristalle) und Aurora Pass (12 Kristalle, DLC) wechseln |
| F2 oder „Freunde öffnen“ | Steam-Freundesliste im Overlay aufrufen |
| F3 oder „Windows-Details“ | Zwischen allgemeiner Diagnose, Windows-Richtlinien und – nach einem Shim-Test – den Shim-Prüfungen wechseln |
| Umschalt + Tab | Steam-Overlay umschalten, sofern das Standardkürzel eingestellt ist |
| Esc | Beenden |

## Lokal starten

Steam starten und anmelden. Die Demo benötigt eine OpenGL-fähige Grafikkarte. Für den Build
die .NET-Version aus `global.json` und die C++-Buildtools von Visual Studio installieren.
Die folgenden Befehle laufen vom Repository-Stamm mit PowerShell 7 auf Windows.

```powershell
./build-release.ps1 Demo
./artifacts/demo/SteamShim.Demo.exe          # x64
./artifacts/demo-x86/SteamShim.Demo.exe      # x86
```

Der Befehl baut die Demo für x64 und x86 mit App-ID 480. Er prüft beide Paketdateien und
Signaturen auch dann, wenn die EXEs vom letzten Build wiederverwendet werden. Für den Build
muss Steam nicht laufen. Das Verzeichnis `release/` bleibt unverändert.

| Option | Wirkung |
| --- | --- |
| `Demo -Check` | Führt zusätzlich die Offline-Tests des Spiels aus. |
| `Demo -Clean` | Kompiliert beide Architekturen mit frischen Zwischendateien und neuen Schlüsselpaaren. |
| `Demo -Zip` | Packt die sechs Spieldateien je Architektur in `artifacts/SteamShim.Demo-win-x64.zip` und `artifacts/SteamShim.Demo-win-x86.zip`. |

Die Optionen sind kombinierbar. Der Schnelltest vergleicht SHA-256-Werte der Projektdateien,
der Build-Einstellungen, der öffentlichen Schlüssel beider Architekturen und der Paketdateien.
Er berücksichtigt auch die SDK-Version und den Git-Stand. Bei Änderungen werden beide Spiele
vor dem Austausch in temporären Ordnern veröffentlicht und geprüft. Nach einem Wechsel der
lokal installierten C++-Toolchain empfiehlt sich `Demo -Clean`.

Der Release-Publish optimiert die Dateigröße und lässt die PDB und die Importbibliothek
aus dem Paket. Im Publish-Ordner gehören EXE, `.exe.sha256`, `.exe.sig`, `raylib.dll`,
die zur Architektur passende Steam-Bibliothek (`steam_api64.dll` für x64, `steam_api.dll`
für x86) und bei App 480 auch `steam_appid.txt` zusammen. Für das Spielen ist keine separate
.NET-Installation nötig. Die Entwicklungsbefehle `dotnet build` und `dotnet run` verwenden
einen separaten verwalteten Build mit mitgelieferter Runtime und bauen standardmäßig x64;
mit `-r win-x86` entsteht der x86-Entwicklungsbuild. Für Entwicklungsbuilds melden
EXE-Prüfsumme und Signatur jeweils `development`. Das Verzeichnis `native-build` enthält
nur Zwischenergebnisse.

Die Demo hat keine Abhängigkeit von SteamShim, seinem Loader oder seinem Overlay; für den
optionalen Shim-Test wird die DLL nur von außen injiziert. Sie ruft die flache Steamworks-API
der Valve-DLL direkt auf. Das Paket `Facepunch.Steamworks.Native` liefert die native Bibliothek.
Für x64 heißt sie `steam_api64.dll`, für x86 `steam_api.dll`. Die Signaturen lassen sich so prüfen.

```powershell
Get-AuthenticodeSignature ./artifacts/demo/steam_api64.dll |
    Format-List Status, SignerCertificate
Get-AuthenticodeSignature ./artifacts/demo-x86/steam_api.dll |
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
dotnet publish src/SteamShim.Demo -c Release -r win-x86 -o artifacts/demo-partner-x86 `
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

# Nur die bereits veröffentlichten Pakete prüfen (Standard: x64)
./tests/SteamShim.Demo.Tests/Check-Publish.ps1
./tests/SteamShim.Demo.Tests/Check-Publish.ps1 -PublishDir artifacts/demo-x86 -Architecture x86

# Die folgenden Befehle setzen einen laufenden Steam-Client voraus.
# Den echten Steam-Client ohne Spielfenster abfragen
$demo = './artifacts/demo/SteamShim.Demo.exe'
$state = & $demo --probe --report artifacts/demo-state.json | ConvertFrom-Json
$state.architecture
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

# Dasselbe mit dem x86-Paket
$demo86 = './artifacts/demo-x86/SteamShim.Demo.exe'
$state86 = & $demo86 --probe --report artifacts/demo-state-x86.json | ConvertFrom-Json
$state86.architecture

# Fenster starten, Overlay anfordern und einen lokalen Bericht schreiben
& $demo --seconds 8 --open-overlay --report artifacts/demo-window.json | Out-Null

# Lizenz, DLC-Status, Overlay-Ereignis und PNG-Aufnahme prüfen
./tests/SteamShim.Demo.Tests/Check-Publish.ps1 -LiveOverlay
./tests/SteamShim.Demo.Tests/Check-Publish.ps1 -PublishDir artifacts/demo-x86 -Architecture x86 -LiveOverlay
```

Der Pakettest startet temporäre Kopien der EXE mit ungültigen oder fehlenden Dateien.
Er vergleicht den Exitcode mit dem JSON-Status und prüft, ob die Ausgabe auf stdout mit
der Berichtsdatei übereinstimmt. Außerdem müssen alle Laufzeitschutzprüfungen sauber starten.
Mit `-LiveOverlay` läuft anschließend das veröffentlichte Spiel acht Sekunden; die Prüfungen
müssen auch im gerenderten Fenster sauber bleiben. Der Test löscht seinen Bericht und die
PNG-Aufnahme beim Aufräumen.

`--probe` gibt ein JSON-Objekt auf stdout aus und öffnet kein Fenster. Bei einer eigenen
App fordert der Test keinen Neustart über Steam an. Die Verfügbarkeit des Overlays
lässt sich zuverlässig erst im gerenderten Fenster prüfen. Die Steam-Bibliothek kann eigene
Meldungen auf stderr schreiben.

`--report DATEI.json` ersetzt die lokale Datei während des Spiels etwa zweimal pro Sekunde
und liefert beim Beenden einen letzten Stand. Relative Pfade beziehen sich auf das
Aufrufverzeichnis. `--seconds 1..3600` begrenzt die Laufzeit des Fensters.
`--capture DATEI.png` speichert einmalig das Spielfenster. `--open-overlay` fordert einmalig
die Freundesliste an, sobald das Overlay bereit ist. Diese drei Optionen brauchen ein Fenster.
`--shim-test` führt nach dem Steam-Start die Live-Prüfungen gegen das in den Prozess geladene
SteamShim-Modul aus und legt das Ergebnis unter `shim` im Bericht ab. `--wait-shim 1..60000`
wartet bis zu dieser Zeit in Millisekunden auf das Modul (für Starts mit `--inject`),
`--start-delay 0..60000` verzögert den Start um diese Zeit; beide brauchen `--shim-test`.
Auch `--probe` lässt sich mit `--shim-test` kombinieren und gibt das JSON dann auf stdout aus.

**Datenschutz** – Der Bericht und Bildschirmaufnahmen können den Spielernamen und die
SteamID enthalten. Die Demo versendet diese Dateien nicht.

Das JSON enthält `schemaVersion: 1` und `architecture` (`x64` oder `x86`). Die SteamID ist ein
String, um Rundungsfehler zu vermeiden.
Ohne erfolgreiche Abfrage ist `steam` gleich `null`. `overlayRequested` zeigt den Aufruf an,
`overlayEvents` zählt tatsächliche Zustandswechsel und `overlayActive` zeigt den aktuellen Zustand.
`shim` ist `null`, solange kein Shim-Test ausgeführt wurde. Sonst enthält es `module`,
`dataDirectory`, `checks` (je `category`, `name`, `status`, `detail`) sowie `passed`,
`passedCount` und `failedCount`.
Für die Zusatzstrecke separat `dlcUnlocked` prüfen. Wenn die Abfrage erfolgreich war,
liefert `steam.dlcStatus` den Grund als `baseGameLocked`, `notLicensed`, `notInstalled` oder `ready`.
Die Zähler `licenseChecks` und `licenseEvents` zeigen die Anzahl der Lizenzabfragen und der
eingegangenen Lizenz- und DLC-Meldungen. Mehrere Meldungen pro Frame führen zu einer Abfrage.
Im Objekt `integrity` sind `nativeDebugger`, `hooking`, `dllInjection`, `codeIntegrity` und
`emulator` jeweils `clear`, `detected` oder `unavailable`; `steamApiSignature` ist `valid`,
`invalid` oder `unavailable`. `protectionFinding` nennt die erkannten Auffälligkeiten kurz,
oder `null`, wenn keine vorliegen. `integrity.failure` enthält den ersten Sperrgrund oder bei
erfolgreicher Prüfung `null`: `buildType`, `executable`, `signature`, `dllRestrictions`,
`controlFlowGuard`, `raylib`, `steamApi`, `debugger`, `hooking`, `dllInjection`,
`codeIntegrity`, `steamApiSignature` oder `emulator`.

| Exitcode | Bedeutung |
| --- | --- |
| 0 | Grundspiel freigegeben |
| 1 | Ausführungs- oder Dateifehler |
| 2 | Steam, Schnittstellen oder App-ID-Datei nicht verfügbar bzw. ungültig, einschließlich `steamIpcFailure` |
| 3 | Paket-, Laufzeit- oder Windows-Schutzprüfung fehlgeschlagen |
| 4 | `wrongApp`, `noLicense`, `invalidAccount`, `accountChanged`, `ownerMismatch` oder `trialExpired` |
| 5 | Steam-Neustart angefordert |
| 6 | `--shim-test` ausgeführt und mindestens eine Shim-Prüfung ist nicht `passed` (bei Status `ready`) |
| 64 | Ungültige Argumente |

## Live-Prüfung durch SteamShim

`tests/Check-Shim.ps1` ist die SteamShim-seitige Live-Prüfung der veröffentlichten Demo. Das
Skript startet die signierte x64- und x86-Demo durch `SteamShim.Loader.exe` und führt die
expliziten Core-/Native-Prüfungen (`--shim-test`) aus. Es deckt die x64-Methoden `loadlib`, `nt`,
`apc` und `hijack`, die Delegation an den x86-Loader, direkte x86-Läufe mit `loadlib` und
`hijack`, `--verify`, `--no-wait`, `--attach`, `--bootstrap off` und einen normalen
`--probe`-Lauf ab, der die injizierte DLL weiterhin ablehnen muss. Jeder erfolgreiche Shim-Lauf
muss alle erwarteten Prüfungen bestehen, die richtige Architektur melden und die Fixture-Dateien
im getrennten Datenverzeichnis ablegen.

Der Shim-Test deckt alle neun `[Interfaces]`-Gruppen ab: Apps, User, Utils, Storage, UserStats,
Friends, UGC, Inventory und AppTicket. `ISteamAppTicket001::GetAppOwnershipTicketData` wird
direkt über die exportierte `CreateInterface`-Schnittstelle geholt, weil die flache API keinen
Getter dafür exportiert; der Check prüft mit einer nicht zugeordneten Probe-AppId, dass der
Shim `FakeAppId` einsetzt. Die Szenarien `x64-appticket-off` und `x86-appticket-off` setzen
`[Interfaces] AppTicket=false` und prüfen, dass die Original-Schnittstelle ohne
`FakeAppId`-Ersetzung durchgereicht wird.

```powershell
./build-release.ps1 Build
./build-release.ps1 Demo
pwsh -File tests/Check-Shim.ps1

# Nur x64
pwsh -File tests/Check-Shim.ps1 -SkipX86
```

Voraussetzungen sind ein laufender, angemeldeter Steam-Client sowie die Artefakte aus `Build`
und `Demo`. `-KeepWork` behält temporäre Berichte und Spuren; `-SkipX86` überspringt die
x86-Fälle. Die Umgebungsvariable `SHIM_TEST_LOG=<datei>` protokolliert Startphasen und die
einzelnen Prüfungen mit Zeitstempeln; das Skript setzt sie automatisch und zeigt bei einem
Fehler das Ende an. Die vollständige Referenzkonfiguration samt `schema.json`, `inventory.json`
und Workshop-Inhalt erzeugt das Skript. Der Shim-Test schreibt Stats, Achievements und Inventar
in das konfigurierte
`DataDirectory` und gehört deshalb in eine isolierte Testkonfiguration; ohne
`[ShimTest] Enable=true` führt er die schreibenden Core-Prüfungen nicht aus. APC und Hijack laden
die DLL auf dem angehaltenen Startthread. Der Loader blendet dort einen Warte-Stub ein (APC) bzw.
lässt den Hijack-Stub warten, bis das verzögerte Bootstrap abgeschlossen ist; das gilt für x64
und x86. Das Prüfskript setzt zusätzlich einen Startverzug. Bei eigenständigen Injektionen ohne
diesen Loader bleibt `--start-delay` die sichere Wahl.

### Stealth-Prüfung gegen die aktive Spielerkennung

`tests/Check-Stealth.ps1` ist die Erkennungsseite der Live-Prüfung. Es startet die Demo
**ohne** `--shim-test` im normalen `--probe`-Modus, sodass Modulprüfung, IAT-/Hook-Prüfung,
Code-Integrität und Debugger-Prüfung aktiv sind, und injiziert `SteamShim.dll` über den Loader.
Jeder Szenario-Lauf muss `status=ready`, `playable=true`, `integrity.passed=true` sowie
`dllInjection=clear`, `hooking=clear`, `codeIntegrity=clear`, `nativeDebugger=clear`,
`emulator=clear` und `steamApiSignature=valid` melden; `protectionFinding` muss leer bleiben.

Abgedeckt sind alle Injektionsmethoden (`auto`, `loadlib`, `nt`, `apc`, `hijack`) auf x64 und
x86, `HideModule=true` mit `Overlay=true` sowie Varianten mit deaktiviertem Overlay,
`--bootstrap off`, `--no-wait`, `--verify` ohne, `--spoof-parent off`, die Delegation vom
x64- auf den x86-Loader und ein Start ohne Argumente nur über die INI (`Exe`, `Dll`, `Args`,
`WorkDir`, `Log`, `Method`, `Verify`, `SpoofParent`). Als Negativkontrolle muss die Demo mit
`HideModule=false` die Injektion weiterhin erkennen. Zusätzlich laufen die vollständigen
`--shim-test`-Prüfungen (x64/x86), `--attach` und der Watch-Modus (`--inject`). `--debug` und
`RemoveSteamAppId` sind bewusst ausgenommen: Der Debug-Loop ist für die Anti-Debug-Prüfung
sichtbar, und die Demo benötigt ihre `steam_appid.txt`; beides deckt die Loader-Suite mit
eigenen Zielen ab.

```powershell
./build-release.ps1 Build
./build-release.ps1 Demo
pwsh -File tests/Check-Stealth.ps1

# Nur x64, ohne die funktionalen Zusatzläufe
pwsh -File tests/Check-Stealth.ps1 -SkipX86 -SkipFunctional
```

Das Skript benötigt einen laufenden, angemeldeten Steam-Client sowie die Artefakte aus `Build`
und `Demo`. `-KeepWork` behält Berichte und Spuren; `-SkipFunctional` überspringt die
`--shim-test`-, `--attach`- und Watch-Läufe. Die Stealth-Läufe schreiben den Bericht in ein
eigenes temporäres Verzeichnis und verändern die Spielpakete nicht.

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
gesperrt. Sie lädt die Steam-API über den absoluten Dateipfad. Zusätzlich vergleicht die
Laufzeitprüfung die ausführbaren PE-Abschnitte des Hauptmoduls sowie der geladenen Bibliotheken
mit den um die tatsächlichen Basisrelokationen angepassten Bytes der Dateien auf dem Datenträger.
Damit werden auch Speicherpatches erkannt, die die Datei selbst unverändert lassen.

Wer die gesamte EXE ersetzen kann, kann auch die Selbstprüfung ersetzen. Deshalb prüft
`Check-Publish.ps1` die Signatur zusätzlich vor dem Start mit einem separat aufbewahrten Schlüssel.
Die Standarddatei für Release liegt unter
`artifacts/managed/obj/SteamShim.Demo/native-build/Release/net11.0-windows/win-x64/DemoSigningKey.pub`.
Der x86-Build verwendet die separate Datei unter
`artifacts/managed/obj/SteamShim.Demo/native-build/Release/net11.0-windows/win-x86/DemoSigningKey.pub`.
Bei einem neuen Publish werden diese Dateien ersetzt. Für archivierte Builds die zugehörige
öffentliche Schlüsseldatei separat aufbewahren und dem Test über `-PublicKeyFile` übergeben.

## Windows-Schutz und Grenzen

Die Demo beschränkt die [DLL-Suchpfade](https://learn.microsoft.com/windows/win32/dlls/dynamic-link-library-security)
auf das Anwendungsverzeichnis und System32. Sie fordert die Windows-Richtlinien gegen
[Netzwerk-DLLs und Dateien mit niedriger Integritätsstufe](https://learn.microsoft.com/windows/win32/api/winnt/ns-winnt-process_mitigation_image_load_policy)
an, bevorzugt System32 und deaktiviert [ältere Erweiterungspunkte](https://learn.microsoft.com/defender-endpoint/exploit-protection-reference#disable-extension-points).
Die Einstellungen gelten nur für diesen Prozess. Die Demo liest die wirksamen Richtlinien
zurück. Fehlt eine dieser Einschränkungen, bleibt das Spiel gesperrt.
[Control Flow Guard](https://learn.microsoft.com/windows/win32/secbp/control-flow-guard)
ist für beide veröffentlichten NativeAOT-Versionen (x86 und x64) erforderlich. Den Prozessstatus
zeigt F3 an.
Bei ungültiger EXE, fehlerhafter Signatur, fehlenden Windows-Richtlinien oder einer falschen
Grafikbibliothek lädt die Demo weder Steam noch die Grafik. Ein interaktiver Start zeigt dann
eine Windows-Meldung an. Wenn nur die Steam-Bibliothek abweicht, bleibt die Spieldiagnose sichtbar.

### Anti-Debugging

`managedDebuggerAttached` zeigt `Debugger.IsAttached`. Unabhängig davon prüft `nativeDebugger`
die native Laufzeit: `IsDebuggerPresent`, `CheckRemoteDebuggerPresent`, die PEB-Felder
`BeingDebugged` und `NtGlobalFlag`, `NtQueryInformationProcess` mit `ProcessDebugPort`,
`ProcessDebugObjectHandle` und `ProcessDebugFlags` sowie die Hardware-Breakpoint-Register des
aktuellen Threads über `GetThreadContext`. Ein Debugger setzt den Laufzeitstatus auf
`detected`, ein fehlgeschlagener oder nicht ausführbarer Teilprobe auf `unavailable`; beides
sperrt das Spiel.

### Anti-Hooking und Anti-Tamper

`hooking` prüft die Import Address Table des Hauptmoduls gegen die aus den sauberen Dateien
und geladenen Modulen aufgelösten Exportadressen, einschließlich API-Set- und
Weiterleitungsauflösung. Die erwarteten Adressen werden dabei nicht über
`GetProcAddress` bezogen. Für sicherheitsrelevante Exporte von `kernel32.dll`, `ntdll.dll`
und `bcrypt.dll` werden zusätzlich die ersten 32 Codebytes an den erwarteten Zieladressen
gegen die saubere Dateikopie geprüft. Das erkennt umgebogene Importe, Inline-Hooks an den
Einstiegspunkten und Ersatzmodule für API-Set-Exporte.

`codeIntegrity` vergleicht alle ausführbaren PE-Abschnitte des Hauptmoduls sowie von
`steam_api64.dll` (x64) beziehungsweise `steam_api.dll` (x86) und `raylib.dll` (sobald sie
geladen sind) byteweise mit der Datei auf dem Datenträger. Basisrelokationen werden dabei wie
durch den Windows-Loader angewendet; PE32 und PE32+ werden unterstützt. So werden Code-Patches
im Speicher auch dann erkannt, wenn die EXE-Signatur und die Dateihashes stimmen.

### Anti-DLL-Injection und Anti-Piracy

Zusätzlich zu den Windows-Image-Load-Richtlinien prüft die Demo etwa jede Sekunde die geladenen
Module. Module aus dem Windows-Verzeichnis gelten als Systemmodule. Im Anwendungsverzeichnis
sind in der NativeAOT-Veröffentlichung nur die erwarteten Dateien `SteamShim.Demo.exe`,
`raylib.dll` und je nach Architektur `steam_api64.dll` oder `steam_api.dll` zulässig; im
Entwicklungsbuild sind dort auch weitere Laufzeitmodule zulässig. Andere Module müssen ein
gültiges Authenticode-Signaturzertifikat besitzen und dürfen nicht aus dem temporären
Verzeichnis stammen. Zusätzliche DLLs im Anwendungsverzeichnis, unsignierte Fremdmodule,
Modulkopien der Steam-API oder von `raylib.dll` außerhalb des Pakets und Module aus `%TEMP%`
setzen `dllInjection` auf `detected`.
Das Steam-Overlay bleibt nutzbar, wenn seine Valve-signierte DLL aus dem Steam-Verzeichnis
geladen wird. Im veröffentlichten NativeAOT-Build wurde das offizielle Overlay für x64 mit
geladener `gameoverlayrenderer64.dll` und für x86 mit `GameOverlayRenderer.dll` (jeweils mit
geöffneter Freundesliste) geprüft. Dabei lud Steam weitere Valve-signierte Module und hookte
OpenGL, DirectInput und XInput; alle Schutzstatus blieben `clear` beziehungsweise `valid`, und
`overlayEnabled`, `overlayRequested` sowie `overlayActive` waren `true`.

Die Lizenzprüfung bleibt unabhängig davon bestehen. Die Steam-API-Bibliothek der jeweiligen
Architektur muss ihren festgelegten SHA-256-Wert haben und wird zusätzlich mit `WinVerifyTrust`
auf eine gültige Authenticode-Signatur geprüft (`steamApiSignature`). Eine abweichende oder
ersetzte Steam-API setzt `steamApi` beziehungsweise `emulator`. Die Lizenz- und
DLC-Entscheidungen beruhen weiterhin auf den lokalen Steam-API-Antworten und werden regelmäßig
sowie bei Lizenzereignissen neu abgefragt.

### Anti-Cracking und Grenzen

Alle genannten Prüfungen laufen vor dem Steam-Start, nach der Initialisierung und während des
Spielens etwa einmal pro Sekunde. Jeder Status außer `clear` beziehungsweise `valid` sperrt das
Spiel; eine Laufzeitabweichung beendet die Lizenzsitzung sofort (`integrityFailed`, Exitcode 3).
Fehlende Prüfmöglichkeiten werden nicht als sauber gewertet (fail-closed). Die Prüfungen sind
werkzeugunabhängig und nennen keine konkreten Crack-Programme.

Diese Maßnahmen sind Benutzer-Modus-Schutz. Sie können einen Kernel-, Hypervisor- oder
Hardware-Angriff, einen vollständig ersetzten Build oder einen gezielt gepatchten Prüfer nicht
verhindern. Inline-Hooks von Sicherheitssoftware an `ntdll.dll` oder `KernelBase.dll` können
als `hooking` erkannt werden und das Spiel sperren. Die Demo ist kein Anti-Cheat-System und
verifiziert keine Spielstände auf einem Server. Es erfolgt kein Upload von EXE, Bericht oder
Spieldaten. Der [Steam-DRM-Wrapper](https://partner.steamgames.com/doc/features/drm) ist weiterhin
nicht angewendet; Valve dokumentiert keine Unterstützung für .NET und keine gesonderte
NativeAOT-Freigabe. Das Feld `steamDrmWrapper` bleibt deshalb `notApplied`.

Die Offline-Tests decken die Statuspriorität, die Debugger-Signalauswertung, die
Modulrichtlinie und die PE-Prüfung mit synthetischen, relokierten Testbildern für x86 und x64 ab.
`Check-Publish.ps1` prüft die Laufzeitschutzfelder und die Architektur zusätzlich am
veröffentlichten x64- und x86-Paket.
