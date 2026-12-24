<div align="center">
  <img src="src/UUUsbRedirector.App/Resources/relay-logo.png" alt="USB Relay" width="96">

  # USB Relay

  **USB without boundaries.**

  Windows USB redirection over Radmin VPN · By **Unofficial Ujjwal**

  [Download installer](https://github.com/unofficialujjwal/usb-relay/releases/tag/v0.2.1) · [Installation notes](installer/INSTALL-NOTES.txt) · [Hardware tests](TESTING.md)

  Windows 11 x64 · C# / .NET 10 · WPF · Private engineering preview
</div>

---

## Overview

USB Relay shares an explicitly authorized physical USB device from one Windows PC to another over Radmin VPN. It uses genuine USB/IP drivers to import the device into the receiver's Windows Device Manager. The main focus is remote Android servicing with ADB and Fastboot.

## Features

- Host and receiver modes, peer discovery, invitation countdown and manual pairing.
- TLS-protected transport with certificate pinning and per-device authorization.
- Pipelined network transport: 480-byte frames, with a 256-frame streaming window negotiated when both PCs run a current build (40 with older builds).
- Automatic reconnect and Android mode-change handling, with a 150-second receiver grace period.
- Receiver-side automatic driver repair for compatible imported Android interfaces with Device Manager code 28.
- Optional Google USB Driver r13 and Android platform-tools; host-only PCs may skip Android setup.
- Setup assistant: detects Radmin VPN, USB drivers, ADB/Fastboot and the Android driver, and offers Install, Repair or Open.
- Administrator elevation at startup, rather than repeated elevation for normal USB operations.
- Acrylic-style WPF interface, device icons, connection status, tray controls and history.

## Installation and usage

1. Install Radmin VPN separately on two Windows 11 x64 PCs and join the same trusted network.
2. Download the same USB Relay installer from the private [0.2.1 release](https://github.com/unofficialujjwal/usb-relay/releases/tag/v0.2.1).
3. Install on both PCs, approving administrator elevation. The installer includes the .NET runtime and original signed USB/IP installers.
4. On the receiver, enable optional Android setup if necessary. Internet access and Google license acceptance are required for these downloads. Host-only PCs may skip this option.
5. Restart Windows if setup requests it.
6. Open USB Relay on both PCs. On the host, select **Share USB**, choose the intended receiver, and share the required USB device.
7. Accept the incoming invitation under **Receive USB** on the receiver.
8. Check Device Manager and use the appropriate read-only enumeration command:

   ```powershell
   adb devices -l
   fastboot devices
   ```

9. Disconnect or stop sharing when finished.

If a compatible signed driver is unavailable, install the appropriate OEM driver. A connected status does not guarantee that flashing or other commands will succeed.

## Architecture

```mermaid
flowchart LR
    USB[Physical USB device] --> Host[Host Windows PC]
    Host --> Engine[usbipd-win]
    Engine --> TLS[Authenticated TLS relay]
    TLS --> VPN[Radmin VPN]
    VPN --> Receiver[Receiver USB Relay]
    Receiver --> VHCI[USBip virtual controller]
    VHCI --> Tools[Windows driver / ADB / Fastboot]
```

| Component | Technology |
| --- | --- |
| Desktop application | C# / .NET 10 / WPF |
| Host USB/IP engine | usbipd-win 5.3.0 |
| Receiver USB/IP engine | USBip 0.9.8.1 |
| Network | Radmin VPN |
| Installer | Inno Setup 6.4.3 |
| Android support | Google USB Driver r13, signed OEM drivers and platform-tools |

| Port | Purpose |
| --- | --- |
| TCP 39421 | Authenticated relay |
| UDP 39422 | Discovery and invitations |
| TCP 3240 | Local USB/IP backend; remote inbound connections blocked |

The allow rules are scoped to Radmin addresses in `26.0.0.0/8` and the relevant ports. Keep Windows security enabled. Third-party firewalls may require compatible scoped rules. Treat pairing codes as secrets.

## Recovery and backup

### Recover the complete source

Install Git and GitHub CLI, then authenticate using an account authorized to access this private repository:

```powershell
gh auth login
gh repo clone unofficialujjwal/usb-relay "D:\UU USB Redirector"
Set-Location "D:\UU USB Redirector"
```

For the exact source of a released installer, check out its tag in a fresh clone:

```powershell
git checkout v0.2.1
```

### Recover the compiled installer directly

No compilation is needed. The hash must match the `.sha256` file from the same release.

```powershell
gh release download v0.2.1 --repo unofficialujjwal/usb-relay --pattern "USB-Relay-0.2.1-x64-Setup.exe*"
Get-FileHash .\USB-Relay-0.2.1-x64-Setup.exe -Algorithm SHA256
Get-Content .\USB-Relay-0.2.1-x64-Setup.exe.sha256
```

The earlier build stays available as `v0.1.0-20261209` (SHA-256 `80712C5A923A4F4B7C6B303FBC4DFB7A5E66AFD1257CD1257A08BE502D56D362`). It does not contain the later fixes. Do not use `v0.2.0` to upgrade an older installation: its driver step fails. Use 0.2.1.

The USB Relay installer itself is not Authenticode signed; the bundled original driver installers are signed.

## Build from source

Install the .NET 10 SDK. Restore the pinned binary dependencies listed in [dependencies/manifest.json](dependencies/manifest.json), verifying their SHA-256 checksums:

- Place `usbipd-win_5.3.0_x64.msi` and `USBip-0.9.8.1-x64.exe` in `dependencies/`.
- Extract the pinned Inno Setup 6.4.3 NuGet package into `tools/InnoSetup/` so that `tools/InnoSetup/tools/ISCC.exe` exists.

The source repository intentionally excludes downloaded binary dependencies and generated build artifacts.

Run from the project root:

```powershell
.\scripts\build.ps1
```

This runs the automated tests (`-SkipTests` to skip), restores NuGet dependencies, publishes the self-contained Windows x64 application and compiles the installer.

Outputs:

```text
build/publish/
installer/USB-Relay-0.2.1-x64-Setup.exe
installer/USB-Relay-0.2.1-x64-Setup.exe.sha256
logs/
```

Recompiled installer hashes can differ from the archived build because of build metadata.

### Automated tests

```powershell
dotnet run --project .\tests\UUUsbRedirector.Tests\UUUsbRedirector.Tests.csproj -c Release
```

## Project structure

```text
src/UUUsbRedirector.App/       WPF interface, tray and driver repair
src/UUUsbRedirector.Core/      discovery, TLS and USB/IP transport
tests/                        automated regression checks
scripts/                      build, driver setup and diagnostics
installer/                    Inno Setup recipe and documentation
dependencies/                 package manifest and license notices
research/                     upstream engine research
TESTING.md                    hardware qualification plan
HANDOFF.md                    current state, audit findings and evidence (read first)
```

## Verification status

The archived December 9 build recorded **26/26 automated tests passing**, including TLS authorization, transport pipelining, invitation clock-skew handling and temporary device reboot recovery. The simulated 100 ms RTT transport test moved 128 KiB in about one second; this is not an actual flashing benchmark.

The current source passes **37/37**, including eight simulated two-PC sessions. See [HANDOFF.md](HANDOFF.md).

Full two-PC hardware qualification remains pending, including repeated ADB/Fastboot operations, automatic missing-driver repair, mode switching, long-running transfers and third-party firewall compatibility. See [TESTING.md](TESTING.md). This is an engineering preview, not a production-qualified flashing tool.

## Maintaining backups

Review, commit and push each future source update:

```powershell
git status
git add -- <reviewed-files>
git commit -m "Describe the update"
git push origin main
```

Create a new versioned private release with its verified installer and checksum after each successful build. Do not commit runtime identities, pairing secrets, credentials, personal logs or build caches. The private repository is not a substitute for an independent backup.

## Credits

Developed by **Unofficial Ujjwal**. USB Relay uses independently maintained USB/IP engines and third-party components. Radmin VPN is proprietary and distributed separately. See [third-party notices](installer/LICENSE-AND-NOTICES.txt) and [dependency licenses](dependencies/) for their respective terms. No public license is granted for the project's original code by this README.
