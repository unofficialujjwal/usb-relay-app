<div align="center">
  <img src="src/UUUsbRedirector.App/Resources/relay-logo.png" alt="USB Relay logo" width="104">

  <h1>USB Relay</h1>

  <p><strong>USB without boundaries.</strong><br>
  Plug a phone into one PC and use it on another, over Radmin VPN.</p>

  <p>
    <a href="https://github.com/unofficialujjwal/usb-relay-app/releases/download/v0.2.5/USB-Relay-0.2.5-x64-Setup.exe"><img src="docs/images/download.svg" alt="Download USB Relay 0.2.5 for Windows" width="304"></a>
  </p>

  <p>
    <a href="https://github.com/unofficialujjwal/usb-relay-app/releases/tag/v0.2.5">Release notes</a> ·
    <a href="https://github.com/unofficialujjwal/usb-relay-app/releases/download/v0.2.5/USB-Relay-0.2.5-x64-Setup.exe.sha256">SHA-256</a> ·
    <a href="installer/INSTALL-NOTES.txt">Installation notes</a> ·
    <a href="TESTING.md">Hardware tests</a>
  </p>

  <p><sub>Windows 10 (2004 or later) and 11, x64 · 82 MB · Engineering preview</sub></p>

  <img src="docs/images/share.png" alt="Share USB screen with three USB devices" width="760">
</div>

## What it does

USB Relay shares one USB device that you choose from one Windows PC to another. The device appears in the other PC's Device Manager as if it were plugged in there, so tools such as ADB and Fastboot can use it. It is built mainly for remote Android servicing.

- **Finds the other PC for you.** PCs on the same Radmin network appear by themselves; manual pairing is available too.
- **You decide what is shared.** Every device is authorized separately, and the receiver accepts each request.
- **Encrypted.** Traffic uses TLS with certificate pinning. The raw USB/IP port is blocked from other PCs.
- **Follows the phone.** Reconnects when an Android phone changes mode or restarts.
- **Sets itself up.** Checks Radmin VPN, USB drivers, ADB, Fastboot and the Android driver, and offers Install, Repair or Open.
- **Stays out of the way.** Tray icon, notifications, connection history, and no sleep while a device is in use.

<table>
  <tr>
    <td width="50%"><img src="docs/images/receive.png" alt="Receive USB screen with an incoming request"></td>
    <td width="50%"><img src="docs/images/setup.png" alt="Settings screen showing all drivers installed"></td>
  </tr>
  <tr>
    <td align="center"><strong>Receive USB</strong><br>Check the sender, then accept.</td>
    <td align="center"><strong>Drivers and setup</strong><br>See what is ready and fix what is not.</td>
  </tr>
</table>

<sub>Screenshots show sample data.</sub>

## Install

You need two x64 PCs with Windows 11, or Windows 10 version 2004 or later. Windows Firewall must be on. Each PC needs [Radmin VPN](https://www.radmin-vpn.com/) and must be joined to the same trusted network. Install the same USB Relay version on both.

1. **[Download USB Relay 0.2.5](https://github.com/unofficialujjwal/usb-relay-app/releases/download/v0.2.5/USB-Relay-0.2.5-x64-Setup.exe)** and run it. Approve the administrator prompt.
2. The installer is not code-signed, so SmartScreen may warn you. Check the [SHA-256](#verify-the-download) first, then choose **More info → Run anyway**.
3. On the PC that will **receive** a phone, turn on **Android tools** (ADB, Fastboot and the Google USB driver). This needs internet access and accepts Google's license. A PC that only shares can skip it.
4. Select **Install** (or **Update**), and restart Windows if setup asks for it.
5. Open **Settings → Drivers and setup** and check that the note is green.

<p align="center"><img src="docs/images/installer.png" alt="USB Relay Setup window with location, desktop shortcut and Android tools" width="620"></p>

> [!IMPORTANT]
> Do not install 0.2.0. Its driver step fails when it upgrades an older version. Use the current version.

## Use

1. Open USB Relay on both PCs.
2. On the PC with the device, open **Share USB**, choose the receiver and select **Share**.
3. On the other PC, check the sender under **Receive USB** and select **Accept & Connect**.
4. Confirm that the phone is visible there:

   ```powershell
   adb devices -l      # phone running Android, USB debugging on
   fastboot devices    # phone in Fastboot mode
   ```

5. Select **Disconnect** or **Stop** when you finish.

> [!WARNING]
> Real USB transfer between two PCs has not been fully tested yet. Start with a non-critical phone and read-only commands. Do not flash, unlock or write partitions until those work reliably.

## If something does not work

| Problem | Try this |
| --- | --- |
| "Radmin VPN not installed" or "not connected" | Select **Install** or **Open** beside the message, then join the same network on both PCs. |
| Drivers missing or need repair | **Settings → Drivers and setup**, then **Install** or **Repair**. |
| The other PC is not listed | Open USB Relay on it and check the Radmin network. **Manual IP** also works. |
| `adb devices` shows `unauthorized` | Unlock the phone and allow USB debugging. |
| The phone connects but no tool sees it | Install the phone maker's signed USB driver on the receiving PC. |
| Anything else | **Settings → Troubleshooting → Connection log → Copy log**. |

## Verify the download

```powershell
Get-FileHash .\USB-Relay-0.2.5-x64-Setup.exe -Algorithm SHA256
```

The result must match the published [SHA-256 file](https://github.com/unofficialujjwal/usb-relay-app/releases/download/v0.2.5/USB-Relay-0.2.5-x64-Setup.exe.sha256).

With GitHub CLI you can download both files at once:

```powershell
gh release download v0.2.5 --repo unofficialujjwal/usb-relay-app --pattern "USB-Relay-0.2.5-x64-Setup.exe*"
```

## How it works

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

## Status

| Check | Result |
| --- | --- |
| Automated tests, including eight simulated two-PC sessions | 37/37 passed |
| Upgrade to 0.2.1 on real PCs | Passed on two Windows 11 PCs (from 0.2.0 and from 0.1.1) |
| Upgrade from 0.2.2 to 0.2.3 on real PCs | Passed on two Windows 11 PCs |
| Upgrade from 0.2.3 to 0.2.4 on a real PC | Passed on Windows 11 |
| Upgrade from 0.2.4 to 0.2.5 on a real PC | Passed on Windows 11 |
| First installation on a real PC | Passed with 0.2.4 on Windows 10 22H2 |
| Real USB sharing between two PCs | Short sessions with phones in fastboot mode worked; ADB, flashing and long sessions not tested |

Details and evidence are in [HANDOFF.md](HANDOFF.md); the hardware test plan is in [TESTING.md](TESTING.md).

## Build from source

Install the .NET 10 SDK. Restore the pinned binary dependencies listed in [dependencies/manifest.json](dependencies/manifest.json), verifying their SHA-256 checksums:

- Place `usbipd-win_5.3.0_x64.msi` and `USBip-0.9.8.1-x64.exe` in `dependencies/`.
- Extract the pinned Inno Setup 6.4.3 NuGet package into `tools/InnoSetup/` so that `tools/InnoSetup/tools/ISCC.exe` exists.

The source repository intentionally excludes downloaded binary dependencies and generated build artifacts.

Run from the project root:

```powershell
.\scripts\build.ps1
```

This runs the automated tests (`-SkipTests` to skip), restores NuGet dependencies, publishes the self-contained Windows x64 application, compiles the Inno Setup package and builds the setup window around it.

Outputs:

```text
build/publish/
installer/USB-Relay-0.2.5-x64-Setup.exe
installer/USB-Relay-0.2.5-x64-Setup.exe.sha256
logs/
```

A rebuilt installer has a different hash than the released one because of build metadata.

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
src/UUUsbRedirector.Setup/    Setup window that carries and runs the installer package
installer/                    Inno Setup recipe and documentation
docs/images/                  README screenshots (sample data)
dependencies/                 package manifest and license notices
research/                     upstream engine research
TESTING.md                    hardware qualification plan
HANDOFF.md                    current state, audit findings and evidence (read first)
```

## Source code

```powershell
git clone https://github.com/unofficialujjwal/usb-relay-app.git "D:\UU USB Redirector"
Set-Location "D:\UU USB Redirector"
```

For the source of a released version, check out its tag, for example `git checkout v0.2.5`. Older installers stay on the [releases page](https://github.com/unofficialujjwal/usb-relay-app/releases).

Installers belong in releases, not in Git. Never commit identities, pairing codes, credentials, personal logs or build caches.

## Credits

Developed by **Unofficial Ujjwal**. USB Relay uses independently maintained USB/IP engines and third-party components. Radmin VPN is proprietary and distributed separately. See [third-party notices](installer/LICENSE-AND-NOTICES.txt) and [dependency licenses](dependencies/) for their respective terms. No public license is granted for the project's original code by this README.
