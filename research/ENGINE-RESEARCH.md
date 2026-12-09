# USB engine research — 2026-12-07

## Selected stack

- Host: [dorssel/usbipd-win v5.3.0](https://github.com/dorssel/usbipd-win/releases/tag/v5.3.0), GPL-3.0-only; official x64 MSI.
- Receiver: [vadimgrn/usbip-win2 v.0.9.8.1](https://github.com/vadimgrn/usbip-win2/releases/tag/v.0.9.8.1), BSD-2-Clause; official x64 EXE with Microsoft-signed kernel driver package.
- These are separate upstream programs. Keep their licenses and corresponding source with redistribution. usbipd contains VirtualBox-derived drivers; upstream Drivers/README.md explains source provenance.
- Windows 10 x64 1903+ meets client minimum; this application targets Windows 11 x64.
- No WSL or second VPN is necessary. The receive UDE driver creates actual Windows USB devices. Android function drivers remain an independent requirement: Windows/OEM signed ADB and bootloader drivers must match each device mode. USB redirection does not manufacture missing vendor drivers.

## Pinned release assets

```
https://github.com/dorssel/usbipd-win/releases/download/v5.3.0/usbipd-win_5.3.0_x64.msi
SHA256 1c984914aec944de19b64eff232421439629699f8138e3ddc29301175bc6d938

https://github.com/vadimgrn/usbip-win2/releases/download/v.0.9.8.1/USBip-0.9.8.1-x64.exe
SHA256 38cad6d4432b52d5bb9409d9ad03b72fdffc4ada4cd3a48fbeca1a2752a8518a
```

GitHub release API metadata is preserved in this directory. Verify downloaded asset hashes before executing them. Also verify extracted driver catalogs, since outer installer signing and kernel-driver signing are distinct checks. Never use the upstream developer test certificate, change Secure Boot, or enable test signing. The master development installer script defines TEST_SIGNED_DRIVERS; do not substitute a local driver build for the official signed release.

## Host commands

```powershell
usbipd.exe state
usbipd.exe bind --busid 2-3
usbipd.exe unbind --busid 2-3
usbipd.exe detach --busid 2-3
```

bind persists an instance ID in registry. It does not automatically cover a new Windows USB instance after Android changes mode. The normal bind command retains the device's regular function driver until import; avoid --force by default because forced binding replaces the local driver.

Machine-readable state is an object with a Devices array. The schema below is illustrative, not a detected device:

```json
{
  "Devices": [
    {
      "BusId": "2-3",
      "ClientIPAddress": null,
      "Description": "<real Windows description>",
      "InstanceId": "<real Windows instance ID>",
      "IsForced": false,
      "PersistedGuid": "<persisted binding GUID or null>",
      "StubInstanceId": null
    }
  ]
}
```

BusId null means the persisted device is absent. PersistedGuid non-null means bound. ClientIPAddress non-null means attached to a client. A tunnel makes the backend see the loopback address; the application must report the independently authenticated peer rather than claim the backend client IP identifies the remote VPN peer.

## Receiver commands

Place global --tcp-port before the subcommand. The bridge must remain listening after the CLI process exits: the kernel UDE driver opens and maintains the TCP connection itself.

```powershell
usbip.exe --tcp-port 43241 list -r 127.0.0.1
usbip.exe --tcp-port 43241 attach -r 127.0.0.1 -b 2-3 --once --terse
usbip.exe port
usbip.exe detach -p 1
```

The numeric result of a successful --terse attach is a local virtual hub port, not an upstream USB bus ID. --once prevents hidden driver retry loops; let the application own bounded retries and state reporting. Without --once, detach alone may not stop all queued attach attempts, which have separate attach --stop controls. Do not use detach --all, attach --stop-all, or port --stash to manage app-owned devices; those affect other applications or persist reconnects across reboots.

Exact v.0.9.8.1 source describes port output:

```text
Imported USB devices
====================
Port 01: device in use at <speed>
         <vendor/product>
           -> usbip://127.0.0.1:43241/2-3
           -> remote bus/dev: 002/003
           -> serial: <serial>
           -> mode: zero-copy
```

This format comes from source inspection, not a hardware test. Parse both local bridge TCP port and remote bus ID; independent peers can use identical bus IDs. Empty successful stdout means there are no imported devices. A nonzero exit or malformed output is an error/unknown state, not a successful disconnection.

## Transport authorization

usbipd listens on all IP addresses. Source Server.cs uses TcpListener.Create(port); the supported configuration changes only TCP port. Its installer creates a broad local-subnet firewall allow rule. Plain USB/IP has no suitable pairing authentication.

Use a dedicated inbound BLOCK rule for external TCP3240 before enabling sharing, with the application reaching the backend through loopback. Microsoft firewall block rules take precedence over allow rules. The application TLS endpoint should bind only the detected Radmin IPv4 address. Confirm the Windows firewall is enabled for every applicable profile; if it cannot enforce isolation, refuse to expose the host. Third-party firewall behavior requires separate verification.

Authenticate TLS with pinned certificate identity and a high-entropy pairing secret. Bound connection count, pre-authentication timeout, message size, and handshake duration. Track active sessions so revocation stops existing streams. Never log pairing secrets.

A raw authenticated relay would expose all devices already shared by usbipd, including devices bound outside this app. Prefer application metadata enumeration of approved devices, and accept only an OP_REQ_IMPORT first message (USB/IP 0x0111, request code 0x8003, status0, 32-byte NUL-terminated busid) whose current port authorization is still valid. DEVLIST need not be proxied for kernel attach when the application supplies the approved bus ID. Recheck authorization when starting the relay. The relay must close both directions when one side ends and on revoke, host stop, interface change, or app exit.

## Mode change identity and consent

usbipd BusId derives DEVPKEY_Device_LocationInfo, for example Port_#0003.Hub_#0002 becomes 2-3. It identifies a physical hub/port within the current Windows enumeration, not the phone's identity. Reboot can renumber hubs. USB 2 and USB 3 enumeration can also differ.

An Android mode transition can change PID, VID, USB serial and instance ID; no general proof of the same physical phone exists from these fields alone. If the user explicitly authorizes following a physical port for the current session, a short reconnect grace period can handle a mode transition, but that same authorization includes a replacement device inserted in that port. Make the trust scope visible, clear it on app exit, and require new authorization for another USB port. Do not silently establish permanent bus-id or broad VID-only usbipd AutoBind policies. The upstream policy engine currently ignores client IP and supports AutoBind only; specifying BusId and HardwareId combines both with AND.

## Hardware qualification still required

No real remote USB import was performed in this research. ADB, fastboot, Fastbootd, Device Manager enumeration, USB mode transition recovery, flashing-tool compatibility, link drop recovery and long-session stability require two Windows PCs joined to Radmin VPN and physical Android hardware. The latest client release specifically notes possible regressions after substantial changes. Treat an installer build or loopback protocol test as engineering validation, never as proof of USB functionality or production readiness.

## Primary source locations

- https://github.com/dorssel/usbipd-win/blob/v5.3.0/README.md
- https://github.com/dorssel/usbipd-win/blob/v5.3.0/Usbipd/Server.cs
- https://github.com/dorssel/usbipd-win/blob/v5.3.0/Usbipd.Automation/Device.cs
- https://github.com/dorssel/usbipd-win/blob/v5.3.0/Usbipd/WindowsDevice.cs
- https://github.com/dorssel/usbipd-win/blob/v5.3.0/Usbipd/Policy.cs
- https://github.com/vadimgrn/usbip-win2/blob/v.0.9.8.1/userspace/usbip/usbip.cpp
- https://github.com/vadimgrn/usbip-win2/blob/v.0.9.8.1/userspace/usbip/port.cpp
- https://github.com/vadimgrn/usbip-win2/blob/v.0.9.8.1/userspace/usbip/attach.cpp
- https://www.kernel.org/doc/html/latest/usb/usbip_protocol.html

