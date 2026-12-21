<p align="center">
  <img src="icon.jpg" alt="Star Telemetry" width="460">
</p>

<h1 align="center">Star Telemetry for SimHub</h1>

<p align="center">
  Every Star Citizen telemetry reading, live in <a href="https://www.simhubdash.com/">SimHub</a>.
</p>

<p align="center">
  <img alt="Windows" src="https://img.shields.io/badge/platform-Windows-0078D6">
  <img alt="SimHub 9.11.5+" src="https://img.shields.io/badge/SimHub-9.11.5%2B-00A2E8">
  <img alt="345 readings" src="https://img.shields.io/badge/readings-345-00C8FF">
  <img alt="Read only" src="https://img.shields.io/badge/game%20access-read%20only-2EA043">
  <img alt="Free" src="https://img.shields.io/badge/price-free-2EA043">
</p>

---

Star Telemetry uses SimHub's [External Sim Integration](https://manual.simhubdash.com/external-sim-integration), so Star Citizen appears in SimHub's games list like any other game, with **345 readings** for dashboards, overlays and devices.

- **Readings only.** It never sends anything to the game and never acts on your behalf.
- **Your data stays on your PC.** The only things that go online are the [update check](#updates), if you turn it on or press the button, and the download, if you press Update.
- **Keeps up with the game.** When a game update adds telemetry, the new readings appear in SimHub by themselves: no new release and no SimHub restart. Readings that are still in the game keep their names, so your dashboards keep working.
- **Free.** No ads, no paid features.

> [!NOTE]
> **Unofficial.** Star Telemetry is an independent community project. It is not made, endorsed or supported by Roberts Space Industries, Cloud Imperium Games or SimHub. Star Citizen® is a trademark of Cloud Imperium Rights LLC.

## Contents

- [Requirements](#requirements)
- [Install](#install)
- [What it reads, and where it goes](#what-it-reads-and-where-it-goes)
- [Readings](#readings)
- [Updates](#updates)
- [When the game updates](#when-the-game-updates)
- [How it works](#how-it-works)
- [Performance](#performance)
- [Build and test](#build-and-test)
- [Licence](#licence)

## Requirements

| | |
|---|---|
| **Windows** | with [SimHub](https://www.simhubdash.com/) 9.11.5 or later |
| **Star Citizen** | with Game Telemetry turned on |

> [!IMPORTANT]
> SimHub marks its External Sim Integration as beta, so a SimHub update could change how it works.

## Install

1. **Download** the zip from the [latest release](https://github.com/Purzifal/star_telemetry_simhub/releases/latest) and unzip it into `C:\Program Files (x86)\SimHub\`, or anywhere else you like. It makes a `StarTelemetry` folder. Keep the files in it together.
2. **In Star Citizen**, open **Options › Comms, FOIP, VR & Head Tracking**, set **Game Telemetry** to **Yes** and copy the **Game Telemetry Passphrase**.
3. **Open `StarTelemetry.exe`** in that folder, paste the passphrase and press **Save**. This also adds Star Citizen to SimHub. After that, SimHub starts the bridge by itself.
4. **In SimHub**, pick Star Citizen in the games list and turn on **raw data** in SimHub's settings.
5. **Start Star Citizen.**

> [!TIP]
> Already made a Star Citizen definition in SimHub's editor, with `StarTelemetry.exe` as its extractor? That one is used instead, so Star Citizen never shows up twice. Its readings are filled in, and your original is kept next to it as a `.bak` file.

> [!TIP]
> Pressed **Regenerate** in the game? Open `StarTelemetry.exe` and paste the new passphrase. The bridge reconnects by itself, even while SimHub is running it.

## What it reads, and where it goes

| | |
|---|---|
| **From the game** | The telemetry stream the game offers on this PC (127.0.0.1) once Game Telemetry is on: the readings below, and nothing else. |
| **From the game's folder** | Only the telemetry layout inside `StarCitizen.exe`, read only. Nothing in the game folder is changed, and the game's settings files are not read. |
| **From you** | The Game Telemetry Passphrase, pasted into the bridge's window. |
| **Where it goes** | Only to SimHub on the same PC (UDP to 127.0.0.1). Readings are never sent over the internet, shared with anyone, or collected. |
| **Online** | Only the update check, if you turn it on or press the button, and the download, if you press Update: see [Updates](#updates). |
| **What is kept** | In `%LocalAppData%\StarTelemetry`: the settings (the passphrase, encrypted for your Windows account only), the saved layout (latest game version only), the sizes learned for lists and texts, the Star Citizen definition it added for SimHub (if it added one), your update choices, an update that is downloaded but not installed yet, and a log of status messages that never contains the passphrase and is started again once it passes 1 MB. |

### Removing it

Delete:

1. the folder you unzipped it into,
2. `%LocalAppData%\StarTelemetry`,
3. the `.simlink` file in `%LocalAppData%\SimHub\ExternalSims\Registrations` that points at `%LocalAppData%\StarTelemetry\StarCitizen.simdef`.

## Readings

Each reading is named after the game's own layout:

```
vehicle.state.flight.instruments.speed
actor.vitals.health.current
weapons.weapons.01.name
```

With raw data turned on, SimHub shows them as `DataCorePlugin.GameRawData.Custom_StarTelemetry.<reading>`, for example:

```
DataCorePlugin.GameRawData.Custom_StarTelemetry.actor.vitals.health.current
```

SimHub adds the `Custom_` itself.

| Kind | How it arrives |
|---|---|
| **Not sent by the game** | A fixed packet can't hold "nothing", so these are 0 or blank. Use the `.present` readings to tell the difference: `vehicle.present`, `actor.present` and so on for each part, and `<name>.present` for every reading the game can leave out. |
| **Yes / no** | 1 or 0. |
| **Choices** | Twice: as text (`vehicle.state.type` = `SPACESHIP`, `GROUND`, `GRAVLEV` or `BOAT`) and as a number (`vehicle.state.type_number`). |
| **Lists** | A set number of entries (16 weapons, 8 location levels, 4 countermeasures, 4 events, 8 for the rest), which grows by itself up to 64, plus `.count` with how many the game sent. |
| **Text** | Up to 63 bytes (plain letters take one each); 127 for titles and 255 for objective text. Grows by itself up to 1,023. |
| **Growing** | When the game sends more than fits, the larger size is remembered and used from the next game start, so SimHub is not interrupted while you play. |
| **Large whole numbers** | Such as aUEC: sent as decimals and kept exact. |
| **Events** | Each lasts one frame, so `events.last` keeps the most recent one and `events.total` counts them. |
| **Contract details** | Sent once by the game, so they're kept until the contract changes. |

> [!NOTE]
> If the game's telemetry freezes for 5 seconds, the bridge stops sending, so SimHub shows the game as not running instead of old values that look live.

## Updates

Star Telemetry can tell you when there is a new version. **You decide: it is off until you turn it on, and nothing is downloaded or changed until you press Update.**

| | |
|---|---|
| **Check for updates automatically** | A tick box in the window, off to begin with. When SimHub starts Star Telemetry, it asks GitHub for the latest version, at most once a day. Untick it, there or on the update message, to stop. |
| **Check for updates now** | A button in the window. Works whether the box is ticked or not. |
| **What is sent** | A normal web request to GitHub with the program's name. GitHub can see your IP address, as any website can. Nothing about you, your passphrase or your game is sent. |

When there is a new version, a message shows what's new and links to the release:

- **Update** downloads it from GitHub and checks that it is complete and signed by the developer. Then `StarTelemetryUpdater.exe` waits until you close SimHub, replaces Star Telemetry's own files, and opens SimHub again unless you untick that. If anything goes wrong, the old files are put back.
- **Not now** asks again at the next check.
- **Skip this version** stays quiet until a newer one comes out. **Check for updates now** still shows it.

Your passphrase and settings are kept.

> [!IMPORTANT]
> **Administrator permission may be required**, depending on where Star Telemetry is installed. If it is, Windows asks first and may show "Unknown publisher", because Star Telemetry is not code-signed. If you say no, nothing is changed.

> [!NOTE]
> Versions before 0.2.1 can't update themselves. Close SimHub, then unzip the new version to the same place as before and replace the old files.

## When the game updates

1. When Star Citizen closes, the bridge waits for it to come back.
2. When it does, the bridge reads the telemetry layout again and compares the readings.
3. If any were added or removed, it updates SimHub's definition. SimHub notices and reloads Star Citizen by itself, which takes a few seconds, and dashboards may blink while it does.
4. If nothing changed, SimHub is left alone.

`bridge.log` in `%LocalAppData%\StarTelemetry` lists the readings that are new or gone (the first 20 of each).

## How it works

```
Star Citizen ──(gRPC, 127.0.0.1)──▶ StarTelemetry.exe ──(UDP, 127.0.0.1)──▶ SimHub
```

A small program, `StarTelemetry.exe` (the bridge), sits between the game and SimHub:

1. **Waits** for Star Citizen to start.
2. **Reads the telemetry layout** straight out of `StarCitizen.exe`, so no `.proto` file is needed and game updates are picked up by themselves. It only reads the file on disk and never touches the running game. The result is saved, so the file is only read again after a game update.
3. **Fills SimHub's Star Citizen definition** with every reading, using SimHub's own code so it always matches the installed SimHub. The file is only rewritten when the readings change, as described [above](#when-the-game-updates).
4. **Connects** to the game's telemetry on this PC only, using the passphrase you pasted.
5. **Sends** every reading to SimHub 60 times a second, repeating the latest game frame in between, since the game sends about 20.

When SimHub starts the bridge, it runs without a window and stops when SimHub closes. Opening `StarTelemetry.exe` yourself shows a window with the status, the passphrase box and the update settings.

## Performance

Star Telemetry is light enough to leave running. Measured over 5 minutes of flying, while sending every reading to SimHub:

| | Average | Range |
|---|---|---|
| **Processor** | 0.07% | 0.03–0.12% |
| **Memory** (as Task Manager shows it) | 17 MB | 16.9–17.2 MB |
| **Disk** | nothing read or written | |
| **Graphics card** | not used | |

Measured with version 0.2.1 and Star Citizen 5.0.205 on a processor with 28 threads, where 0.07% is about 2% of one core. It covers Star Telemetry only, not SimHub or your dashboards, and your numbers will differ with your PC.

The program takes about 10.5 MB on disk.

## Build and test

<details>
<summary><b>Building</b></summary>

Needs the .NET SDK and SimHub installed (`SIMHUB_INSTALL_PATH`, or the default `C:\Program Files (x86)\SimHub\`), because the bridge uses SimHub's own libraries to write the definition.

```
dotnet build src\Bridge\StarTelemetry.csproj -c Release
```

The files to ship end up in `dist`. `release.ps1` zips and signs them for a release, which needs the private release key.

</details>

<details>
<summary><b>Testing</b></summary>

The test runs the bridge against a stand-in game server (`tests\fake_game.py`) on its own ports and folders, so it never touches a running game or your real SimHub settings, and it decodes the packets with SimHub's own parser.

It needs:

- Star Citizen installed,
- Python with `grpcio` and `protobuf`,
- `SC_TELEMETRY_DEMO` set to the folder that holds `sc_telemetry_frame.py`, which the stand-in uses to read the game's layout with Google's protobuf library,
- optionally, `SC_TELEMETRY_PROTO` set to a folder with `sc_telemetry_<version>.proto`, to check the layout against it as well.

```
dotnet build tests\IntegrationTest.csproj -c Release -p:OutDir=<folder>\
<folder>\IntegrationTest.exe tests\fake_game.py "<game>\LIVE\Bin64\StarCitizen.exe" <folder>
```

The updater has its own test, against a stand-in for GitHub on this PC. It needs only SimHub:

```
dotnet build tests\UpdateTest.csproj -c Release -p:OutDir=<folder>\
<folder>\UpdateTest.exe <folder>
```

</details>

<details>
<summary><b>Project layout</b></summary>

**`src\Bridge\`: `StarTelemetry.exe`**

| File | What it does |
|---|---|
| `Program.cs` | Start-up: runs quietly for SimHub, or shows the window. |
| `MainWindow.cs` | The status and passphrase window. |
| `Bridge.cs` | Finds the game, keeps the definition up to date and sends packets. |
| `BridgeSettings.cs` | The saved settings, with the passphrase encrypted. |
| `Detached.cs` | Starts the update message so that it stays open when SimHub closes. |
| `Game\GameSchema.cs` | Finds the running game and reads the layout from its exe. |
| `Game\Proto.cs` | The layout, and the decoder for the game's messages. |
| `Game\TelemetryClient.cs` | The connection to the game. |
| `Game\Readings.cs` | Turns each frame into the flat list of readings. |
| `SimHub\SimHubDefinition.cs` | SimHub's definition file and the packet layout. |
| `SimHub\LayoutSizes.cs` | How much room lists and texts get, and how it grows. |
| `Updates\UpdateCheck.cs` | Finds, downloads and checks new versions. |
| `Updates\UpdateWindow.cs` | The "update available" message. |

**`src\Updater\`: `StarTelemetryUpdater.exe`**

| File | What it does |
|---|---|
| `Program.cs` | Start-up: reads what to install, and where. |
| `UpdaterWindow.cs` | Waits for SimHub to close, then shows how it went. |
| `Installer.cs` | Replaces the files, or puts the old ones back. |

**`src\Shared\`: used by both**

| File | What it does |
|---|---|
| `UpdateFiles.cs` | What makes a download trustworthy: checksum and signature. |
| `update-key.xml` | The public key that release signatures are checked with. |
| `Theme.cs` | The look the windows share. |

**Everything else**

| File | What it does |
|---|---|
| `Directory.Build.props` | The version. |
| `release.ps1` | Builds, zips and signs a release. |
| `tests\` | The end-to-end test with its stand-in game, and the updater test. |

</details>

## Licence

Released under the [Star Citizen Developer Terms and Licence](LICENSE) from Roberts Space Industries, the same terms as CIG's own community tools. In short: free and non-commercial, for Star Citizen only, using only the game's official telemetry interface, with the player in control and their data kept on their own PC. No game artwork or logos are included; the icon is this project's own.

The release also contains gRPC (Apache License 2.0); see [THIRD_PARTY_NOTICES.txt](THIRD_PARTY_NOTICES.txt). SimHub's own libraries are not included: they are loaded from your SimHub installation.
