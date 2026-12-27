<p align="center"><img src="images/logo.png" width="96" alt="Uninstaller logo"></p>

<h1 align="center">Uninstaller</h1>

<p align="center">
  <b>Removes a program together with what it leaves behind, and lets you undo it.</b><br>
  A modern uninstaller for Windows 10 and 11.
</p>

<p align="center">
  <a href="https://github.com/Nikitabezruchko/Uninstaller-releases/releases/latest"><img src="https://img.shields.io/github/v/release/Nikitabezruchko/Uninstaller-releases?label=version&color=5566c3" alt="version"></a>
  <a href="https://github.com/Nikitabezruchko/Uninstaller-releases/releases"><img src="https://img.shields.io/github/downloads/Nikitabezruchko/Uninstaller-releases/total?label=downloads&color=5566c3" alt="downloads"></a>
  <img src="https://img.shields.io/badge/Windows-10%20%7C%2011%20(x64)-5566c3" alt="Windows 10 | 11 (x64)">
</p>

<p align="center">
  <a href="https://github.com/Nikitabezruchko/Uninstaller-releases/releases/latest"><b>Download</b></a> ·
  <a href="#how-it-works">How it works</a> ·
  <a href="#features">Features</a> ·
  <a href="#faq">FAQ</a> ·
  <a href="README.ru.md">Русский</a>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="images/main-dark.png">
    <img src="images/main-light.png" width="900" alt="The list of programs with categories, search and details">
  </picture>
</p>

## Why Uninstaller

A program's own uninstaller often leaves folders in AppData, registry keys, services and startup entries. Uninstaller finds them, explains each one, and removes only what you choose.

| | |
|---|---|
| **Safe** | Whatever may belong to another program cannot be selected and is not listed by default. Protected Windows folders and registry keys are never touched. |
| **Clear** | Every item says why it is linked to the program and how certain that is. |
| **Reversible** | Leftovers go to the quarantine by default. Bring back everything or a single item. |
| **Calm** | A clean interface with light and dark themes, in six languages. |

## How it works

**1. Choose a program and press Uninstall.** Its own uninstaller runs first. If there is none, Uninstaller finds the program's files and entries itself.

**2. Look through what is left.** Files and folders, registry, services, scheduled tasks, startup entries, shortcuts, file associations and firewall rules.

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="images/leftovers-dark.png">
    <img src="images/leftovers-light.png" width="900" alt="Leftovers with the reason and the confidence level of each item">
  </picture>
</p>

**3. Remove what is checked.** By default it is kept in the quarantine for 30 days, up to 10 GB.

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="images/quarantine-dark.png">
    <img src="images/quarantine-light.png" width="900" alt="Quarantine: what was removed and how to restore it">
  </picture>
</p>

## Features

- **Every kind of program in one list:** desktop programs, MSI packages, Microsoft Store apps, Scoop and Chocolatey packages.
- **Several programs in one go,** with one list of leftovers at the end.
- **Games** from Steam, Epic Games, GOG, Ubisoft Connect, EA app, Riot and Battle.net. Save files are listed separately and are not selected by default.
- **Broken entries:** programs that are gone but still listed in Windows.
- **Lost programs:** folders of programs Windows no longer knows about. Nothing is selected in advance.
- **Windows components** you do not need can be turned off, and on again.
- **Explorer context menu** item (off by default).
- **Languages:** English, German, Spanish, French, Ukrainian and Russian.

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="images/extras-dark.png">
    <img src="images/extras-light.png" width="900" alt="Extras: programs without an entry in Windows, and Windows components">
  </picture>
</p>

## Installation

1. Open the [latest release](https://github.com/Nikitabezruchko/Uninstaller-releases/releases/latest).
2. Under **Assets**, download `Uninstaller-setup-*.exe` and run it.

**Requirements:** Windows 10 or 11 (x64) and administrator rights. You do not need to install .NET.

## FAQ

<details>
<summary><b>Why does Windows show a SmartScreen warning?</b></summary>
<br>
The installer does not have a publisher's digital signature yet. Download it only from this page.
</details>

<details>
<summary><b>Can I get back something I removed?</b></summary>
<br>
Yes, while it is in the quarantine. Open <b>Quarantine</b>, choose the program and press <b>Restore</b>. This brings back the leftovers, not the program that its own uninstaller removed. If you turned the quarantine off or chose to delete permanently, the items cannot be restored.
</details>

<details>
<summary><b>Does it connect to the internet?</b></summary>
<br>
It checks for a new version once a day. You can turn this off in the settings.
</details>

<details>
<summary><b>Is the source code available?</b></summary>
<br>
Yes, it is in this repository. See <a href="#building-from-source">Building from source</a>.
</details>

## Building from source

You need Windows and the .NET 10 SDK; the exact version is in [global.json](global.json).

```powershell
dotnet build
dotnet test
powershell -ExecutionPolicy Bypass -File installer/build.ps1   # the installer, in artifacts/installer
```

| Project | What it does |
|---|---|
| `src/Uninstaller.Core` | Search for leftovers, safety rules and removal scenarios. It has no direct access to the system. |
| `src/Uninstaller.Platform` | Registry, files, services, MSI, Store packages, Task Scheduler and firewall. |
| `src/Uninstaller.App` | The interface: WPF, WPF-UI and CommunityToolkit.Mvvm. |

The tests use fakes or their own temporary sandbox and do not uninstall your programs. A build of your own does not check for updates. Marks such as `F-093`, `S-05` or `ADR-014` in comments refer to internal design notes that are not part of this repository.

## Feedback

Found a bug or missing something? [Open an issue](https://github.com/Nikitabezruchko/Uninstaller-releases/issues/new/choose). English and Russian are both fine.

## License

[GPL-3.0](LICENSE). Third-party components are listed in [THIRD-PARTY-NOTICES.txt](src/Uninstaller.App/THIRD-PARTY-NOTICES.txt).

<sub>The screenshots use demo data. Product names belong to their owners.</sub>
