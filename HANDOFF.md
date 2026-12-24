# HANDOFF — USB Relay (UU USB Redirector)

**Rule:** read this file before touching the project, and answer questions about project state from it (and the code), never from memory. Every change must update it: section 4 (what changed and why), section 5 (evidence), section 6 (what is still open), section 8 (log).

Last updated: 2026-12-24 · Branch: `claude/peaceful-mccarthy-sjijro` · Base: `b99d79a` · Product version: 0.1.0

## 1. What it is

A Windows 11 x64 desktop app that lends one explicitly authorized USB device from a host PC to a receiver PC over Radmin VPN, mainly for remote ADB/Fastboot work. The receiver sees a real device in Device Manager.

```
phone → usbipd-win 5.3.0 (TCP 3240, loopback) → SecureHost ══ TLS + pinned cert, TCP 39421 ══ DeviceTunnel → usbip-win2 0.9.8.1 → Windows driver → adb/fastboot
                                                 UDP 39422: discovery and invitations
```

## 2. Code map

| Path | Responsibility |
|---|---|
| `src/UUUsbRedirector.Core/ApplicationController.cs` | All session state and rules: share, accept, reconnect, cleanup |
| `…/SecureTransport.cs` | TLS protocol, `SecureHost` (host side), `DeviceTunnel` (receiver side) |
| `…/RadminWireStream.cs` | 480-byte framing + ACKs under TLS (works around Radmin dropping larger packets), wire v1 |
| `…/Discovery.cs` | UDP discovery and invitations |
| `…/Engine.cs` | Runs `usbipd` / `usbip`; `RunOverride` is a test-only seam |
| `…/Storage.cs` | DPAPI identity, settings, `session-bindings.json`. `UU_USB_HOME` overrides the folder |
| `src/UUUsbRedirector.App/` | WPF UI. `RelayExperience.cs` = tray, history, driver probe. `ImportedAndroidRepair.cs` = driver repair, also runs elevated through `--repair-imported-android` |
| `tests/UUUsbRedirector.Tests/` | Console test program; `Simulation.cs` = two real controllers with a fake USB engine |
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

22 tests always run. The 6 real-TLS tests need a Radmin address; the 8 simulations also need **two** 26.x addresses and a free TCP 3240. On a Linux container, provide them with (root):

```bash
ip link add RadminVPN type bridge && ip addr add 26.10.0.1/8 dev RadminVPN && ip addr add 26.10.0.2/8 dev RadminVPN && ip link set RadminVPN up
```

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

## 5. Evidence

| Check | Result |
|---|---|
| App and test builds | 0 warnings, 0 errors |
| Automated tests (Linux, simulated VPN addresses) | 36 passed, 0 failed, 0 skipped; before the audit 26 |
| Throughput, 512 KiB at simulated 100 ms RTT | 3.35 s with an older peer, 0.52 s negotiated. Not a real Radmin or flashing benchmark |
| UI under Wine, stubbed identity and sample data | Share, Receive, Accepting, Settings and the close dialog render |
| Under Wine: second launch restores from tray; helper exits without a window; startup failure exits 1 | Observed |
| Close without VPN | Before: stuck after 20 s. After: closes |
| PowerShell scripts | Syntax parsed only |

## 6. Not verified / still open

- **No real hardware or Windows run of this code.** Everything in [TESTING.md](TESTING.md) is pending, including ADB/Fastboot over two PCs, driver repair, sleep prevention, tray notifications, elevation behaviour, and speed over Radmin.
- The scripts and `.iss` changes were not executed; the installer was not rebuilt. **The published release `v0.1.0-20261209` does not contain these fixes.**
- The version is still 0.1.0, so old and new builds look the same. Raise it before the next release.
- The app installer is not code-signed.
- The elevated app reads and writes user-writable data/log folders and honours `UU_USB_HOME`. Acceptable for a trusted single-user PC; harden before wider distribution.

## 7. Next steps

1. Build on Windows with `scripts\build.ps1`, install on both PCs.
2. Run the TESTING.md matrix with a non-critical phone; read-only commands first.
3. Raise the version and publish a new private release (needs the owner's approval).

Never commit identities, pairing codes, logs or downloaded binaries. Do not merge or release without the owner's approval.

## 8. Change log

- **2026-12-24** — Full audit; everything in section 4; 10 new tests; this file and `CLAUDE.md` added.
- **2026-12-09** — Release `v0.1.0-20261209` (source `6038c59`), 26 tests.
