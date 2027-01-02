<div align="center">

# Moonlight for Windows

**A Moonlight / Sunshine streaming client for Windows**
WinUI 3 shell + native Win32 render window

![version](https://img.shields.io/badge/version-2027.01.02.0002-blue)
![platform](https://img.shields.io/badge/platform-Windows%20x64-lightgrey)
![runtime](https://img.shields.io/badge/runtime-.NET%208%20%2F%20WinUI%203-purple)
![license](https://img.shields.io/badge/license-GPLv3-green)
[![CI build](https://github.com/Apkeniqo/Moonlight-WinUI/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/Apkeniqo/Moonlight-WinUI/actions/workflows/build.yml)

[Download](https://github.com/Apkeniqo/Moonlight-WinUI/releases/latest) · [Issues](https://github.com/Apkeniqo/Moonlight-WinUI/issues) · [Changelog](https://github.com/Apkeniqo/Moonlight-WinUI/releases)

**English** | [简体中文](README.md)

</div>

---

## Contents

- [Overview](#overview)
- [What's New](#whats-new)
- [Features](#features)
- [Download & Install](#download--install)
- [Quick Start](#quick-start)
- [System Requirements](#system-requirements)
- [Build from Source](#build-from-source)
- [Project Layout](#project-layout)
- [Protocol Extensions](#protocol-extensions)
- [Known Limitations](#known-limitations)
- [Roadmap](#roadmap)
- [License](#license)
- [Credits](#credits)

## Overview

Moonlight for Windows is a Windows Moonlight client for low-latency streaming from
[Sunshine](https://github.com/LizardByte/Sunshine) hosts.

**Recommended host server**:

| Server | Recommendation | Notes |
|---|---|---|
| [Foundation Sunshine](https://github.com/AlkaidLab/foundation-sunshine) | **Preferred** | All extensions in this project (PyroWave, dynamic resolution, clipboard, display scaling, performance metrics) are developed against it; PyroWave is only supported here |
| [LizardByte Sunshine](https://github.com/LizardByte/Sunshine) | Supported | Standard Moonlight protocol: streaming, pairing and app lists work; experimental features such as PyroWave are unavailable |
| NVIDIA GameStream | Compatible | Legacy host protocol with reduced feature set (no dynamic resolution, no clipboard sync) |

- **UI layer**: WinUI 3 (Windows App SDK 1.7) with native Mica / Acrylic materials, dark system title bar and a card-based host/app browser;
- **Render layer**: a dedicated native Win32 window hosts the video (D3D11VA hardware decode + D3D11 texture present) to avoid XAML composition overhead and keep latency and stability predictable. The experimental PyroWave path can zero-copy Vulkan decoder output into a D3D11 shared texture;
- **Session layer**: built on [`moonlight-common-c`](https://github.com/moonlight-stream/moonlight-common-c), with extensions for dynamic resolution, clipboard sync and more;
- **Distribution**: self-contained executable with the Windows App SDK runtime bundled — no extra dependencies after installation.

## What's New

### 2027.01.02.0002 (stable release)

This release collects the updates since the previous stable release, **1.1.87**, focusing on virtual-clipboard file transfer and UI language.

- **Virtual clipboard files**: Multiple files and folders are supported with their names, folder structure and lengths preserved. Reads are positioned at the requested offset; after a file reaches its declared length the underlying stream is released, and later reads reopen it or skip to the requested position as needed. Incomplete listings, duplicate names, unreadable or missing sources and failed sends reject the whole batch with a message instead of silently sending only part of it.
- **Transfer validation**: When replying to a host chunk request, a source file whose size or modification time has changed, a short read or an out-of-range offset is reported as an error. Download responses handle chunked transfer encoding incrementally across reads; truncation, malformed framing or a length mismatch is no longer treated as success.
- **Polling and processing**: Clipboard polling runs faster for a short period after a file list is sent and stays fast while chunk requests are observed or still being processed; requests are handled in the background through a bounded queue, and polling returns to a conservative interval when idle. No transfer speed or resume support is promised. After receiving a host file list, local clipboard copies are no longer ignored for a fixed 4 seconds; only echoes of the app's own clipboard writes are skipped, identified by the clipboard sequence number.
- **UI language**: Settings offers Follow system, Simplified Chinese, Traditional Chinese, English and Japanese. The default follows the system display language, with other languages falling back to English.
- **Version and name**: Version numbers use Beijing time in the form `yyyy.MM.dd.xxxx`; this release is `2027.01.02.0002`. The app, installer and Windows shortcuts are now named **Moonlight for Windows**, while installer files keep the `MoonlightForPC-Setup-<version>.exe` name.

### 2026.12.31.0001 (local build)

Packaging assigns `yyyy.MM.dd.xxxx` in Beijing time, starting at `0001` daily. Ordinary compilation keeps the current version.

### 1.1.88 (local development build)

The app, installer and Windows shortcuts now use the name **Moonlight for Windows**.

### 1.1.87 (stable release)

- **Mouse settings**: The native streaming window now respects swapped mouse buttons and reversed scrolling. Changes apply immediately to sessions using global defaults. Named presets use their own mouse settings.
- **Pointer capture**: Choose automatic, forced or disabled capture. The native window now uses Raw Input for relative motion, releases the pointer on focus loss and reduces camera jumps when resuming from in-game menus. Hold `Ctrl+Alt+Shift` and press `Q` to release and suspend capture, `L` to force capture or `A` to restore automatic capture for this session.
- **Cards**: Drag paired PCs across rows to reorder them. The order is saved on drop. App cards now fade without blur at edges where more content is available.

### 1.1.83 (stable release)

This stable release collects all user-facing changes since the previous stable release, **1.1.80**:

- **Named stream presets**: Save the current streaming parameters as a named preset and manage presets from Settings; on a PC's Apps page, choose the global default or an existing preset, applied the next time a new stream starts. Temporary in-stream adjustments affect only the current session and never overwrite the active preset or global default; ports, certificates, logs, theme and card layout are not stored in presets.
- **Settings and UI**: Settings has a category rail that highlights the current section as you scroll and supports click-to-jump, with inertia for mouse-wheel and touch scrolling. App cards fade and blur at the edges while scrolling horizontally, according to the actual scrollable margin on each side. When maximized (not full screen), video and status overlays avoid the caption buttons.
- **Resume the original app only**: Automatic reconnect applies only to confirmed network interruptions and resumes only the original app that is still running; it never relaunches or switches apps. Host-reported app exit, host or app errors, explicit refusals and a stopped service do not trigger reconnect.
- **HDR / SDR and Main10**: Correct the YCbCr range, chroma centre and colour matrices for BT.2020/PQ and BT.709/SDR; add the BT.2100 HLG OOTF; update HDR parameters for PyroWave's three planes; fix SDR→PQ gamut conversion; track HDR state per frame and remove fabricated static HDR metadata. Software-decoded HEVC Main10 is uploaded as P010 and shares the HDR output pipeline. Fixes cover target displays in multi-monitor setups, swap-chain failure, 10-bit software decoding and persistent-settings isolation. If the target display has HDR disabled or the codec cannot carry HDR, the current session uses SDR without changing the saved preference.
- **Unified gamepad settings and advanced feedback**: The separate Xbox and DualSense switches are merged into one "Enable gamepad" switch (either switch on in legacy settings counts as on; changes apply to the next stream). LED lighting, motion and battery reporting follow actual device capabilities. Adaptive triggers are used only with a genuine DualSense / DualSense Edge in a DS5-identity session; forwarded lighting does not mean adaptive triggers were sent or applied.
- **Raw PCM haptics over USB (experimental)**: Available only for a genuine DualSense / DualSense Edge over USB with a matching ready four-channel, 48 kHz audio endpoint and completed capability negotiation. It also requires matching game output and Foundation Sunshine's native DualSense component. Bluetooth has no raw PCM path and uses ordinary motor fallback only. Advanced gamepad capabilities are not claimed to be hardware-verified.

**How to use**

1. **Presets**: Adjust streaming parameters in Settings and click "Save as preset"; use "Manage presets" to rename, overwrite or delete presets. On a PC's Apps page, choose "Global default" or an existing preset from the "Preset" selector at the top; it applies the next time a new stream starts.
2. **Settings and gamepads**: Click the category lines on the right of Settings to jump to a section. Before streaming with a controller, turn on "Enable gamepad" in Settings and optionally choose a virtual gamepad type (Auto / Xbox 360 / DS4 / DS5). DualSense advanced features require the matching host component; actual behaviour depends on the device, host and game.
3. **HDR**: Choose HDR10 (PQ) or HLG in Settings. The host must support HEVC Main10, and HDR must be enabled for the current display in Windows. Otherwise the current session uses SDR and keeps the saved preference.

### 1.1.80 (released)

This release focuses on **gamepad support**:

- **Up to four gamepad slots**: up to four controllers are detected automatically and assigned free slots (0–3). Controllers can be hot-plugged while streaming; a freed slot can be reused, and a controller ignored while all slots are full is retried once a slot opens.
- **Xbox and PlayStation controllers**: Xbox / XInput-compatible controllers and PlayStation controllers such as DualSense and DualShock are supported. Buttons, sticks and triggers are forwarded; left/right motor rumble (plus trigger motors where the device supports them) and touchpad input from touchpad-equipped PlayStation controllers (up to two fingers on DualSense) depend on device capabilities and host support.
- **Neutral input on focus loss**: when the stream window is not in the foreground, gamepad input is forced neutral (buttons and triggers zeroed, sticks centred, touch cancelled, rumble stopped). Returning to the stream window immediately resumes real input and the latest rumble.
- **Reliable session lifecycle**: every stream start, reconnect and restart with new parameters re-enumerates gamepads and hands the launch bitmap to the host (used by `/launch` and `/resume`). Before stopping or exiting, gamepad polling is suspended and its state cleared so stale input or vibration does not carry over into the next session. Demo streams do not enable gamepads.
- **Settings switches**: the Settings page gains separate Xbox and DualSense gamepad switches, on by default and applied at the next stream start (the DualSense switch also covers DualShock and other PlayStation controllers).
- **Streaming continues regardless**: with no controller attached you can hot-plug one at any time; only a failed SDL initialization disables gamepad input, and video, keyboard and mouse keep working.

> Not supported: adaptive triggers / haptics, gyro, and DualSense PCM audio haptics.

### 1.1.79.57 (previous release)

Compared with the previous stable release **1.1.78.1** (including fixes after the last push, **1.1.79.10**), that release included:

- **LAN discovery**: the Computers page sends mDNS queries (`_nvstream._tcp` / `_moonlight._tcp`), excludes local addresses, and lists devices awaiting pairing. Selecting a device fills its address and port and continues through explicit PIN pairing.
- **Shared pairing identity protection**: removing a PC or cancelling pairing no longer deletes the shared certificate, private key, or device ID. Credentials live in one authoritative directory; legacy credentials are validated and migrated as a complete set, and certificate/key/ID generations are never mixed.
- **Certificate validation and error classification**: TLS host pinning is isolated per request and thread and resolves the exact target port. Network/TLS failures, missing pins, pin mismatches, and real host `401` responses are distinguished instead of treating network faults as "not paired". Fixed concurrent hosts sharing the wrong pin, wrong port selection for autostart/aliases, hard-coded device IDs, and plaintext PINs in logs.
- **Streaming and reconnect stability**: a dedicated native render thread removes the UI pump limit for high frame rates, with the frame-rate cap raised to 500 fps. Keyframe gating, decoder flushing, swap-chain and PyroWave shared-texture lifetimes were hardened to reduce post-reconnect green frames, green strips, blurry fullscreen output, zero FPS readings, and shutdown hangs. Disconnect, recovery, and overlay state are separated; recovery requires sustained healthy frames, and streaming ends after the fifth failed retry.
- **Runtime resolution and bitrate changes**: resolution changes use the control stream only and are saved after a valid frame at the requested size is observed; failures keep the current stream instead of reconnecting. Stall detection is paused during the switch to avoid false reconnects and shutdown deadlocks. Bitrate changes are serialized/coalesced, and success/failure is shown according to the host response rather than saving unconfirmed requests as successful.
- **Window and interaction fixes**: the native stream window first appears only after its material and black frame are ready, avoiding a white startup flash. Fixed device-card hover clipping in the scrolling area and kept pending/failed control-panel states consistent.

## Features

### Streaming

| Capability | Details |
|---|---|
| Video decoding | H.264 / HEVC / AV1 with D3D11VA hardware decoding and software fallback |
| HDR | HDR10 (PQ) and HLG: 10-bit swap chain and BT.2020/PQ output; SDR content is converted to PQ (203-nit reference white), HLG is decoded and converted to PQ, and HDR10 is passed through. The performance overlay shows the active HDR format; fullscreen/window/maximize transitions avoid white flashes |
| PyroWave (experimental) | Intra-only experimental path, **requires Foundation Sunshine**. Decoder output is presented directly; GPU zero-copy (three shared textures for Y/Cb/Cr, Vulkan → D3D11) is **enabled by default** — set `ML_PYROWAVE_GPU=0` to force CPU readback. The render path is selected from the transport information actually received; it does not restart on its own because of a general connection failure or timeout |
| Audio | Opus decoding → WASAPI shared-mode output |
| Resolution | Runtime dynamic switching (`0x5506`); bitrate can be changed without reconnecting |
| Display | Aspect-ratio preservation, letterbox filled with the window material, windowed / fullscreen switching |
| Input | Keyboard and mouse (absolute / relative modes, automatic pointer lock, wheel, sensitivity, button swap) |
| Gamepad | Up to four slots for Xbox / PlayStation controllers (DualShock, DualSense): buttons, sticks, triggers, rumble feedback and touchpad; neutral input on focus loss and hot-plugging while streaming. Settings has one unified "Enable gamepad" switch (applies to the next stream); only failed SDL initialization disables gamepad input, without affecting streaming. Advanced feedback follows real device capabilities: adaptive triggers (genuine DualSense / DualSense Edge with a valid DS5 identity only), LED lighting, motion and battery reporting. Raw PCM haptics over the four-channel 48 kHz USB endpoint is experimental, requiring a matching ready physical endpoint and cooperation from the game and Foundation Sunshine's native DualSense component; Bluetooth has no raw PCM, and forwarded lighting does not mean triggers were sent or applied. No hardware verification is claimed |
| Cursor | Local cursor mode (host-pushed shape) or in-video composition |
| Clipboard | Two-way text, image, and **file** sync (`0x5508`): files use the virtual clipboard (`FileGroupDescriptorW` + delayed `FileContents`) and transfer starts only on paste. Multiple files and folders are supported with names, folder structure and lengths preserved; reads follow the requested offset and detect truncation. Incomplete listings, duplicate names, unreadable or missing sources and failed sends reject the whole batch with a message. The default batch limit is 1 GB (configurable) |
| File transfer | Bidirectional host ⇄ client transfer: paste host-copied files on the client (delayed fetch and the system copy dialog), or paste client-copied files on the host (kind 4 offer + kind 5 chunk replies). Download responses handle chunked encoding across reads, and truncation or a length mismatch is treated as failure; a source that changes, an out-of-range offset or a short read during chunk replies is reported as an error; clipboard polling speeds up after a file list is sent and while chunks are processed, with requests handled in the background through a bounded queue. No transfer speed or resume support is promised; requires Foundation Sunshine and the Panel agent |
| Touch | Multi-touch: `WM_TOUCH` + `WM_POINTER*` dual reporting (coordinates normalized to the video area) |
| Non-standard ports | RTSP/video/control/audio ports follow the host response; HTTPS is derived as HTTP − 5; multiple hosts sharing an IP with different ports are supported |
| Multiple addresses | Each PC can keep several addresses (old IPs and added hostnames are preserved); probes and connections try them in parallel, and streaming does not require re-pairing |
| Host certificate pinning | SHA-256 pinning keyed by address and HTTP port, checked strictly per HTTPS request; missing or mismatched pins fail closed. PIN pairing only completes against the certificate validated by the challenge |
| Pairing identity protection | Certificate, private key, and device ID form one shared identity. Legacy credentials are verified and migrated as a set with atomic writes and protection for existing credentials. Removing a PC, cancelling pairing, or a network failure never rotates the shared identity; HTTP and streaming use the same stable device ID |
| Fallback notices | Hardware→software decode fallback, PyroWave GPU fallback, and HDR downgrade appear as transient capsules near the bottom centre without dimming the picture |
| Performance overlay | FPS / bitrate / network latency / packet loss / decode time, with adjustable position and opacity |
| Frame rate | The configured target is sent directly to the host; up to 500 fps with 144/165/180/240/360 presets; a dedicated native render thread is no longer bounded by the UI thread's 60 Hz tick |
| Reconnect | At **1.5 s** of receive silence, probe silently without showing the overlay (without waiting for MLC's 10-second TCP timeout); show the overlay only once a reconnect is confirmed. Reconnect only when there is evidence of a network interruption, and resume only the original app that is still running (never relaunch or switch apps). Recover after sustained decoded frames (two consecutive ticks with new packets and decoded frames), with at most 5 retries. Keyframe gating, decoder flushing, and swap-chain/PyroWave resource rebuilds reduce green frames, green strips, and shutdown hangs; host `minimum_fps_target` should be configured to sustain the target rate |

### UI

- Four window materials: Mica / Mica Alt / Acrylic / solid color, shared by the main window and the stream window;
- System title bar with extended content; window border follows the system dark theme;
- Splash transition and page transitions following the Windows Page Refresh guidance;
- Unified refresh button and online probing on both the host and app pages;
- Pairing flow (PIN + client certificate), app list with covers, and remote termination of running apps;
- Re-adding an already paired host updates its address instead of pairing again;
- Single instance: launching again activates the existing window;
- Settings page supports mouse wheel, scrollbar and touch dragging with inertia;
- Stream presets: save the current streaming parameters as a named preset in Settings and manage presets; choose the global default or an existing preset per PC on the Apps page (applies to the next new stream). Temporary in-stream menu adjustments do not overwrite the active named preset or the global default; ports, certificates, logs, theme and card layout are not stored in presets;
- UI language: Follow system, Simplified Chinese, Traditional Chinese, English or Japanese (Follow system by default; other languages fall back to English);
- Wake-on-LAN.

### Installation & maintenance

- Custom dark split-pane installer with a configurable install path, pre-filled when already installed;
- Detects a running instance and offers to close it before continuing;
- Staged progress (extract / registry / shortcuts / uninstall entry);
- The finish button switches to Open / Close with no extra dialogs;
- Silent install and command-line uninstall are supported (see below).

## Download & Install

Grab `MoonlightForPC-Setup-<version>.exe` from
[Releases](https://github.com/Apkeniqo/Moonlight-WinUI/releases/latest) and run it.

Starting with v2027.01.02.0002, the app is called **Moonlight for Windows**. The installer filename is unchanged. New installations use the new name for the default folder, while upgrades keep the original path, pairings, settings and presets. Use the actual installation path when uninstalling.

> The installer is **unsigned** (Authenticode status `NotSigned`), so Windows may warn about an unknown publisher or show a SmartScreen warning. Download only from this repository's Releases page and verify the publisher's checksum: compute the SHA-256 with `Get-FileHash .\MoonlightForPC-Setup-2027.01.02.0002.exe -Algorithm SHA256` and compare it with the value published by the publisher; do not run the file if the source or checksum does not match.

Silent install and uninstall:

```powershell
# Silent install to the default path
MoonlightForPC-Setup-2027.01.02.0002.exe /silent

# Silent install to a custom path
MoonlightForPC-Setup-2027.01.02.0002.exe /silent /dir="D:\Apps\Moonlight for Windows"

# Uninstall
& "C:\Program Files\Moonlight for Windows\Uninstall.exe" /uninstall
```

## Quick Start

> [Foundation Sunshine](https://github.com/AlkaidLab/foundation-sunshine) is recommended on the host side (see the comparison table above).

1. Install and start Sunshine on the **host** and add the apps you want to stream;
2. Open Moonlight for Windows → the Computers page lists paired PCs together with PCs discovered on the same LAN; an unpaired PC has a lock of the same size over its icon, and clicking it starts pairing. You can also click "Pair PC" to enter its address manually;
3. The client shows a 4-digit PIN — enter it in the Sunshine web UI on the host to finish pairing;
4. Confirm the host is online on the hosts page → open the host page → pick an app to start streaming;
5. While streaming, move the mouse to the top-right corner to reveal the gear menu, or watch the performance overlay.

## System Requirements

| Item | Requirement |
|---|---|
| OS | Windows 10 1809+ / Windows 11 (x64) |
| GPU | A GPU with D3D11VA hardware decoding (HEVC / AV1 need hardware support); PyroWave requires a Vulkan 1.1+ device |
| Disk | About 200 MB |
| Network | Wired gigabit LAN preferred; 5 GHz / Wi-Fi 6 for wireless |
| Gamepad (optional) | Xbox / XInput-compatible controller or PlayStation controller (DualShock / DualSense), up to four |

The client is self-contained: **no** .NET runtime or Windows App SDK runtime is required.

## Build from Source

### Prerequisites

- Visual Studio 2022+ (.NET desktop development + Desktop development with C++ + Windows SDK)
- .NET 8 SDK
- CMake (used to build `moonlight-common-c`; the copy bundled with VS works)
- PyroWave (required to build the native layer; experimental intra codec): the source tree defaults to `deps\pyrowave` inside this repository. Extract the dependency bundle used by CI there, or point `PYROWAVE_ROOT` at an existing source tree. `build-native.bat` fails and stops if the source tree is missing

### 1. Build the native layer

```bat
cd native
build-mlc.bat         :: moonlight-common-c + enet -> native/mlc-build
build-native.bat      :: mlrender.dll (must run after the step above; invokes build-pairtls.bat at the end)
build-pairtls.bat     :: pairtls.dll (can be rebuilt separately; OpenSSL HTTPS client)
```

### 2. Build the app

You can also run `build.bat` in the repository root, which locates the VS MSBuild and does a full `-restore` build.

> You must use the MSBuild shipped with Visual Studio; `dotnet build` lacks the PriGen task and fails with `MSB4062`.

```powershell
& "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe" `
    -restore MoonlightWinUI.csproj /p:Configuration=Debug /p:Platform=x64
```

### 3. Package the installer

```powershell
# Clean -> build -> package (reads the VERSION file automatically)
powershell -ExecutionPolicy Bypass -File tools\package-release.ps1
```

The output lands in `dist\MoonlightForPC-Setup-<version>.exe`.

### 4. GitHub Actions (CI)

Push to `main`, push a version tag `v*`, or trigger the `build` workflow manually to build everything in the cloud:

```text
.github/workflows/build.yml
  checkout → .NET 8 → download PyroWave deps → build-mlc.bat
  → build-native.bat → package-release.ps1 → upload installer artifact
```

- **`main` or manual dispatch**: builds the native layer, WinUI app and installer, then uploads the `MoonlightForPC-Setup` artifact (no Release is created automatically);
- **`v*` version tag**: runs the same build and artifact upload, then publishes or updates the matching GitHub Release with `docs/RELEASE_NOTES.md` as its body;
- Check the CI badge above and the [Actions run history](https://github.com/Apkeniqo/Moonlight-WinUI/actions/workflows/build.yml) for the current status. GitHub retains artifacts only for a limited time; rebuild if an artifact has expired.

The PyroWave sources and Granite submodules are too large to keep in the repository, so CI downloads
`pyrowave-deps.zip` (headers + prebuilt static libs) from the release tag `pyrowave-deps-v1` and extracts
it into the `deps\pyrowave` directory inside the repository. When the PyroWave version changes, regenerate the
bundle with:

```powershell
pwsh -File tools\bundle-pyrowave-deps.ps1   # output: dist\pyrowave-deps.zip
```

Then replace the asset on the `pyrowave-deps-v1` release.

### 5. Automated gamepad regression (optional)

No physical controller is needed: SDL3 virtual joysticks drive the production input router and rumble path in isolation, covering 38 test cases:

```powershell
dotnet run --project tools\GamepadTests\GamepadTests.csproj -c Release
```

These tests are independent of the app build. See [`tools/GamepadTests/README.md`](tools/GamepadTests/README.md) for isolation details, coverage and assertions.

## Project Layout

```
MoonlightWinUI (C# / WinUI 3)
├── App.xaml(.cs)          App entry, single-instance mutex, splash and window startup
├── .github/workflows/     GitHub Actions build pipeline
├── src/
│   ├── Windows/           Main window, stream window, control panel
│   ├── Net/               Host HTTP and pairing (HostApi / Pairing / NativeTls / HostStore / WakeOnLan)
│   ├── Streaming/         Streaming plumbing and settings (VideoSurface / StreamSettings / GamepadInput / SdlGamepad / GamepadRouter / GamepadBridge / ScreenInfo)
│   ├── Ui/                App cards and layout panels (FluentCard / HorizontalGridPanel / AdaptiveWrapPanel)
│   └── Interop/           Win32 input and window subclassing
├── tools/
│   ├── installer/         Installer (single-file exe with the app payload embedded)
│   ├── GamepadTests/      Virtual Xbox / DualSense gamepad regression (never touches real devices)
│   ├── GamepadBridgeTests/ Offline export and boundary checks for the native gamepad bridge
│   ├── package-release.ps1        Clean + build + package
│   └── bundle-pyrowave-deps.ps1   Builds the CI PyroWave dependency bundle
├── docs/                  Development notes (HANDOFF / CARD-LAYOUT / PROGRESS) and screenshots
└── native/
    ├── mlrender.cpp       D3D11 decoding, texture present, child window and input (touch/mouse forwarding)
    ├── mlsession.cpp      moonlight-common-c session wrapper, extension messages
    ├── mlaudio.cpp        Opus decoding + WASAPI playback
    ├── streamwin.cpp      Win32 stream window (title bar, fullscreen, aspect, material, reconnect overlay)
    ├── hud.cpp            Performance overlay
    ├── perfcard.cpp       Floating performance card
    ├── pairtls.cpp        OpenSSL HTTPS requests (pairing / clipboard)
    └── third_party/       Third-party dependencies (moonlight-common-c, FFmpeg headers, ...)
```

## Protocol Extensions

| Message | Purpose |
|---|---|
| `0x5506` | Dynamic parameters (resolution, bitrate, HDR white point) |
| `0x5507` | Resolution change notification (host → client, triggers decoder rebuild) |
| `0x5508` | Clipboard sync (text / PNG / blob references / file offers and chunk requests) |
| `VIDEO_FORMAT_PYROWAVE` (`0x00010000`) | Experimental PyroWave intra codec, negotiated through SDP `x-ss-pyrowave.*` attributes (protocol / bitstream / payload versions, capability bits, max packet size) |

HTTP endpoints:

| Endpoint | Purpose |
|---|---|
| `GET /serverinfo` (47989) | Host information and pairing state |
| `GET /applist` (47984, requires client certificate) | App list and covers |
| `POST /api/v1/clipboard/blob` | Upload clipboard image |
| `GET /api/v1/clipboard/blob/<id>` | Download clipboard image |
| `POST /display-scale` | Host display scaling |

## Known Limitations

- **Windows x64 only**;
- **Gamepads**: rumble feedback and the DualSense touchpad depend on host support. Adaptive triggers (genuine DualSense / DualSense Edge with a valid DS5 identity only), LED lighting, motion and battery reporting follow actual device capabilities. Raw PCM haptics over the four-channel 48 kHz USB endpoint is experimental: the physical endpoint must match the controller and be ready, and it also depends on game output plus Foundation Sunshine's native DualSense component and supporting transport components. Bluetooth provides no raw PCM and uses ordinary motor fallback only. Forwarded lighting does not mean adaptive triggers were sent or applied, and no hardware verification is claimed for these advanced capabilities. Controllers can still be hot-plugged at any time while streaming; only a failed SDL3 initialization disables gamepad input, and streaming continues as usual (the unified "Enable gamepad" switch in Settings disables gamepads);
- **LAN discovery is IPv4-only** (excluding `169.254/16` link-local networks): if mDNS is filtered by the router or UDP 5353 is blocked by a firewall, add the host manually;
- **Microphone input is not supported yet** (speaker output is supported);
- **PyroWave GPU zero-copy is enabled by default**: set `ML_PYROWAVE_GPU=0` to force CPU readback;
- **The installer is unsigned** (Authenticode status `NotSigned`): Windows may warn about an unknown publisher or show a SmartScreen warning. Download only from this repository's Releases page and verify the publisher's checksum; do not dismiss warnings for files whose source or checksum does not match (SignPath / Azure Trusted Signing applications are in progress);
- **Logs** live under `%LOCALAPPDATA%\MoonlightForPC`; the program directory is not used for logs;
- **Host file transfer** requires Foundation Sunshine with `file_transfer`, `clipboard_sync`, and the Panel agent; the default batch limit is 1 GB (0 = unlimited); transfer speed depends on the host, network and disks, and resume is not promised;
- **Settings may live in three candidate locations**: `%LOCALAPPDATA%\MoonlightForPC` → `%TEMP%\MoonlightForPC` → the program directory, using the first one that is writable.

## Roadmap

| Feature | Status |
|---|---|
| Code signing (SignPath / Azure Trusted Signing) | In preparation |
| Gamepad support (Xbox / PlayStation) | Completed (1.1.83): up to four slots with buttons / sticks / triggers / rumble feedback and the DualSense touchpad; unified "Enable gamepad" switch, adaptive triggers / LED lighting / motion / battery reporting according to actual device capabilities, and experimental raw PCM haptics over USB four-channel 48 kHz audio endpoints (no hardware verification claimed) |
| HDR support (HDR10 / HLG) | Completed (1.1.72.1); white-flash fix in 1.1.73 |
| Multiple host addresses | Completed (1.1.74) |
| Host certificate pinning | Completed (1.1.72.1); strict per-request isolation and identity protections in 1.1.79.57 |
| mDNS LAN discovery | Completed: actively queries `_nvstream._tcp` / `_moonlight._tcp`, excludes local machine addresses, and lists other devices on the Computers page |
| Microphone support | Planned |

## License

This project is licensed under the **GNU General Public License v3.0** — see [LICENSE](LICENSE).

Bundled components such as `moonlight-common-c`, FFmpeg and OpenSSL remain under their own licenses.

## Credits

- [moonlight-common-c](https://github.com/moonlight-stream/moonlight-common-c) — session protocol library
- [Sunshine](https://github.com/LizardByte/Sunshine) — host implementation
- [moonlight-qt](https://github.com/moonlight-stream/moonlight-qt) — desktop client reference
- [moonlight-vplus](https://github.com/qiin2333/moonlight-vplus) — protocol extensions and touch implementation reference
