# Native Windows frontend

This directory contains the first WinUI 3 frontend for Lan Mouse. It talks to the existing Rust service through the JSON-lines IPC protocol on `127.0.0.1:5252`; the network protocol and input backends remain in Rust. GTK is disabled for the Windows engine build.

## Current interface

- Add a peer by hostname or IP and assign it to a screen edge
- Show connection state and whether a peer is enabled
- Enable/disable and remove peers
- Show this computer's DTLS fingerprint
- Ask before authorizing an incoming peer, and display its fingerprint for comparison
- Synchronize plain-text clipboard contents with enabled, authorized peers

This is an early implementation. It does not yet expose every GTK setting (authorized-peer management, port editing, hooks, and detailed capture/emulation errors still need dedicated UI). It also needs interactive testing against a second computer before release.

## Build on Windows

Install the stable Rust toolchain, .NET 10 SDK, and Visual Studio 2026 with the WinUI / Windows App SDK workloads and Desktop development with C++. Then run from this directory:

```powershell
.\build-windows.ps1
```

The script builds `lan-mouse.exe` without the GTK feature and creates an unsigned x64 MSIX plus a Store upload archive under `LanMouse.App/AppPackages/`. Use `-NoPackage` to publish an unpackaged development build. The MSIX targets Windows 10 version 1809 (build 17763) or later. The GPL license is included in the package under `Licenses/LICENSE`.

## Install the local test build

The build script's MSIX is unsigned. To install a local test build, sign it with a test certificate whose subject matches the `Publisher` in `Package.appxmanifest`, add that certificate to Local Computer > Trusted People, then install the `.msix` with `Add-AppxPackage`. Machine-wide trust is required for the full-trust app and applies to all Windows accounts on that PC. Repeat the certificate trust and install steps on each PC. The `.msixupload` Store archive remains separate and unsigned.

## Microsoft Store readiness

The current package uses the template identity `LanMouse.Native` / `CN=Lan Mouse Project`. Replace it with the identity assigned to the product in Partner Center before uploading. The app icon set is present, but the privacy listing and final Partner Center submission still need to be completed. The app also needs Windows App Certification Kit checks and testing of packaged networking, startup, and input capture. Lan Mouse uses GPL-3.0-or-later; ship the corresponding license and source offer with distributed builds.

Windows Firewall setup is intentionally not automated in this first pass. Lan Mouse needs inbound LAN traffic on its configured service port (4242 by default); document the allow rule for users and validate the Store policy path before adding a package firewall extension, which may require restricted-capability approval.
