# Installation & Setup Guide

This guide walks through installing and configuring **Delta** from scratch: the core Windows service, workspaces, all client interfaces (Web, Desktop, Android Phone, Garmin Watch), external connectors (Home Assistant, Message Bridge), and signed self-updates.

**Delta Setup (`DeltaSetup.exe`) installs the server, the desktop app and the standalone workspace.** Download it from the [latest release](https://github.com/uncled1023/DeltaAgent/releases/latest). [install.md](install.md) covers what it does, updating, moving and removing. The phone, watch and connectors are built from this repository.

---

## 1. Prerequisites

Install only what you need for the parts you plan to use. What Delta Setup installs has .NET in it, so those need no SDK or runtime:

| Component | Requirements |
|---|---|
| **Core Server (`Delta` + `DeltaHost`)** | Windows 10/11 or Windows Server, Administrator privileges for service installation, Anthropic API key (and/or local [Ollama](https://ollama.com/)) |
| **Desktop App (`Delta.exe`) & Standalone Workspace (`DeltaWorkspace.exe`)** | Windows 10/11. No administrator needed in a folder of your own; Windows asks for permission for one like `Program Files` |
| **Building from source** | [.NET 10 SDK](https://dotnet.microsoft.com/download) |
| **Android Phone App (`Delta.apk`)** | .NET 10 SDK, `maui-android` workload, JDK 17 (`winget install Microsoft.OpenJDK.17`), Android SDK |
| **Garmin Watch App (`Delta.prg`)** | JDK 17, Garmin Connect IQ SDK Manager (SDK 9.3.0+ and *Forerunner 955 / Solar* device), a 4096-bit RSA developer key |
| **Message Bridge (`delta-bridge.exe`)** | [Go](https://go.dev/) (`winget install GoLang.Go`) |
| **Home Assistant Connector** | Home Assistant instance with the **Model Context Protocol Server** integration enabled for **Assist (Device control)** |

Building from source? Verify the repository builds and unit tests pass first:

```powershell
dotnet test Delta.slnx
```

To install your own build of the server, desktop app or workspace, run `./scripts/release.ps1 -NoPush -NoPhone`. It builds them and Setup into `dist/release-<version>`. (Without `-NoPhone` it builds the phone app too, which needs the Android tools above.) Run the `DeltaSetup.exe` there and pick that folder under **Change source → Local folder…**.

---

## 2. Core Service (`Delta` & `DeltaHost`)

### Install with Delta Setup

1. Run `DeltaSetup.exe` on the computer Delta will run on (one that stays on) and tick **Delta, on this computer**.
2. *(Optional)* Under **Where it goes, and other options**, choose the **Program** folder (default `C:\Program Files\Delta\app`) and the **Data** folder (default `C:\ProgramData\Delta`). If you have a drive excluded from Windows Defender real-time scanning, put the data there: Defender scanning SQLite WAL writes on a busy drive can stall database commits.
3. Click **Install** and choose Yes when Windows asks. **Open Delta** appears when it's finished.

Setup installs the same two services as the script below, and offers Delta Setup itself on Delta's website for your other computers. Run it again to update. To move the server, use `scripts/move-delta.ps1`, not Setup, which only updates it where it is.

### Install from the repository with a script

For a server you build on, this needs the .NET 10 SDK. Open PowerShell **as Administrator** in the repository root and run:

```powershell
./scripts/install-service.ps1
```

With your own folders:

```powershell
./scripts/install-service.ps1 -InstallDir "D:\Delta\app" -DataDir "D:\DeltaData"
```

What `install-service.ps1` does:
1. Publishes `src/Core/Delta.Agent` to `<apps>\app` (default: `C:\Program Files\Delta\app`) and writes `Delta:DataDirectory` into its `appsettings.json` (default: `C:\ProgramData\Delta`).
2. Installs/updates two automatic Windows Services:
   - **`Delta`** — runs under its own virtual account (`NT SERVICE\Delta`) with least-privilege folder ACLs; listens on port `5180`.
   - **`DeltaHost`** — runs as `LocalSystem` to create, update, start, stop, and remove server-hosted workspaces on signed requests from your approved devices.
3. Generates Delta's one-time ECDSA P-256 update signing key in `<data>\updates-private` (readable only by Administrators and `SYSTEM`).

Useful service commands:

```powershell
Get-Service Delta, DeltaHost
Restart-Service Delta
./scripts/install-service.ps1 -Uninstall                          # stop and remove both services
./scripts/move-delta.ps1 -AppsDir X:\Delta -DataDir X:\DeltaData  # move an existing install cleanly
```

### Optional server configuration (`setup.json`)

Every build is generic and contains no personal data. To configure Home Assistant, Ollama, calendars, or IMAP mailboxes, copy [`src/Core/setup.example.json`](../../src/Core/setup.example.json) to `<data>\setup.json`, edit it, and restart the service (`Restart-Service Delta`). Re-running `install-service.ps1` leaves `setup.json` untouched.

### First-time web setup

1. Open Delta: **Open Delta** in Setup, the URL `install-service.ps1` printed (e.g., `http://<hostname>:5180`), or your HTTPS reverse-proxy URL.
2. Choose a username and password.
3. Follow the steps (you can come back to them in **Settings → Set up guide**):
   - Say who Delta is for: **Just me** or **My household**.
   - Tell it your name, and write down your recovery key.
   - Paste your Claude (Anthropic) API key.
   - Press **Start**: Delta makes and connects your private space, and your home's shared one, itself.
   - For a household: choose what you share, and add the people you live with. Each gets a link to open.
   - Connect your phone, now or later.

Do this on the computer Delta is installed on, or at an `https://` address: browsers don't let other pages keep your recovery key safe. For everyone else to use the website from their own devices, give Delta an `https://` address ([Web Interface](#4-web-interface)).

To go from just you to a household later: **Settings → Your household → Set up a household**.

> **Lost admin password?** Run `& "<apps>\app\Delta.Agent.exe" reset-password` as Administrator on the server.
>
> **Health check:** `GET http://<server>:5180/api/health` (no auth required).

### Running locally in development

```powershell
dotnet run --project src/Core/Delta.Agent
```

Development mode listens on `http://127.0.0.1:5181` (see `src/Core/Delta.Agent/Properties/launchSettings.json`). If pointing at the installed server's `<data>` directory, run as Administrator so it can read the service-owned folder.

---

## 3. Workspaces

Every data source lives inside a workspace with its own database, secrets, and model key (see [workspaces.md](../architecture/workspaces.md)). A workspace can either be **Delta-managed** (running alongside the Delta core service) or **run elsewhere** on whichever machine has access to its data.

### Option A: Delta-managed workspace (installed alongside Delta Core)

For workspaces whose data can live on your Delta host, create them directly from the web UI or phone (**Settings → Add a space → Create on this server**). `DeltaHost` provisions an isolated `DeltaWorkspace-<name>` service and its ACL-locked folder alongside the Delta core automatically.

To install a Delta-managed workspace manually from PowerShell (as Administrator):

```powershell
./scripts/install-workspace.ps1 -Name hgc
```

Then pair it once from the host:

```powershell
& "<apps>\workspace-app\Delta.Agent.exe" workspace --name hgc pair --hub https://delta.example.com
```

### Option B: Standalone workspace run elsewhere (`DeltaWorkspace.exe`)

Run a sealed workspace directly on another device—such as a work laptop, a desktop PC, or another system—that has access to the data and credentials for that workspace, so sensitive data never leaves that machine unencrypted:

1. On that computer, get `DeltaSetup.exe` from the [latest release](https://github.com/uncled1023/DeltaAgent/releases/latest) or Delta's website (**Settings → Devices and security**).
2. Run it, tick **Workspace for another computer** and choose its folder. In a folder of your own it needs no administrator. The workspace's window opens when it's installed.
3. Generate a pairing code on Delta's website (**Settings → Add a space**), enter it in the workspace setup window, approve the fingerprint on your device, and configure its model key and connectors.

---

## 4. Web Interface

Delta's web interface (`src/Interfaces/Web/`) is bundled directly into `Delta.Agent`'s `wwwroot/` at build time—no Node.js build step is needed.

- On your LAN: `http://<server>:5180`
- From anywhere: place a reverse proxy (HTTPS / Cloudflare Tunnel / Tailscale Serve) in front of port `5180`. See [delta.md](../architecture/delta.md#reaching-delta-from-anywhere) and [pairing.md](pairing.md#the-website-and-its-account).

---

## 5. Desktop App

Delta's Windows desktop app hovers over your screen and opens a chat panel on click or `Ctrl+Alt+Space` (see [desktop.md](../interfaces/desktop.md)).

1. On that computer, get `DeltaSetup.exe` from the [latest release](https://github.com/uncled1023/DeltaAgent/releases/latest) or Delta's website (**Settings → Devices and security**).
2. Run it, tick **Desktop app** and choose its folder. Delta starts when it's installed, and with Windows after that.
3. On Delta's website, go to **Settings → Pair a new device**, then enter your Delta address and the 6-digit code in the desktop panel.

---

## 6. Android Phone App

Target platform: **Android** (API 26+, `.NET MAUI` `net10.0-android`) with native bindings for Garmin Connect IQ Mobile SDK and on-device AI (Gemini Nano / Gemma).

### One-time Android build setup

1. **JDK 17**:
   ```powershell
   winget install Microsoft.OpenJDK.17
   ```
2. **.NET MAUI Android workload**:
   ```powershell
   dotnet workload install maui-android
   ```
3. **Android SDK**:
   ```powershell
   dotnet build src/Interfaces/Phone/Delta.Phone/Delta.Phone.csproj `
     -t:InstallAndroidDependencies -f net10.0-android `
     -p:AndroidSdkDirectory="$env:LOCALAPPDATA\Android\Sdk" `
     -p:JavaSdkDirectory="C:\Program Files\Microsoft\jdk-17" `
     -p:AcceptAndroidSDKLicenses=True
   ```
   *(Adjust `-p:JavaSdkDirectory` to match your installed JDK 17 folder; `build.ps1` auto-detects `C:\Program Files\Microsoft\jdk-17*`.)*

### Build & install

```powershell
# Debug build
./src/Interfaces/Phone/build.ps1

# Build, install, and launch on a USB-connected phone (adb)
./src/Interfaces/Phone/build.ps1 -Install

# Self-contained arm64 sideload APK -> src/Interfaces/Phone/dist/Delta.apk
./src/Interfaces/Phone/build.ps1 -Sideload -Configuration Release
```

> Plain Debug APKs use fast deployment and will crash if copied by hand. Always use `-Sideload` when copying an APK directly to a phone.

### Pair with Delta

1. On Delta's website, go to **Settings → Pair a new device** to get a 6-digit code.
2. In the phone app, open **Settings → Connection**, enter your Delta address (internet HTTPS and/or home LAN HTTP), and enter the code.

---

## 7. Garmin Watch App

Target watch: **Forerunner 955 / Solar** (`fr955` — 260×260 round MIP display, max API 5.2, no mic/speaker; audio runs on the phone).

### Verified SDK versions

| Piece | Version | Source |
|---|---|---|
| Connect IQ SDK | 9.3.0 | https://developer.garmin.com/downloads/connect-iq/sdks/sdks.json |
| `fr955` max API level | 5.2 | https://developer.garmin.com/connect-iq/compatible-devices/ |
| Connect IQ Mobile SDK (Android) | `com.garmin.connectiq:ciq-companion-app-sdk:2.4.0` | Maven Central |
| .NET SDK / Android workload | 10.0+ / `maui-android` 10.0.20 | local |

### One-time watch setup

1. **JDK 17** (same as Android above).
2. **Connect IQ SDK**: run `%APPDATA%\Garmin\ConnectIQ\SdkManager\sdkmanager.exe`, sign in with a Garmin account, set SDK 9.3.0 as current, and download the *Forerunner 955 / Solar* device.
3. **Developer key** (kept at `%USERPROFILE%\.garmin\developer_key.der`, never committed):
   ```bash
   openssl genrsa -out developer_key.pem 4096
   openssl pkcs8 -topk8 -inform PEM -outform DER -in developer_key.pem -out developer_key.der -nocrypt
   ```
   Keep this key—updates must be signed with the same key.
4. *(Optional)* Install Garmin's **Monkey C** extension in VS Code and run `Monkey C: Verify Installation`.

### Build & test

```powershell
./src/Interfaces/Watch/build.ps1          # compile src/Interfaces/Watch/bin/Delta.prg
./src/Interfaces/Watch/build.ps1 -Run     # build and open in the Connect IQ simulator
./src/Interfaces/Watch/build.ps1 -Test    # run (:test) unit tests in the simulator
./src/Interfaces/Watch/build.ps1 -Release # build .iq package
```

### Option A: Test with the simulator + Android phone (ADB)

1. Enable **USB debugging** on your phone and confirm `adb devices` lists it.
2. Run `./src/Interfaces/Phone/build.ps1 -Install`.
3. Forward the simulator port: `adb forward tcp:7381 tcp:7381` (re-run after every reconnect).
4. Run `./src/Interfaces/Watch/build.ps1 -Run`, then choose **Connection → Start** (`Ctrl+F1`) in the simulator.
5. In the phone app, select **Simulator (ADB 7381)** and tap **Connect**.
6. Pair: on the phone tap **Settings → Watch → Pair a watch**, press **START** in the simulator, and confirm the matching code ([pairing.md](pairing.md#watch--phone)).
7. Hold **UP** → **Ping phone** to verify round-trip communication.

### Option B: Sideload onto a real FR955 watch

1. Ensure **Garmin Connect** is installed on the phone and paired with the watch.
2. Run `./src/Interfaces/Watch/build.ps1`, connect the watch via USB, copy `src/Interfaces/Watch/bin/Delta.prg` to `GARMIN\APPS\`, and unplug.
3. In the phone app, select **Wireless (real watch)** and tap **Connect**.
4. Pair from **Settings → Watch → Pair a watch**, press **START** on the watch, and confirm the code.

<details>
<summary>Connect IQ / FR955 technical notes</summary>

- Connect IQ 9.3's `Toybox.Audio` (API 6.0.3) and `ByteArray` `transmit()` (API 6.0) aren't available on the `fr955`, so watch messages are dictionaries of strings and numbers.
- `Garmin.ConnectIQ.Binding` pulls the AAR from Maven Central and adds `Xamarin.Kotlin.StdLib` for runtime Kotlin dependencies.
- Keep watch payloads concise to avoid `BLE_REQUEST_TOO_LARGE` / `BLE_QUEUE_FULL`.

</details>

---

## 8. Connectors

### Home Assistant

Full guide: **[docs/connectors/home-assistant.md](../connectors/home-assistant.md)**. Summary:

1. **Let Delta control the house**: in Home Assistant, enable **Settings → Devices & services → Model Context Protocol Server** with **only Device control (`assist`)** enabled. Save a non-admin HA long-lived token to `<data>\ha-token.txt` and set `HomeAssistantUrl` in `<data>\setup.json`.
2. **Let HA Assist talk to Delta**: copy `src/Connectors/HomeAssistant/custom_components/delta/` into your HA instance's `/homeassistant/custom_components/delta/`, restart HA, add the **Delta** integration, and pair it using a 6-digit code from Delta's website (**Settings → Pair a new device**).
3. *(Optional)* Import `scripts_home.yaml`, `scripts_delta.yaml`, and `automations_delta.yaml` from `src/Connectors/HomeAssistant/` for thermostat range presets and phone-control scripts.

### Message Bridge

Forwards Google Messages and Facebook Messenger into Delta (requires Go). Run PowerShell **as Administrator**:

```powershell
./scripts/install-bridge.ps1
```

Then pair/sign in once on the server:

```powershell
& "<apps>\bridge\delta-bridge.exe" pair-gmessages
& "<apps>\bridge\delta-bridge.exe" login-messenger
```

Sessions, cookies, and logs live in `<data>\bridge` (restricted to `SYSTEM` and `Administrators`; `Delta` and workspaces only receive read access to `bridge_key.txt`).

---

## 9. Publishing Signed Updates

Once Delta is installed, build, version-bump, sign, and publish updates for connected Desktop, standalone Workspace, and Android clients, and the Delta Setup its website offers, with one command (run PowerShell **as Administrator** on Delta's server):

```powershell
./scripts/publish-updates.ps1                     # Desktop + Workspace + Phone + Setup
./scripts/publish-updates.ps1 -Desktop -Workspace # specific components only
```

Commit the bumped version numbers in the `.csproj` files alongside your release. See [updates.md](updates.md) for details.

---

## 10. Troubleshooting

- **SQLite "database is locked" on Windows**: Windows Defender real-time scanning on `delta.db-wal` can stall writes. Move Delta onto an excluded drive or folder with `./scripts/move-delta.ps1 -AppsDir X:\Delta -DataDir X:\DeltaData`.
- **Delta Host rejects workspace actions after an encryption reset**: run `& "<apps>\app\Delta.Agent.exe" host --repin` as Administrator on the server so Host trusts the new owner key.
- **Watch shows `"Ping failed. Is the phone app running?"`**: ensure the phone app is connected and Garmin Connect is running/paired. With the simulator, re-run `adb forward tcp:7381 tcp:7381` and choose **Connection → Start**.
- **Phone log shows `"Watch app NOT installed"`**: the app ID in `src/Interfaces/Watch/manifest.xml` and `src/Interfaces/Phone/Delta.Phone/WatchLink/WatchApp.cs` must match.
- **Android APK closes on launch with `"Compressed assembly '<assembly_store>' is larger than when the application was built"`**: an incremental Release build produced a stale assembly-size table. Always build sideload APKs with `./src/Interfaces/Phone/build.ps1 -Sideload` (which forces a full rebuild).
- **Reading phone crash logs over Wi-Fi**: enable Developer options → Wireless debugging, run `adb pair <ip:pairport>`, `adb connect <ip:port>`, then `adb logcat -b crash -d`.
- **Build error `XARDF7024` (`cannot access ... generated\src`)**: a process (often the Connect IQ simulator) has that folder open as its working directory. Close it and rebuild.
