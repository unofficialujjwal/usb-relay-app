# HANDOFF — USB Relay (UU USB Redirector)

**Rule:** read this file before touching the project, and answer questions about project state from it (and the code), never from memory. Every change must update it: section 4 (what changed and why), section 5 (evidence), section 6 (what is still open), section 8 (log).

Last updated: 2027-01-01 · Branch: `main` · Product version: 0.2.5 (released)

## 1. What it is

A desktop app for Windows 11 and Windows 10 (version 2004 or later), x64, that lends one explicitly authorized USB device from a host PC to a receiver PC over Radmin VPN, mainly for remote ADB/Fastboot work. The receiver sees a real device in Device Manager.

```
phone → usbipd-win 5.3.0 (TCP 3240, loopback) → SecureHost ══ TLS + pinned cert, TCP 39421 ══ DeviceTunnel → usbip-win2 0.9.8.1 → Windows driver → adb/fastboot
                                                 UDP 39422: discovery and invitations
```

**Repository:** `unofficialujjwal/usb-relay-app` is public since 2026-12-25. Its history was copied from the private `usb-relay` repository after removing the owner's email address from commit authors and replacing one VPN address in a test. All other files are identical in every commit, but commit ids changed. This file uses the new ids. PR numbers refer to the private repository.

## 2. Code map

| Path | Responsibility |
|---|---|
| `src/UUUsbRedirector.Core/ApplicationController.cs` | All session state and rules: share, accept, reconnect, cleanup |
| `…/SecureTransport.cs` | TLS protocol, `SecureHost` (host side), `DeviceTunnel` (receiver side) |
| `…/RadminWireStream.cs` | 480-byte framing + ACKs under TLS (works around Radmin dropping larger packets), wire v1 |
| `…/Discovery.cs` | UDP discovery and invitations |
| `…/Engine.cs` | Runs `usbipd` / `usbip`; `RunOverride` is a test-only seam |
| `…/Storage.cs` | DPAPI identity, settings, `session-bindings.json`. `UU_USB_HOME` overrides the folder |
| `…/SetupCheck.cs` | Read-only check of Radmin VPN, USB/IP drivers, ADB/Fastboot, Android driver |
| `src/UUUsbRedirector.App/` | WPF UI. `SetupExperience.cs` = install buttons and the Drivers and setup list. `RelayExperience.cs` = tray, history, driver probe. `ImportedAndroidRepair.cs` = driver repair, also runs elevated through `--repair-imported-android` |
| `tests/UUUsbRedirector.Tests/` | Console test program; `Simulation.cs` = two real controllers with a fake USB engine |
| `…/App/Theme.xaml` | Styles shared by the app and the setup window |
| `src/UUUsbRedirector.Setup/` | Setup window (section 4c) |
| `scripts/`, `installer/` | Build, driver setup, Inno Setup recipe |

`RadminMembers.cs` is unused. `scripts/Apply-*-Update.*` refer to preview folders that are not in the repository.

## 3. Build and test

Windows (full build including installer): `.\scripts\build.ps1` — runs the tests first; `-SkipTests` skips them. Close USB Relay first. Binary prerequisites are listed in README.

Any OS with the .NET 10 SDK:

```bash
dotnet build src/UUUsbRedirector.App -c Release -p:EnableWindowsTargeting=true
dotnet build tests/UUUsbRedirector.Tests -c Release -p:EnableWindowsTargeting=true
dotnet tests/UUUsbRedirector.Tests/bin/Release/net10.0-windows/UUUsbRedirector.Tests.dll
```

24 tests always run. The 6 real-TLS tests need a Radmin address; the 8 simulations also need **two** 26.x addresses and a free TCP 3240. On a Linux container, provide them with (root):

```bash
ip link add RadminVPN type bridge && ip addr add 26.10.0.1/8 dev RadminVPN && ip addr add 26.10.0.2/8 dev RadminVPN && ip link set RadminVPN up
```

**Installer without Windows** (used for the 0.2.0 trial build; the released file was built on Windows): in a clean clone, put the four packages from `dependencies/manifest.json` into `dependencies/` and verify their hashes; run the `dotnet publish` line of `build.ps1` with `-p:EnableWindowsTargeting=true`; extract the pinned Inno Setup package and run `ISCC.exe /DProjectRoot=Z:\path\to\clone Z:\path\to\clone\installer\UUUsbRedirector.iss` with 32-bit Wine. The package lands in `build/engine/`; then run `dotnet build src/UUUsbRedirector.Setup -c Release -p:EnginePath=<that file>`. The setup window itself runs under 64-bit Wine with Wine Mono 9.0.

**UI check without Windows:** publish for win-x64 and run under Wine 9 with `env -i`, with fonts named "Segoe UI" and "Arial" registered in the prefix. Wine has no usable CNG, so identity creation fails; work on a scratch copy with `Storage.LoadIdentity` stubbed. **Always start the app after XAML edits:** a clean build does not prove that XAML loads (this caught two crashes on 2026-12-24).

## 4. Audit of 2026-12-24: problems found and fixed

### Could not close, start or reopen the app
| Problem | Root cause | Fix |
|---|---|---|
| Window stuck on "Closing USB sessions…" when no VPN was connected | Cleanup finished synchronously, so `Close()` ran inside `Closing`, which WPF rejects | Yield before cleanup |
| Second launch crashed; helper mode also opened a second main window | Clearing `StartupUri` throws in WPF, and it opens the window even after `Shutdown()` | Window is created in `OnStartup`; no `StartupUri` |
| A window hidden in the tray could not be reopened by launching again | Hidden windows have no `MainWindowHandle` | Named event asks the running instance to restore itself |
| Startup failure showed a useless message and left a process that blocked all later launches | XAML wraps the cause; nothing shut down | Shows the real cause, exits with code 1 |
| Unreadable identity (password reset, copied profile) or expired certificate stopped the app | Exception in load | Old file kept as `identity.dpapi.old`, new identity created. Paired PCs need a new code |

### Sessions and data
| Problem | Fix |
|---|---|
| Stopping one shared device disconnected all others, possibly mid-flash | `RevokeAsync(busId)` ends only that port |
| If the USB engine failed during Stop sharing, remote sessions stayed open | Listener and sessions close first, then drivers are released |
| Crash left devices bound to the USB/IP driver, unusable locally | Bindings recorded; only our own are removed at next start |
| Host unreachable used up all reconnect attempts | New state "Waiting for host": no attempts used, pauses after 150 s |
| Dead peer kept a port busy; new connection was refused | TCP keepalive (about 35 s) and replacement of the stale session |
| Local USB engine error also stopped upkeep of received devices | The two are independent; error is still reported |
| Slow browse could overwrite the list after connecting elsewhere | Generation check drops outdated results |
| Network loops could die on a transient socket error, or run on the UI thread | Loops survive and run on the thread pool |
| Malformed remote device lists could crash the UI | `SanitizeDevices` |

### Speed
Each write used to wait for its ACK round trip. Both sides now negotiate a 256-frame window inside TLS and stream; `FlushAsync` still waits for delivery. **Both PCs need this build for the gain**; with an older peer it falls back to the old behaviour. `UU_WIRE_WINDOW` fixes the window and disables streaming.

### Interface
- Asks before closing while a device is in use; keeps the PC awake during a session (never blocks sign-out).
- Tray: notification for incoming requests, single click opens, menu closes properly, icon returns after Explorer restarts.
- Progress animations run only while visible; long serial/latency text trims with a tooltip; "Host offline" badge; switch-style toggle; "1 device".
- Repeated background errors are logged once per 30 s; the driver probe can no longer open an error dialog every 5 s; time-outs have readable messages.
- Resend request skips devices already in use. More Android vendor IDs are recognised.

### Scripts and installer
- Installing or removing Android tools rewrote the machine PATH with `%VAR%` entries permanently expanded. The raw value is now preserved.
- adb/fastboot started from our own folder are stopped before their files are replaced or removed; other installations are untouched.
- Uninstall removes downloaded `platform-tools` and `android` folders.

## 4b. Setup assistant and version 0.2.0 (2026-12-24)

Requested by the owner: offer Radmin VPN and driver installation inside the app.

- **Header, line 1:** "Radmin VPN not installed" + **Install** (opens https://www.radmin-vpn.com/), "not connected" + **Open**, or "connected" with the address. No restart is needed; the check repeats every 5 s.
- **Header, line 2 and Settings → Drivers and setup:** state of five items, with Install or Repair on the ones that need it, **Check again**, and a green note when all drivers are ready. Header Install handles everything missing at once.
- Browser and Radmin VPN are opened through `explorer.exe` so that they do not inherit administrator rights.
- USB drivers use the bundled `Install-Drivers.ps1`; Android items use `Install-AndroidTools.ps1` (Google download) after the user accepts the SDK license. Installation is refused while a USB device is in use. The result is checked again afterwards instead of trusting the exit code.
- An item is "Ready" only if the executable **and** its driver services exist and are enabled, and usbipd listens on TCP 3240. ADB/Fastboot also count when found in PATH, but are never started from there. This checks installation, not a phone connection.

Bugs fixed at the same time:

| Problem | Fix |
|---|---|
| Driver setup skipped a registered but broken installation, then failed: repair was impossible | `Install-Drivers.ps1` checks files and services, repairs or reinstalls, and starts the usbipd service |
| Any program of the user could redirect the elevated app's files with `UU_USB_HOME` | Ignored when installed under Program Files; still works for development and tests |
| Old and new builds had the same version | 0.2.0, taken from the project file by the app. Also set in the `.iss`, `build.ps1` and `app.manifest` when raising it |
| Invisible duplicate status row in the main window | Removed |

## 4c. Setup window and version 0.2.2 (2026-12-24)

Requested by the owner: the hide-to-tray button looked like a driver installer, and the installer should look like the app.

- **Tray button:** the arrow into a tray (a download symbol) is now a window with a small window in its corner. Behaviour is unchanged.
- **Installer:** `USB-Relay-x.y.z-x64-Setup.exe` is now a small WPF window on .NET Framework 4.8, which is part of Windows 11. It embeds the Inno Setup package, runs it with `/VERYSILENT` and shows its progress. Files, drivers, upgrade and uninstall are still done by Inno Setup and the same scripts, with the same AppId.
- The window runs without administrator rights; the package asks for them. This keeps "copy usb_driver to Documents" working for the signed-in user.
- The package reports phase, progress and failure through a registered window message (`/NOTIFY=<hwnd>`). The numbers are defined in both the `.iss` and `SetupWindow.xaml.cs`; change them together. `/ANDROID=1` selects the Android tools.
- **0.2.3:** `/SILENT` shows the setup window, installs without a click, and closes 3 s after success or 8 s after a failure. It passes the caller's other switches to the package. If a restart is needed it asks, unless `/NORESTART` is given. Exit codes for scripts stay as they were: 0, 20 + phase, and the `/RESTARTEXITCODE` value (default 0) when a restart is needed. `/VERYSILENT` goes straight to the package and shows nothing; so does `/SILENT` without a desktop session.
  Root cause: before 0.2.3 `/SILENT` skipped the window, and Inno Setup then showed its own plain progress window. The owner saw it on STRIX.
- **Fixed:** a failed driver or Android step ended a silent install with exit code 0 and a dialog. It now returns 20 + phase (23 drivers, 24 Android) without a dialog. "Restart needed" reaches the window as exit code 3010.
- **Windows 10 (0.2.4):** on a Windows 10 22H2 PC setup said "Permission was not given" although permission was given. Its log says "This program does not support the version of Windows your computer is running".
  Root causes: the `.iss` allowed only Windows 11 (`MinVersion=10.0.22000`), and the setup window took every early stop (exit 1, 2 or 5 before the first phase) for a declined prompt. usbipd-win needs Windows 10 1809 and USBip 1903, so the limit was ours. It is now 10.0.19041, because `pnputil /remove-device` needs that.
  The setup window now always asks the package for a log (`%TEMP%\USB Relay Setup <time>.log`). The log exists only after the prompt was accepted, and it holds the message that `/SUPPRESSMSGBOXES` hides; the window shows that message (`Diagnosis.cs`).
- **Windows Firewall off (0.2.4):** the driver step refuses to run then, on purpose, but reported only "code 1". `Install-Drivers.ps1` now ends with 10, which setup and the app explain. The setup window also checks before it copies anything and opens Windows Security. Setup never turns the firewall on by itself.
- **Uninstaller (0.2.4):** Windows Settings and the Start menu open `{app}\Uninstall.exe`, the same window in the app's design. It is the setup project built with `-p:Uninstaller=true`, without the package. It starts a copy of itself from the temporary folder, because a running program cannot be deleted, and removes the copy afterwards. The work is still done by Inno Setup's `unins000.exe /VERYSILENT`, with the same `/NOTIFY` messages (phases 11 to 13). What is removed and kept has not changed.
- After installing, the `.iss` rewrites two values of the uninstall key: `UninstallString` names the window, `QuietUninstallString` names `unins000.exe /VERYSILENT`. The window finds `unins000.exe` through the second one.
- **Fixed (0.2.4):** uninstalling did not close a running USB Relay, so its files could stay behind. A silent uninstall now closes it through Restart Manager, as setup does. If that fails, it stops before it removes anything. Started by hand, `unins000.exe` still shows the Inno Setup look.

**Phone lost about 20 s after connecting** (reported by the owner after the first 0.2.4 session, changed in 0.2.5):

- **What the logs show:** seven sessions on LOQ from 2026-12-18 to 12-31, with six host PCs and versions 0.1.0 to 0.2.4. They lasted 17 s to 3 min, so there is no fixed time-out. In five of the six that ended on the host side, the last transfers are the same: 17 bytes out, 13 in, 256 bytes out, a 4-byte answer, a 10-byte command (64 when padded), then the device is gone within a second. The sizes match `download:00000100`, a 256-byte token, `OKAY` and `oem unlock`. Contents are not logged, so the command itself is inferred. usbipd reports -62 when a device stops responding. Conclusion: most likely the phone restarts itself after an unlock; the relay did not end the link.
- **What was wrong in the app:** after an unlock a phone erases its data and needs several minutes, but the host dropped the authorization after 2 min and the receiver gave up after 150 s. A phone that appears and disappears while it starts could use up the 3 attempts. Nothing told the user that the phone had left USB.
- **Fix:** an Android phone with the same serial number may return for 10 min (`MayReturn`, `ShareLimit`). After 2 min any other device is refused, as before. The receiver waits 11 min (`RevokeGrace`), an unreachable host still 150 s, and there are 6 attempts. New state "Waiting for device" (badge "Device restarting"), and both logs name the reason once.
- **Limits:** both PCs need 0.2.5. A phone whose serial number changes or is missing keeps the 2 min. After an erase, USB debugging is off until it is turned on again. If the host stops sharing by itself, the receiver also waits 11 min, because it cannot tell the difference; Disconnect ends it.

**Repeat installations** (requested by the owner: always end up current and clean, without breaking drivers):

| Part | Every setup run |
|---|---|
| App | Program files from the old version are deleted first (`[InstallDelete]`), then copied new. Settings, pairings, logs and Android tools stay |
| Sharing driver, usbipd-win | Reinstalled through its own MSI repair. A newer version is kept. If the repair fails but the driver still works, setup continues with a warning in the log |
| Receiving driver, USBip | Checked: version, files, signatures, services, and exactly one working virtual USB controller. Any problem: removed, then installed again, restart needed |
| Android tools and driver | Newest platform-tools from Google, preselected when already installed. If Google cannot be reached, a complete existing copy is kept |

**Do not run the USBip installer over an existing USBip.** Its `devnode install` creates another virtual controller every time. Before 0.2.2, `Install-Drivers.ps1` did that when it updated or repaired USBip.

Bug found by the owner's first real run on LOQ: "usb_driver could not be copied to Documents (code 1)". Documents was in OneDrive, which marks ordinary files as reparse points (tag `0x9000e01a`), and the script took them for links. It now refuses only symbolic links and junctions. A failed copy no longer fails setup, because the driver itself is already installed.

- Raise the version in: both project files, both `app.manifest` files, `.iss`, `build.ps1`, `INSTALL-NOTES.txt`, `TESTING.md`, README.

## 5. Evidence

| Check | Result |
|---|---|
| App and test builds | 0 warnings, 0 errors |
| Automated tests (Linux, simulated VPN addresses) | 37 passed, 0 failed, 0 skipped; before the audit 26 |
| Throughput, 512 KiB at simulated 100 ms RTT | 3.35 s with an older peer, 0.52 s negotiated. Not a real Radmin or flashing benchmark |
| UI under Wine, stubbed identity and sample data | Share, Receive, Accepting, Settings and the close dialog render |
| Under Wine: second launch restores from tray; helper exits without a window; startup failure exits 1 | Observed |
| Setup assistant under Wine, simulated states | Nothing installed, damaged, partly installed and ready render correctly; license dialog opens; clicking Radmin Install gives the expected status. The real check code runs without errors. A real browser and real installs were not tested |
| Setup window under Wine, real package, PowerShell replaced by a stub | Install with and without Android tools, update, driver failure (exit 23), folder failure, retry, and restart needed (3010) all show the right screen; temporary files removed |
| App with the shared theme under Wine | Share, Receive and Settings render as before, with the new tray button |
| 0.2.3 `/SILENT` under Wine, real package, PowerShell stubbed | Success with Android and `/LOG` (0), driver failure (23), `/RESTARTEXITCODE=77` with `/NORESTART` (77), custom `/DIR` with a space, and restart question all work in the new window; `/VERYSILENT` shows no window; temporary files removed; installing by click still works |
| Released 0.2.3 on LOQ (Windows 11), built from `12dbd53`, SHA-256 `FF55FE6B…1D7480` | Upgrade from 0.2.2 with `/SILENT /NORESTART /ANDROID=1`: the setup window showed every phase, the old window never appeared, exit 0. usbipd-win reinstalled in place, one working virtual controller, four driver services running, temporary files removed, app opens and responds. No USB device was shared |
| Released 0.2.3 on STRIX (Windows 11), downloaded from the release | Upgrade from 0.2.2 with `/SILENT /NORESTART /ANDROID=1`, app open: only the new setup window appeared, exit 0. usbipd-win reinstalled in place, one working virtual controller, four driver services running, firewall rules present. The app opens and responds. No USB device was shared |
| 0.2.5 automated tests | 38/38 passed in the cloud session. New: same phone accepted after 9 min and refused after 11, other or unnamed device refused after 2 min; the simulated restart shows a steady "Waiting for device", uses no attempt and reconnects |
| 0.2.5 build in the cloud session | Installer compiles (81,964,544 bytes). The app opens under Wine; Receive with the new badge and Settings render. Not run on Windows |
| Released 0.2.5 on LOQ (Windows 11), built there from `82fa1cc`, SHA-256 `D6EDBD0B…7255D1` | Upgrade from 0.2.4 by click with Android tools on, administrator prompt accepted by the owner: exit 0. Four driver services running, one working virtual controller, three firewall rules, platform-tools 37.0.3, temporary files removed. The app opens and responds. No USB device was shared |
| Released 0.2.4 on LOQ (Windows 11), built there from `14b1682`, SHA-256 `9EA332E4…837998` | Upgrade from 0.2.3 by click with Android tools on, administrator prompt accepted by the owner: every phase shown, "USB Relay is ready", exit 0, 65 s. Four driver services running, one working virtual controller, three firewall rules, platform-tools 37.0.3, temporary files removed. The app opens and responds |
| 0.2.4 on a Windows 10 22H2 PC (19045), built there with `build.ps1 -SkipTests` from public commit `db7f544`, SHA-256 `465AAFA4…90C2D7` | First installation, by click, Android tools on: with Windows Firewall off, Install names the firewall and copies nothing. With it on, the whole installation takes 45 s and asks for a restart. Before that restart four driver services run, one virtual controller works, three firewall rules exist, platform-tools 37.0.3 and `Documents\usb_driver` are there. App opens and responds. Setup ran from an elevated process, so the administrator prompt was not part of this test |
| First USB session between two real PCs, before the release: 0.2.4 on that Windows 10 PC as host (not restarted yet), 0.2.3 on LOQ as receiver | From the logs of both PCs: a phone in bootloader mode was shared, accepted after 6 s and confirmed by the USB/IP driver. Bulk commands and answers on endpoint 1 completed with status 0 in 55 to 120 ms. After 20 s the link ended on the host side, directly after a 10-byte command whose answer did not arrive (status -62). The phone probably restarted, but the logs do not prove it. The receiver could not attach again ("This USB port is not shared") and the port went back to the host. The exact commands and what the owner saw are not recorded |
| 0.2.4 setup under Wine | As Windows 10: installs. As Windows 8.1: shows the real reason instead of a missing permission. Driver step ending with 10: names the firewall |
| 0.2.4 uninstall under Wine, PowerShell stubbed | Upgrade from 0.2.3, then uninstall through the window and through the quiet command: program files, `platform-tools`, shortcuts and the uninstall entry are gone, `data` stays, no temporary copy remains. Wine does not show whether Restart Manager closes the running app, or the administrator prompt. Not run on Windows yet |
| Close without VPN | Before: stuck after 20 s. After: closes |
| PowerShell scripts | Syntax parsed. Driver, Android and Documents scripts also ran on LOQ, see the next rows |
| 0.2.2 on LOQ (Windows 11), first build `c947e2a` | Upgrade from 0.2.1 by the owner: app, drivers and Android tools installed; copy to Documents failed (section 4c) |
| 0.2.2 on LOQ, build `ffe739e`, SHA-256 `388D261B…9AC5` | Reinstalled over the build above with Android tools on: "USB Relay is ready". usbipd-win reinstalled in place, USBip verified and kept, one working virtual controller, four driver services running, platform-tools 37.0.3, Documents copy exits 0 with OneDrive. The app opens and responds. No USB device was shared |
| Released 0.2.2 on STRIX (Windows 11), downloaded from the release | Silent upgrade from 0.2.1 with `/ANDROID=1`, app open: setup closed the app, exit 0. usbipd-win reinstalled in place, USBip kept, one working virtual controller, four driver services running, firewall rules present, platform-tools 37.0.3, no Documents error with OneDrive. The app opens and responds. No USB device was shared |
| 0.2.2 repeat installation under Wine (PowerShell stubbed) | A stale file in the app folder is removed, `platform-tools` stays, every other file matches the build; a failed Documents copy ends on the success page with a note |
| Released 0.2.1 installer | Built on Windows from `085705f`, SHA-256 `1073121E…EFD3D7`, uploaded file verified. Upgraded one Windows 11 PC from 0.2.0: exit 0, driver services running, app window opens. Clean first installation, VPN and USB not tested |
| Released 0.2.0 installer | Built on Windows with `build.ps1 -SkipTests` from `f68672c`; pinned packages verified; uploaded file downloaded again and SHA-256 `565A8E92…43A308` matched. Upgrade on a real PC: files updated, driver step failed (change log) |
| 0.2.0 trial installer under Wine (PowerShell stubbed, so no drivers) | Installs and uninstalls with exit 0; every application file matches the build; nothing left behind |

## 6. Not verified / still open

- **Sessions between two real PCs are known only from the receiver logs** (section 4c). Reconnecting after a long phone restart (0.2.5) has not been tried with a real phone. Everything in [TESTING.md](TESTING.md) is pending, including ADB/Fastboot over two PCs, driver repair, sleep prevention, tray notifications, elevation behaviour, and speed over Radmin.
- The 0.2.0 installer fails its driver step when it upgrades an older version (see the change log). Release `v0.1.0-20261209` remains available and does not contain these fixes.
- Install, Repair and Open buttons have never run on real Windows. Radmin VPN detection uses the uninstall entry and `RvRvpnGui.exe`; confirm both on a real PC.
- The app installer is not code-signed.
- LOQ has the UsbDk filter driver. usbipd-win reports it as incompatible and asks for `bind --force`, which the app never uses. Sharing a phone **from** LOQ may fail; receiving is not affected.
- Not run on real Windows: removing and reinstalling a damaged or outdated USBip, a failing usbipd-win repair, and the offline fallback for Android tools.
- Installed outside Program Files, or run as a development build, the elevated app may use user-writable data/log folders. Acceptable for a trusted single-user PC.

## 7. Next steps

1. After the owner approves: build 0.2.4 on Windows, test upgrade, uninstall with the app open, and reinstall; publish `v0.2.4`, then merge its pull request, because the README already links to it.
2. LOQ and STRIX both have 0.2.3. Share a non-critical phone from STRIX and receive it on LOQ.
3. Try the setup assistant on a PC without Radmin VPN and drivers.
4. Run the TESTING.md matrix with a non-critical phone; read-only commands first.

Never commit identities, pairing codes, logs or downloaded binaries. Do not merge or release without the owner's approval.

## 8. Change log

- **2027-01-01** — `v0.2.5` published on both repositories and the code merged to both `main` branches with the owner's approval. The public installer was downloaded without a login and its SHA-256 matched. Documentation only.
- **2027-01-01** — Version 0.2.5: waits for a phone that restarts for several minutes, for example after an unlock (section 4c). Two checks of the retry limit follow the new number of attempts.
- **2027-01-01** — `v0.2.4` published on both repositories and the code merged to both `main` branches with the owner's approval. The public installer was downloaded without a login and its SHA-256 `9EA332E4…837998` matched. Documentation only.
- **2026-12-31** — 0.2.4 tested on LOQ (section 5) and uploaded as a draft release, built from `14b1682`, on both repositories. Both installers were downloaded again and their SHA-256 matched. Documentation only.
- **2026-12-31** — 0.2.4 installed on Windows 10, and first USB session between two real PCs seen in its log (section 5). Documentation only.
- **2026-12-31** — Version 0.2.4 also installs on Windows 10 and names the real reason when setup stops early or Windows Firewall is off (section 4c). 37/37 tests passed in the cloud session.
- **2026-12-25** — Moved to a public repository with a cleaned history (section 1). README links point to it, and the notes about a private repository are gone. Documentation only.
- **2026-12-24** — Version 0.2.4: uninstall window in the app's design; uninstalling closes a running USB Relay (section 4c). The app itself is unchanged.
- **2026-12-24** — 0.2.3 installed on STRIX as an upgrade from 0.2.2 (section 5). Documentation only.
- **2026-12-24** — `v0.2.3` published from `12dbd53` and PR 7 merged with the owner's approval, after the test in section 5. The uploaded installer was downloaded again and its SHA-256 matched. Documentation only.
- **2026-12-24** — Version 0.2.3: `/SILENT` uses the setup window in the app's design (section 4c). The app itself is unchanged.
- **2026-12-24** — 0.2.2 installed on STRIX as an upgrade from 0.2.1 (section 5). Documentation only.
- **2026-12-24** — `v0.2.2` published from `ffe739e` and PR 6 merged with the owner's approval. The uploaded installer was downloaded again and its SHA-256 `388D261B…9AC5` matched. Documentation only.
- **2026-12-24** — Repeat installations made clean, and OneDrive Documents folders accepted, after the owner's first 0.2.2 run on LOQ failed at the Documents copy (section 4c). Verified by a reinstall on LOQ (section 5).
- **2026-12-24** — Version 0.2.2: new tray button, setup window in the app's design, honest exit codes for unattended installs (section 4c). Styles moved from `App.xaml` and `MainWindow.xaml` to `Theme.xaml` without changes. README screenshots renewed.
- **2026-12-24** — README rewritten: direct 0.2.1 download, screenshots, install, use and troubleshooting steps. Screenshots come from a scratch build with sample data under Wine. When releasing, update the version and download links in README and `docs/images/download.svg` (the hash is only in the `.sha256` file since 0.2.2).
- **2026-12-24** — 0.2.1 installed on the second PC as an upgrade from 0.1.1: exit 0, driver services running. The app was not opened there, and no USB device was shared yet.
- **2026-12-24** — PR 3 merged and `v0.2.1` published with the owner's approval, after the upgrade test in section 5. Documentation only.
- **2026-12-24** — Version 0.2.1: driver setup fix below. `build.ps1` no longer lets the .NET SDK add a localhost certificate and a user PATH entry to the build PC. Release rule: test the installer as an upgrade on a real PC before publishing.
- **2026-12-24** — First real upgrade (0.1.1 → 0.2.0, one Windows 11 PC). Application files were updated, but setup reported "USB/IP driver setup failed (exit code 1)". Log: `New-Item: Requested registry access is not allowed`. Cause: `Install-Drivers.ps1` used `New-Item -Force` on the existing `HKLM\SOFTWARE\UU USB Redirector` key, which deletes and recreates it; why Windows refused the delete is not known. Fix: keep the key and write only values that differ. Verified on the same PC: the fixed script, run as administrator, finished with exit 0. Drivers, registry values and firewall rules on that PC were intact. **Release `v0.2.0` still has this bug.** The PC had 0.1.1 installed, whose source is not in this repository.
- **2026-12-24** — Release `v0.2.0` published from the owner's PC, because the cloud session may not create releases. Documentation only.
- **2026-12-24** — PR 1 merged and 0.2.0 released with the owner's approval. Hash: `.sha256` file in the release.
- **2026-12-24** — Setup assistant (section 4b), driver repair, version 0.2.0, 1 new test (37).
- **2026-12-24** — Full audit; everything in section 4; 10 new tests; this file and `CLAUDE.md` added.
- **2026-12-09** — Release `v0.1.0-20261209` (source `814fb7d`), 26 tests.
