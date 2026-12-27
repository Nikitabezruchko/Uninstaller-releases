# Uninstaller

**A modern uninstaller for Windows 10 and 11. It removes a program together with what it leaves behind, does not offer files that may belong to other programs, and lets you undo it.**

[Русская версия](README.ru.md)

## [⬇ Download the latest version](../../releases/latest)

Under **Assets**, pick `Uninstaller-setup-*.exe`. Windows 10 or 11 (x64) and administrator rights are required. You do not need to install .NET.

![The list of programs with categories, search and details](images/main.png)

## Why

A program's own uninstaller often leaves folders in AppData, registry keys, services and startup entries. Many cleanup tools find them, but look dated or leave it to you to work out what is safe to delete. Uninstaller is made for people who do not want to study the registry.

- **Safe.** Whatever may belong to another program cannot be selected and is not listed by default. Protected Windows folders and registry keys are never touched.
- **Clear.** Every item says why it is linked to the program and how certain that is.
- **Reversible.** Leftovers go to the quarantine by default, and you can bring back everything or a single item.
- **Easy on the eyes.** A calm interface with light and dark themes.

![Leftovers with the reason and the confidence level](images/leftovers.png)

## How it works

1. Choose a program and press **Uninstall**. Its own uninstaller runs first. If there is none, Uninstaller finds the program's files and entries itself.
2. Look through what is left: files and folders, registry, services, scheduled tasks, startup entries, shortcuts, file associations and firewall rules.
3. Remove what is checked. By default it is kept in the quarantine for 30 days, up to 10 GB.

![Quarantine: what was removed and how to restore it](images/quarantine.png)

## Also

- Several programs in one go.
- Desktop programs, MSI packages, Microsoft Store apps, and Scoop and Chocolatey packages in one list.
- Turning off Windows components you do not need.
- Finding folders of programs Windows no longer knows about. Nothing is ticked in advance.
- Games from Steam, Epic Games, GOG, Ubisoft Connect, EA app, Riot and Battle.net. Save files are listed separately and are not selected by default.
- An item in the Explorer context menu (off by default).
- English, German, Spanish, French, Ukrainian and Russian.

## Good to know

- If something goes wrong, please [open an issue](../../issues).
- The installer is not signed yet, so Windows may show a SmartScreen warning.
- The app checks for a new version once a day. You can turn this off in the settings.
- This repository holds the releases; the source code is not published.

<sub>The screenshots use demo data.</sub>
