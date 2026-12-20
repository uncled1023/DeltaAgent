# Dev setup: the phone and watch apps

This page builds and installs Delta's clients. The Delta service itself is
installed with `scripts/install-service.ps1`; see
[delta.md](../architecture/delta.md#operating-it).

Target watch: **Forerunner 955 / Solar**, Connect IQ product id `fr955`. One
device id covers both models. Specs: 260×260 round MIP display (64 colors),
touch, 5 buttons, max API 5.2, no microphone or speaker.

Target phone: **Android**. The app is .NET MAUI (`net10.0-android`) with a .NET
binding of Garmin's Connect IQ Mobile SDK for Android.

## Verified versions (2026-11-23)

| Piece                        | Version | Source |
|------------------------------|---------|--------|
| Connect IQ SDK               | 9.3.0 (2026-10-20) | https://developer.garmin.com/downloads/connect-iq/sdks/sdks.json |
| fr955 max API level          | 5.2     | https://developer.garmin.com/connect-iq/compatible-devices/ |
| Connect IQ Mobile SDK (Android) | `com.garmin.connectiq:ciq-companion-app-sdk:2.4.0` (2026-03-25) | Maven Central |
| .NET SDK / Android workload  | 10.0.302 / `maui-android` 10.0.20 | local |

Notes:
- Connect IQ 9.3's `Toybox.Audio` needs API 6.0.3, and `transmit()` with a
  ByteArray needs API 6.0. Neither is available on the fr955. Messages are
  dictionaries of strings and numbers.
- The Mobile SDK AAR's POM declares no dependencies but uses `kotlin.*` at
  runtime, so the binding adds the `Xamarin.Kotlin.StdLib` NuGet package.
- The AAR merges its own `<queries>` entry for `com.garmin.android.apps.connectmobile`
  into the APK manifest, along with `IQGarminBindingService` and `AutoUIDialogHostActivity`.
- Garmin publishes no numeric size limit for messages. The error codes are
  `BLE_REQUEST_TOO_LARGE` and `BLE_QUEUE_FULL`, so keep watch payloads short.

## One-time setup (already done on the dev box)

1. **JDK 17**: `winget install Microsoft.OpenJDK.17`. Connect IQ 9.x and the
   Android build both need it. The scripts find it automatically.
2. **Connect IQ SDK**: run the SDK Manager (`%APPDATA%\Garmin\ConnectIQ\SdkManager\sdkmanager.exe`),
   sign in with your Garmin account, set SDK 9.3.0 as current, and download the
   *Forerunner 955 / Solar* device.
3. **Developer key**: this is at `%USERPROFILE%\.garmin\developer_key.der`. It is
   never committed. To make a new one:
   ```bash
   openssl genrsa -out developer_key.pem 4096
   ```
   ```bash
   openssl pkcs8 -topk8 -inform PEM -outform DER -in developer_key.pem -out developer_key.der -nocrypt
   ```
   Keep this key. Store and sideload updates must be signed with the same key.
4. **.NET MAUI Android workload**: `dotnet workload install maui-android`.
5. **Android SDK**: from `src/Interfaces/Phone/Delta.Phone`, run
   `dotnet build -t:InstallAndroidDependencies -f net10.0-android -p:AndroidSdkDirectory=%LOCALAPPDATA%\Android\Sdk -p:JavaSdkDirectory=<jdk17> -p:AcceptAndroidSDKLicenses=True`.
   `adb` is then at `%LOCALAPPDATA%\Android\Sdk\platform-tools\adb.exe`.
6. **Optional: VS Code** with Garmin's *Monkey C* extension, for editing and
   debugging the watch app. Run "Monkey C: Verify Installation".

## Build

```powershell
./src/Interfaces/Watch/build.ps1          # src/Interfaces/Watch/bin/Delta.prg (fr955)
```
```powershell
./src/Interfaces/Watch/build.ps1 -Run     # build + launch the Connect IQ simulator with the app
```
```powershell
./src/Interfaces/Phone/build.ps1          # phone APK (bin/Debug/net10.0-android)
```
```powershell
./src/Interfaces/Phone/build.ps1 -Install # build, install and launch on the USB-connected phone
```

## Phase 1 test, option A: simulator + your phone over USB

This proves the bridge without touching the real watch. The Connect IQ
simulator talks to the phone through an ADB port forward. Android only.

1. On the phone, enable Developer options and **USB debugging**. Plug it into
   the PC, then accept the "Allow USB debugging" prompt.
2. Check that `adb devices` lists the phone.
3. Run `./src/Interfaces/Phone/build.ps1 -Install`.
4. Run `adb forward tcp:7381 tcp:7381`. Redo this after every reconnect.
5. Run `./src/Interfaces/Watch/build.ps1 -Run`. In the simulator, choose
   **Connection → Start** (Ctrl+F1).
6. In the phone app, pick **Simulator (ADB 7381)**, then tap **Connect**. The
   log should list the simulator device and say the watch app was found.
7. Pair the simulated watch: on the phone, tap **Settings → Watch → Pair a
   watch**. In the simulator, press **START** (the top-right button or
   Enter), then confirm the code on the phone ([pairing.md](pairing.md)).
8. Hold UP → **Ping phone**. The watch shows "pong from phone HH:mm:ss" and
   the round-trip time. The phone log shows `← ping` / `→ pong`.

## Phase 1 test, option B: real watch + phone

1. The phone needs **Garmin Connect** installed, with the 955 paired.
2. Sideload the watch app:
   1. Run `./src/Interfaces/Watch/build.ps1`.
   2. Connect the watch over USB and copy `src/Interfaces/Watch/bin/Delta.prg` to
      `GARMIN\APPS\` on the watch.
   3. Unplug it. The app appears in the watch's app list.
3. Install the phone app. Either:
   - run `./src/Interfaces/Phone/build.ps1 -Install` over USB/adb, or
   - run `./src/Interfaces/Phone/build.ps1 -Sideload -Configuration Release` and copy
     `src/Interfaces/Phone/dist/Delta.apk` to the phone. Open it there and allow
     "install unknown apps" for the app you opened it from.

   A plain Debug APK won't run if you copy it by hand, because of fast
   deployment. `-Sideload` embeds the assemblies and builds arm64 only. The
   Debug sideload APK is about 44 MB; the trimmed Release one is about 17 MB
   and is signed with the Android debug key.

   In the app, pick **Wireless (real watch)**, then tap **Connect**.
4. Pair the phone with Delta. On Delta's website, signed in (the first visit
   creates the account), go to **Settings → Pair a new device**, then enter
   the code in the app under **Settings → Connection**.
5. Pair the watch: tap **Settings → Watch → Pair a watch** on the phone,
   open Delta on the watch and press START, and confirm that both show the
   same code ([pairing.md](pairing.md)).
6. On the watch, hold UP and choose **Ping phone**. You get a pong and a
   vibration.

## Troubleshooting

- **Watch shows "Ping failed. Is the phone app running?"**: the phone app isn't
  connected, or Garmin Connect isn't running or paired. With the simulator,
  re-run the `adb forward` and press *Connection → Start* again.
- **The phone log shows "Watch app NOT installed"**: the app id in
  `src/Interfaces/Watch/manifest.xml` and `phone/.../WatchLink/WatchApp.cs` must match.
- **The app closes immediately at launch, and logcat shows "Compressed assembly
  '<assembly_store>' is larger than when the application was built"**: an
  incremental build left a stale size table in the native code. Do a clean
  Release build. `-Sideload` now always rebuilds from scratch.
- **Reading crash logs over Wi-Fi**: on the phone, turn on Developer options →
  Wireless debugging. Run `adb pair <ip:pairport>` and enter the code, then
  `adb connect <ip:port>`. The crash log is in `adb logcat -b crash -d`.
- **Build error XARDF7024, "cannot access ... generated\src"**: a process
  has that folder as its working directory. This happened when the Connect IQ
  simulator was launched from a shell sitting in that folder. Close it and
  rebuild.
- **No Android emulator on this dev box**: it needs Windows Hypervisor
  Platform, which is off on this server. Use a real phone (option A or B).
