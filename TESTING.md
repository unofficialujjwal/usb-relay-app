# Hardware qualification — UU USB Redirector 0.2.4

Status: engineering preview; real two-PC USB/IP validation pending.

## Prerequisites
- Two x64 PCs with Windows 11, or Windows 10 version 2004 or later, on the same Radmin VPN network; install the same build on both and approve elevation locally.
- Use a non-critical Android phone and known-good USB data cable. Install appropriate signed Android drivers on the receiving PC.
- Confirm both USB/IP engines and the Radmin interface are detected by the application. Keep Windows security enabled.

## Acceptance matrix
| Test | Expected result | Status |
|---|---|---|
| Host and receiver installer | Signed engine prerequisites installed; app starts | Pending |
| Setup assistant: Radmin VPN missing | Install opens radmin-vpn.com in the normal browser; status changes to connected after install and join | Pending |
| Setup assistant: drivers | Missing, stopped and damaged drivers are detected; Install/Repair fixes them; green note appears | Pending |
| Host share consent and pairing | Only explicitly approved bus ID is offered to paired receiver | Pending |
| ADB attach | Device Manager shows real Android interface; adb devices -l lists expected serial | Pending |
| ADB read-only probe | adb shell getprop ro.product.model returns expected model, if debugging authorized | Pending |
| Bootloader attach | Device Manager shows Android Bootloader Interface; fastboot devices lists expected serial | Pending |
| Fastboot read-only probe | fastboot getvar product returns expected product | Pending |
| Mode change | Explicitly authorized physical-port follow reconnects correctly; no unrelated port imported | Pending |
| Revoke/detach | Receiver device disappears and local host access returns | Pending |
| VPN interruption and recovery | No stale virtual device or unauthorized reconnection | Pending |
| Independent devices | With two devices attached, stopping one does not interrupt the other | Pending |
| Host crash recovery | After ending the host process, the next start returns the device to local use | Pending |
| Stability | 30-minute idle session and repeated read-only probes complete without errors | Pending |

Do not flash, erase, unlock or write any partitions during these tests. A pass requires actual receiver-side PnP and command output, not just UI status. Record Windows builds, engine versions, device model and mode, timings, errors, and diagnostic logs. Never record pairing secrets. A successful software test or installer build is not a hardware pass.

## Software checks
Current source: 37/37 on 2026-12-24 with simulated VPN addresses and a fake USB engine; see HANDOFF.md. Earlier record:

Codex recorded 15/15 core checks passing (logs/core-test-results.txt), including real TLS on local Radmin interface. Installer SHA-256 was independently rechecked against the generated digest during handoff. No hardware was detected at handoff.
