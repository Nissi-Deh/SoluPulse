<p align="center"><img src="docs/images/logo.png" width="128" alt="SoluPulse logo"></p>

# SoluPulse

*[Version française](README.md)*

SoluPulse is a free, open source (GPL-3.0) health monitor for Windows PCs, developed for Solutech. A Windows service watches the hardware, the system, the network and the security settings around the clock. When something goes wrong, the desktop app explains it in plain language and proposes a fix; nothing runs until the user approves it. All data stays on the PC.

The app and the explanations of each problem are in French and English; you choose the language in Settings.

<p align="center"><img src="docs/images/tableau-de-bord.png" width="820" alt="SoluPulse home page: health score, everyday tasks, domains"></p>

| My PC page | Dark theme |
| --- | --- |
| <img src="docs/images/mon-pc.png" width="400" alt="My PC page: one card per component"> | <img src="docs/images/tableau-de-bord-sombre.png" width="400" alt="Home page in dark theme"> |

## Features

- **Continuous monitoring**: CPU (load, temperature, clock, power), memory and each module, graphics cards, motherboard sensors and fans, disks (free space, temperature, SSD wear, SMART, NVMe health log, known-bad firmware), battery and USB UPS, power supply rails, network (gateway, Internet, DNS, Wi-Fi, throughput), system (blue screens and their codes, unexpected shutdowns, WHEA hardware errors, CPU throttling, clock drift, crashes, failed services, startup programs, pending and failed updates, end of support) and security (antivirus, Defender exclusions, firewall, UAC, Secure Boot and its 2023 certificates, BitLocker recovery key, TPM, Remote Desktop, hosts/proxy/DNS hijacking, suspicious startup programs and scheduled tasks, vulnerable software, browser notifications and extensions, USB shortcut virus, ransomware activity, hidden crypto miners).
- **103 detection rules** across hardware, system, network and security, each with a plain-language explanation, a probable cause and a technical explanation. Trend rules watch how fast a counter rises (reallocated sectors, CPU temperature month over month, days until drive C: is full), which predicts failures better than the value alone.
- **34 fixes** (disk space recovery that actually frees space: moving personal folders to another drive, deleting large files the user ticks, developer caches, update installers, hibernation file, old Windows Update components; plus turning on System Protection and the Windows Recovery Environment, turning off Remote Desktop, cleaning a USB drive infected by the shortcut virus, rescanning hardware and installing the Windows Update driver of a failing device, cleanup, Windows repair tools, network resets, firewall, Defender update and scan), 12 of them reversible, with a restore point attempted before every system change and a check afterwards that the problem is gone. Only three harmless cleanups may run on their own, and the user can turn that off. **35 step-by-step guides** for what the user does themselves, including shrinking or moving the Docker disk, buying a UPS, replacing the CMOS battery, limiting battery charge, testing memory, updating the BIOS and saving the BitLocker recovery key.
- **Desktop app**: a guided tour on first launch; Home (health score out of 100 and what lowers it, live values); Problems to fix (each one with a button that fixes it or opens the right setting; an alert can be checked again or ignored); My PC (every component); Internet and Wi-Fi (speed test with history, Wi-Fi channels, devices on the network); Applications (unused apps, winget updates); Test the hardware (screen, keyboard, speakers, microphone, camera, disk speed); Disks and USB drives (health, tests, repair of a Windows that no longer starts); Fixes applied (journal with an Undo button); Go back (Windows restore points taken on demand or weekly); Trends over time (24 hours to a year); Windows details. Also a processor mode (cool and quiet, balanced, gaming, or the original Windows settings) also available from the tray icon, a simplified mode for a relative's PC protected by a technician code, a weekly summary, signed detection lists, update checks, Windows notifications and a tray icon colored by PC health. Light and dark themes.

Full list (French): [docs/fonctionnalites.md](docs/fonctionnalites.md).

## Security and privacy

- **Nothing runs without approval**: fixes need a single-use token issued when the user sees the fix card, bound to that Windows user and valid for 10 minutes.
- **Closed catalog**: the service only runs the fixes compiled into it, with parameters picked from lists it provides; Windows tools are called with fixed arguments, never through a shell.
- **Local only**: the app talks to the service over a local named pipe protected by an ACL; no network port is opened, and only the installed SoluPulse app is accepted as a client. Anything that affects the whole PC requires an administrator account.
- **Tamper-evident audit log** chained with SHA-256, with its fingerprints copied to the Windows event log. An administrator can still erase both: see [SECURITY.md](SECURITY.md).
- **No measurement leaves the PC**. SoluPulse contacts a few outside services, for example GitHub once a day to look for a new version (can be turned off); they see your IP address. The inventory of this PC holds no serial numbers or MAC addresses, and your documents are never opened. SoluPulse does record, for example, app names and last use, sites allowed to send notifications, and names of open Wi-Fi networks. It all stays on the PC, and uninstalling does not delete it. Full list, retention and how to erase it: [docs/donnees-collectees.md](docs/donnees-collectees.md) (in French).
- **No vulnerable driver**: sensors are read through PawnIO, never WinRing0.

## Download

Installers are published on the [releases page](https://github.com/Nissi-Deh/SoluPulse/releases): download `SoluPulse-Setup-<version>.exe` and run it. Requires Windows 10 22H2 or Windows 11, 64-bit.

## Code signing

Free code signing provided by [SignPath.io](https://signpath.io), certificate by [SignPath Foundation](https://signpath.org). Installers are built by GitHub Actions from this repository and each signing request is approved manually by the maintainer. See the [code signing policy](docs/politique-signature.md) (French). Until signing is active, Windows shows "Unknown publisher": click **More info**, then **Run anyway**.

## Building

Requirements: Windows 10 22H2 or 11 x64, .NET 10 SDK.

```powershell
dotnet build SoluPulse.sln
dotnet test SoluPulse.sln
./build/build-installer.ps1 -Version 2.0.0
```

Architecture, development setup and installer details are described in the [French README](README.md).

## License

SoluPulse is free software by Solutech, released under the [GNU GPL version 3 or later](LICENSE). Third-party components keep their own licenses ([installer/licences](installer/licences)). To report a vulnerability, see [SECURITY.md](SECURITY.md).
