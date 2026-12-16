# PkgForge

One tool for PlayStation 4 and PlayStation 5 package (`.pkg`) files: view them, extract one or
many at once, build, rebuild with changes, merge a game with its updates, validate, rename, and
look titles and official updates up online. It is a single `PkgForge.exe` that runs as a desktop
app, as a command-line tool, and as its own installer.

![Library, Console Dark theme](docs/screens/library-dark.png)

## Contents

- [What it does](#what-it-does)
- [What works with which package](#what-works-with-which-package)
- [Getting started](#getting-started)
- [The desktop app](#the-desktop-app)
- [Extracting: where the output goes](#extracting-where-the-output-goes)
- [Rebuilding and merging](#rebuilding-and-merging)
- [Online lookups and update downloads](#online-lookups-and-update-downloads)
- [Command line](#command-line)
- [Installing and uninstalling](#installing-and-uninstalling)
- [Limits and things not verified](#limits-and-things-not-verified)
- [Building from source](#building-from-source)
- [Project layout](#project-layout)
- [Licences and notices](#licences-and-notices)

## What it does

| Area | Features |
|---|---|
| **View** | Title, IDs, type, region, versions, required firmware, signing, whether the contents can be opened and why not; every `param.sfo` / `param.json` value with plain-language meanings; the entry table; the file tree; artwork. |
| **Extract** | PS4 and PS5 fake packages (PS5 Kraken-compressed images included), one or a whole batch in one go. Output next to each package, or in a folder you choose; each package in its own folder (named from a pattern), or everything together in one folder. Live preview of every output path before starting. Whole package, metadata only, a single file or folder from the tree, optional rebuild project, optional raw entries. Parallel (large files are split across threads), cancellable, with free-space check and three policies for files that already exist; files are written under a temporary name until complete, so an interrupted run never leaves a full-size but partly empty file. |
| **Build** | Fake-signed PS4 packages from a `.gp4` project or straight from a prepared folder (a project is generated for it). Retail-signed packages install on an unmodified console. |
| **Rebuild** | Extract → change → build in one step: title, version, content ID, any `param.sfo` value, icon, passcode, and a folder of files to add or replace. |
| **Merge** | A game plus its updates → one package that installs already updated. |
| **Standalone update** | A patch package tied to its base game, built with the leaked Sony publishing tool `orbis-pub-cmd` — the one kind of update the open-source engine cannot produce on its own. |
| **Validate** | Recomputes every digest in a package and checks the signatures that can be checked with public keys. |
| **Keys** | A bundled key ring (the leaked Sony private keysets) plus a community database of content-ID → passcode / EKPFS mappings, so retail packages with no key of their own can still be opened. |
| **Online** | Name, cover, edition, publisher, release date and regional siblings from Sony's public catalogue; the latest official update with size, firmware, hashes and direct download links, every source shown and copyable; resumable, hash-checked downloads that join split parts into one file. Community archives (OrbisPatches, ProsperoPatches) are linked and tagged; a link copied from them can be pasted in. |
| **Organise** | Rename files from a pattern, export the list as CSV or JSON, join split downloads (`name_0.pkg`, `name_1.pkg`…), edit `param.sfo`. |
| **Comfort** | Drag and drop, search and filters, list or cover view, six themes plus follow-Windows, a job queue with speed and time left, remembered library, right-click menu in Explorer, portable or installed. |

## What works with which package

| Package | View and artwork | Validate | Extract files | Rebuild / merge | Online |
|---|---|---|---|---|---|
| PS4 fake-signed (fPKG) | yes | all digests and signature | yes | yes | yes |
| PS4 with a passcode you know | yes | digests | yes | yes | yes |
| PS4 retail, no key | yes (plain entries) | all structural digests; the signature and the base-relative digests cannot be checked | no — metadata only | no | yes |
| PS4 update package | yes | yes | yes, if fake-signed | merge into its game (not standalone) | yes |
| PS5 fake (fPKG) game or DLC | yes (`param.json`, icon) | structure only | yes (default or your passcode) | no | yes |
| PS5 fake update (layer image) | yes | structure only | no — needs its base game, not implemented | no | yes |
| PS5 retail | yes, when metadata is plain | structure only | no | no | yes |
| PS5 split set (`_0.pkg` … `_sc.pkg`) | yes, read from the `_sc` part | structure only | no | no | yes |
| PS5 delta update (`-DP.pkg`) | yes | structure only | no — it holds only changes | no | yes |
| Later parts of a split set (`_1.pkg`…) | yes, from the first part | — | no — join the parts first | no | yes |
| PS5 FFPKG / UFS2 image (`.ffpkg`) | yes | structure only | yes | no | yes |
| PS5 FFPFSC compressed image (`.ffpfsc`) | yes | structure only | yes | no | yes |
| PS5 raw exFAT image (`.exfat`) | yes | structure only | yes | no | yes |
| PS5 unpacked application folder | yes | structure only | yes | no | yes |

When something cannot be done the app says so in words, on the package and in the extract preview,
instead of failing halfway. Two limits are worth knowing up front:

- **Retail packages are encrypted with keys that are not on a PC.** No tool can open them without
  the package's own passcode or EKPFS key. PkgForge accepts either if you have one.
- **PS5 support is extraction only.** PS5 fake packages are opened, browsed and extracted
  (including Kraken-compressed ones), and so are the other PS5 container formats — FFPKG/UFS2
  images, FFPFSC compressed images, raw exFAT images and unpacked application folders. Building,
  rebuilding or merging PS5 packages is not implemented, and PS5 fake updates need their base game,
  which is not handled yet. Small PS5 DLC fake packages are usually unlockers whose file system is
  empty; for those only the metadata comes out, which is correct.

## Getting started

`dist\PkgForge.exe` is the whole program: self-contained, about 83 MB, no .NET or other install
needed. Copy it anywhere and run it. Keep the `dist\tools` folder next to it — the standalone-update
feature runs the leaked Sony publishing tools (`orbis-pub-cmd`, `prospero-pub-cmd`) from there.

- **Portable:** just run it. Preferences are kept in `PkgForge.settings.json` beside the exe (or
  under `%APPDATA%\PkgForge` if that folder is not writable).
- **Installed:** Settings → Installation → *Install for me*, or `PkgForge.exe install`. See
  [Installing and uninstalling](#installing-and-uninstalling).

Drop `.pkg` files or folders onto the window, or start it with paths:

```powershell
.\PkgForge.exe "D:\Packages"
```

## The desktop app

| Page | What is there |
|---|---|
| **Library** | Your packages as a list or as covers. Search, filter by type, platform, extractable, locked or problems. Select one for details, several for batch work. |
| **Queue** | Every extraction, build, validation and download with progress, speed, time left, a log, cancel, and a button to open the result. Jobs run one after another. |
| **Online** | Look up any title ID or content ID, or paste a link, without having the package. |
| **Tools** | Build, merge, create a project, edit `param.sfo`, join parts, rename, export, command-line help. |
| **Settings** | Themes, passcodes to try, library and online options, installation. |

The detail pane has five tabs: **Overview** (facts, warnings, the reason a package is locked, a
link to try a passcode or key), **Parameters**, **Entries**, **Files** (the tree; extract one file
or folder from it) and **Online**.

![Cover view, Console White theme, file tree](docs/screens/library-covers-light.png)

Shortcuts: `Ctrl+O` add packages, `Ctrl+E` or `Enter` extract, `Ctrl+F` search, `Del` remove from
the list, `F5` re-read the selection, double-click to extract, right-click for everything else.

**Themes:** Console Dark, Console White, Dynamic Blue, OLED Black, Ember, Aurora, and Follow
Windows. The palette button in the title bar cycles through them.

![Settings with the Dynamic Blue theme](docs/screens/themes-ps4-blue.png)

## Extracting: where the output goes

Two independent choices decide every output path, and the dialog shows the result for each package
before anything is written.

| Where | How | Result for `D:\A\game.pkg` and `E:\B\dlc.pkg` |
|---|---|---|
| Next to each package | Each in its own folder | `D:\A\game\…` and `E:\B\dlc\…` |
| Next to each package | All together | `D:\A\…` and `E:\B\…` (directly in each package's folder) |
| In a folder I choose (`X:\out`) | Each in its own folder | `X:\out\game\…` and `X:\out\dlc\…` |
| In a folder I choose (`X:\out`) | All together | `X:\out\…` (one merged tree) |

- **Folder names** come from a pattern. Default `{file_name}`; tokens: `{title}` `{title_id}`
  `{content_id}` `{region}` `{type}` `{category}` `{app_ver}` `{version}` `{sys_ver}` `{platform}`
  `{label}`. Example: `{title} [{title_id}] [{type}]` → `Starfall Odyssey [CUSA41001] [Update]`.
- **Clashes** inside one batch are numbered (`game`, `game (2)`). An existing folder is reused
  unless you tick "make a new one".
- **All together** applies packages in the order game → updates (oldest first) → DLC, so a game and
  its updates give one correctly patched tree.
- **Names Windows cannot hold** (reserved names, `:` `?`, trailing dots, two names differing only
  by case) are written under a safe name and reported; the rebuild project keeps the original name,
  so a rebuild is still exact.

![Extract dialog with live preview](docs/screens/extract-dialog.png)

![Queue after a batch extraction, OLED Black theme](docs/screens/queue.png)

## Rebuilding and merging

**Rebuild** (one package): leave a field blank to keep it. The original file is never modified;
the result is written under a temporary name and only renamed once it is complete and reads back
correctly. Working files go in a hidden folder beside the output and are removed afterwards unless
you ask to keep them.

**Merge** (a game and one or more updates): the game is extracted, each update is laid over it in
version order whatever order you list them in, `param.sfo` is turned back into a game's (base
category restored, keys only the base had are kept, version from the newest update), and one game
package is built.

**Why updates cannot be rebuilt on their own:** a standalone update must be tied to its base game
(base digests, PlayGo data, patch flags) in a way the open-source engine cannot produce, and an
update built without that fails to install. PkgForge refuses and offers the merge instead.

Buildable kinds: game/app, DLC with data, DLC unlock key. Not buildable: update, remaster, theme.

![Merge dialog, Ember theme](docs/screens/merge-dialog.png)

## Keys, retail signing and standalone updates

**The key ring.** Retail packages are encrypted with keys that are not on a PC, so a tool normally
cannot open them without the package's own passcode or EKPFS key. PkgForge bundles the leaked Sony
private keysets it can use (the fake image key, the debug RIF key and the package-derived-key-3 key)
and keeps a community database of content-ID → passcode / EKPFS mappings in Settings. When a
package's key is not stored in the file, PkgForge tries the bundled keys and then the community
database, and says which one unlocked it. Add a line like
`UP0000-CUSA00000_00-EXAMPLE0000000=00000000000000000000000000000000` to the key database in
Settings → Keys and a retail package of that title opens.

**Retail signing.** A built package is fake-signed by default, which installs on a jailbroken
console. Set the signing mode to *retail* (Settings → Sources and tools, or `--signing retail`) and
the image key and header signature are wrapped with the retail key instead, so the package installs
on an unmodified console. Sony never published the retail key, so it is supplied as a hex RSA-2048
key in Settings; without one, retail signing falls back to the fake keyset.

**Standalone updates.** A standalone update (patch) package must be tied to its base game in a way
the open-source engine cannot produce, so PkgForge builds it with the leaked Sony publishing tool
`orbis-pub-cmd`, which is bundled next to the app. Tools → *Standalone update* (or
`pkgforge update <base.pkg> <update.gp4|folder>`) picks the base game and the update project, and
the tool builds a patch package that installs on its own. The base package is rebuilt with
`orbis-pub-cmd` first when it carries no storage type, so a base built by PkgForge itself works too.

**Sources.** The app only contacts hosts on its allow-list: Sony's own servers plus the community
archives OrbisPatches (PS4) and ProsperoPatches (PS5), each tagged *official* or *unofficial* in
front of it. Any other host is refused. Add more hosts in Settings → Sources and tools.

## Online lookups and update downloads

Nothing is contacted until you press **Look up** (or turn on automatic lookups in Settings, which
is off by default). Only the title ID, or the address you pasted, is sent. There is no account,
cookie or identifier.

| What | Source | Works from |
|---|---|---|
| Name, cover, background, PS4 Pro / VR flags | Sony title database (TMDB2) | PS4 title ID |
| Name, publisher, edition, release date, genres, regional siblings, artwork | PlayStation catalogue | PS4 or PS5 title ID |
| Latest update: version, size, firmware, digest, parts with hashes | Sony update server (version file + manifest) | PS4 title ID; PS5 package or pasted link |

- Every address the answer came from is listed under **Sources**, and every download address is
  shown in full with a copy button.
- **PS5 update addresses cannot be derived from a title ID** (they contain a random ID). They are
  read from a PS5 package's `param.json`, or you can paste a `…-version.xml` or manifest link.
- **Sony publishes only the newest update.** Older versions are archived by
  [OrbisPatches](https://orbispatches.com) (PS4) and [ProsperoPatches](https://prosperopatches.com)
  (PS5). PkgForge links to the title's page there. It does not read download links from those
  sites, because they sit behind a bot check; a version XML, manifest or `.pkg` link copied from
  them can be pasted into the Online page and is then handled like any other.
- Only addresses on `…playstation.net` and `…playstation.com` are accepted, including for pasted
  links and redirects.
- **Downloads** fetch every part into one `.pkg`, resume after an interruption (progress is
  recorded every second in a small `.partial.json` beside the file), and check each part against
  the published hash (SHA-1 on PS4, SHA-256 on PS5). On PS4 the finished package's own digest is
  also compared with the one the update server lists. A direct `.pkg` link has no published hash,
  so that download is checked with the package's internal digests instead.
- Official updates are retail-encrypted: they install on a console that owns the game and cannot
  be extracted on a PC.

![Online page](docs/screens/online.png)

## Command line

The same exe is the command-line tool: `PkgForge.exe <command> [options]`. After installing, the
command is `pkgforge`.

```text
info      Show title, IDs, version, firmware, signing and extractability
entries   List the entries stored in the package body
list      List the files inside a package
validate  Check digests and signatures
extract   Extract one or many packages
join      Join split parts into one file
build     Build a package from a .gp4 project or a prepared folder
gp4       Create a .gp4 project for a prepared folder
rebuild   Extract, change and rebuild a package in one step
merge     Merge a game with its updates into one updated package
update    Build a standalone update (patch) package with orbis-pub-cmd
sfo       Show or edit a param.sfo file
rename    Rename package files from a naming pattern
export    Write a CSV or JSON list of packages
lookup    Fetch name, cover, edition and region for a title
updates   Show the latest official update and its download links
download  Download the latest official update (resumable, verified)
help <command>, version, install, uninstall
```

Examples:

```powershell
pkgforge info game.pkg --details
pkgforge extract game.pkg
pkgforge extract D:\pkgs --recursive --out E:\dump --name "{title} [{title_id}]"
pkgforge extract base.pkg update.pkg --out E:\merged --layout shared
pkgforge extract D:\pkgs --dry-run
pkgforge extract game.pkg --only sce_sys --only eboot.bin --existing skip
pkgforge build D:\work\mygame --out D:\out
pkgforge rebuild game.pkg --title "My Title" --app-ver 01.05 --overlay D:\mods
pkgforge merge base.pkg update1.pkg update2.pkg --out merged.pkg
pkgforge update base.pkg D:\work\myupdate --out D:\out
pkgforge build D:\work\mygame --out D:\out --signing retail
pkgforge validate D:\pkgs --recursive
pkgforge rename D:\pkgs --name "{title} [{title_id}] v{app_ver}" --dry-run
pkgforge export D:\pkgs --csv list.csv --json list.json
pkgforge updates CUSA07408
pkgforge download CUSA07408 --out D:\updates
```

Exit codes: `0` success, `1` failure (including a package that fails validation), `2` wrong usage.
Results go to standard output and progress and warnings to standard error, so output can be piped.

**Waiting for the command to finish.** `PkgForge.exe` is a windowed program, so an interactive
PowerShell or cmd prompt returns before its output ends. The installed `pkgforge` command is a
small batch shim that waits. With the portable exe, any of these wait too: pipe the output
(`.\PkgForge.exe info a.pkg | Out-Host`), run it from a script or batch file, or use
`Start-Process -Wait`.

## Installing and uninstalling

Installing needs no administrator rights and changes only your own user profile.

| What | Where |
|---|---|
| Program | `%LOCALAPPDATA%\Programs\PkgForge\PkgForge.exe` plus `pkgforge.cmd` |
| Shortcuts | Start menu; desktop if chosen |
| Uninstall entry | Settings → Apps → Installed apps (`HKCU\…\Uninstall\PkgForge`) |
| Right-click menu (optional) | "Open with PkgForge" and "Extract here with PkgForge" for `.pkg` files |
| `pkgforge` command (optional) | The install folder is added to your user `PATH` |
| Preferences | `%APPDATA%\PkgForge\settings.json` |

```powershell
.\PkgForge.exe install                  # all of the above except the desktop shortcut
.\PkgForge.exe install --desktop --no-path --no-shell-menu --no-start-menu --quiet
pkgforge uninstall                      # keeps preferences
pkgforge uninstall --purge              # removes preferences too
```

Uninstalling removes everything in the table. Your package files are never touched.

## Limits and things not verified

Stated plainly, so nothing here is taken on trust:

- **No package built by this tool was installed on a console during development.** Built packages
  are checked by reading them back, recomputing every digest, and extracting them again and
  comparing every byte with the sources. The engine underneath is the one the homebrew community
  has used on real consoles for years, with the fixes listed in
  [src/Engine/PATCHES.md](src/Engine/PATCHES.md), but the merged-package and nested-`sce_sys`
  paths in particular deserve a real-hardware test before you rely on them.
- **Tests use small packages** (tens of megabytes, a few hundred files) built by the engine itself.
  One real retail package was also checked by hand: the official 34.9 MB update for CUSA00001,
  downloaded with PkgForge. It is recognised as a locked retail update with its real artwork and
  parameters, 49 of its digests verify, and its metadata extracts. No multi-gigabyte package and no
  real package with a compressed file system was available, so those paths rest on code review and
  on a synthetic compressed image, not on a real run.
- **PS5 fake packages were tested on real ones.** All 26 in one real library opened; files
  extracted from a 34 GB game (9 GB of them, single- and multi-threaded with identical results)
  and from a 206 GB game have valid PS5 executable headers and readable text and JSON. The
  extracted files were not run on a console. PS5 extraction uses the ProsperoPkgTool engine,
  which its author describes as experimental and not hardware-tested.
- **Online endpoints were exercised live** on 16 December 2026 (PS4 update lookup, PS5 version file
  and manifest, catalogue, title database). They are Sony's own servers and can change.
- **The update downloader was tested on one single-part PS4 update** (CUSA00001 v01.07, 34.9 MB):
  a clean download, and one killed at 35% and resumed, gave byte-identical files that match both
  the part hash and the package digest Sony publishes. Joining a multi-part update and any PS5
  download were not run (the smallest multi-part update found was 8.7 GB).
- **The interface was checked by rendering it** in every theme and by a scripted batch extraction
  through the app's own queue, not by a person clicking every button. The rebuild, merge, rename
  and `param.sfo` dialogs were rendered and their logic is covered by the core tests; their buttons
  were not pressed.
- **Engine limits:** at most 98,304 files and folders per package (larger projects are refused
  rather than built wrongly); no compression of the file system image on build; one PlayGo chunk;
  the build step itself cannot be cancelled once it is writing (cancel is honoured before and after).
- **The retail key is not published.** Sony never released the retail signing key, so retail signing
  uses a hex RSA-2048 key you supply in Settings; without one it falls back to the fake keyset. The
  leaked private keysets PkgForge bundles are the fake image key, the debug RIF key and the
  package-derived-key-3 key — enough to open fake packages and to unwrap a retail package's stored
  passcode or image key when one of them matches, but not a general retail unlock.
- **Standalone updates need `orbis-pub-cmd`.** The bundled leaked Sony publishing tool builds the
  patch package; without it (or if the tools folder is moved) the standalone-update tool says so.
  The base package is rebuilt with the tool first when it carries no storage type.
- **Windows only**, x64.

## Building from source

Requirements: the .NET 10 SDK on Windows.

```powershell
.\build.ps1                                   # run the tests, then publish dist\PkgForge.exe
.\build.ps1 -SkipTests
.\build.ps1 -RuntimePackVersion 10.0.15       # pin the runtime pack, e.g. to build offline
```

Or by hand:

```powershell
dotnet publish src/App/PkgForge.App.csproj -c Release -o dist
Copy-Item src/App/tools/orbis-pub   dist/tools/orbis-pub   -Recurse -Force
Copy-Item src/App/tools/prospero-pub dist/tools/prospero-pub -Recurse -Force
```

The single-file publish does not copy the leaked Sony publishing tools next to the exe, so the two
`Copy-Item` lines are needed when publishing by hand; `build.ps1` does them for you.

**Tests.** `tests/PkgForge.Tests` is a self-contained console program (no test framework to
download). It builds real fake-signed packages, then inspects, validates, extracts, rebuilds and
merges them, comparing bytes with the sources: 354 checks covering round trips, passcodes and keys,
every output layout, selective extraction and existing-file policies, cancellation, DLC and unlock
keys, damaged, truncated and locked files, PS5 containers, a Kraken-compressed PS5 fake package
built by the PS5 engine and extracted byte for byte, the library tools, package-size edge cases, the
command line, the key ring, the source allow-list, retail signing and standalone updates built with
`orbis-pub-cmd`.

```powershell
dotnet run --project tests/PkgForge.Tests -c Release
dotnet run --project tests/PkgForge.Tests -c Release -- --only merge
dotnet run --project tests/PkgForge.Tests -c Release -- samples D:\demo D:\icons   # demo packages
```

**Screenshots.** The app can render itself to a file, which is how the pictures in this document
were made and how the interface was checked during development:

```powershell
.\PkgForge.exe D:\demo --snapshot shot.png --theme ps5-dark --select 0 --tab files
.\PkgForge.exe D:\demo --snapshot shot.png --select all --dialog extract
```

Options: `--theme <id>` (`ps5-dark`, `ps5-light`, `ps4-blue`, `oled`, `ember`, `aurora`),
`--page`, `--tab`, `--select <index|all>`, `--view tiles`, `--dialog extract|rebuild|merge|rename`,
`--size WxH`, `--lookup [--query ID]`, `--run extract|validate [--out DIR]`. Snapshot mode starts
from default preferences and does not save any.

## Project layout

```text
PkgForge.slnx
build.ps1
dist/PkgForge.exe            the published single file
dist/tools/                  the leaked Sony publishing tools (orbis-pub, prospero-pub), copied next to the exe
docs/screens/                screenshots used above
src/
  ProsperoEngine/            ProsperoPkgTool compiled as its own assembly (PS5 fake packages + the container backends)
  Engine/                    LibOrbisPkg compiled as its own assembly
    Patched/                 patched copies of five engine files
    PATCHES.md               what was changed and why
  Core/                      everything that is not user interface (no Windows dependencies)
    PackageInspector.cs      identify and describe PS4 / PS5 packages
    Ps4/Ps4Package.cs        open package, key resolution, entries, file system
    Ps5/CntReader.cs         PS5 metadata container
    Ps5/Ps5FakePackage.cs    opens PS5 fake packages through the PS5 engine
    Ps5/Ps5Container.cs      opens any PS5 container format (ffpkg/ffpfsc/exfat/folder) through the engine backends
    Keys/KeyRing.cs          the bundled key ring and the community key database
    Extract/                 output planning and the extractor
    Build/                   project writer, builder, rebuild, merge, standalone update
    Sdk/SdkTools.cs          locate and run the leaked Sony publishing tools
    Online/                  Sony endpoints, downloader, source allow-list
    Cli/CliApp.cs            the command line
    Library.cs               scan, browse, export, rename, join
    PackageValidator.cs, SfoEditor.cs, NameTemplate.cs
  App/                       the WPF application
    Program.cs               entry: app, command line or installer
    Views/                   main window and dialogs
    Themes/                  themes and control styles
    Infrastructure/          settings, job queue, installer, snapshot
tests/PkgForge.Tests/        end-to-end tests and the demo-package generator
vendor/LibOrbisPkg/          unmodified upstream source (OpenOrbis fork, commit 92a4e7f8)
vendor/ProsperoPkgTool/      unmodified upstream library source (commit 2ab6d45f), MIT
```

How the pieces fit: the app and the command line are both thin layers over `Core`. `Core` talks to
the PS4 engine for PS4 container, file-system and build work, to the PS5 engine to open PS5 fake
packages, and does everything else itself (PS5
containers, output planning, name mapping, project generation, rebuild and merge pipelines,
validation wrapper, online, library tools).

## Licences and notices

- **LibOrbisPkg** (© 2018–2020 Maxton and contributors, OpenOrbis fork) is licensed under the
  **GNU LGPL v3**; its licence text is in `vendor/LibOrbisPkg/LICENSE.txt`. It is compiled into a
  separate assembly from unmodified sources in `vendor/`, except five files replaced by patched
  copies in `src/Engine/Patched/`, each marked as modified and described in
  [src/Engine/PATCHES.md](src/Engine/PATCHES.md). Because the full source and build scripts are
  included, anyone can rebuild PkgForge against a changed version of the library.
- **ProsperoPkgTool** (© 2026 pearlxcore) is licensed under the **MIT licence**; its licence
  text is in `vendor/ProsperoPkgTool/LICENSE`. PkgForge compiles its unmodified library sources
  (upstream commit in `vendor/ProsperoPkgTool/UPSTREAM_COMMIT.txt`) into a separate assembly to
  read PS5 fake packages. Only its console front end is left out. The MIT licence requires its
  copyright notice and licence text to travel with copies, which `vendor/` does.
- **PkgForge's own code** (`src/Core`, `src/App`, `tests`) has no licence file yet. Choose one
  before publishing it; anything compatible with linking an LGPL library works.
- PkgForge's own PS5 metadata reader (`src/Core/Ps5/CntReader.cs`) follows the public format
  notes of the LibProsperoPKG and ProsperoPkgTool projects.
- The online lookups use endpoint and URL schemes documented by long-published open-source
  projects (for example andshrew/PS4-Updates-Python and PS5-Updates-Python).
- PkgForge is not affiliated with or endorsed by Sony Interactive Entertainment. "PlayStation",
  "PS4" and "PS5" are trademarks of their owner. The demo artwork in the screenshots was generated
  for this project; the cover in the Online screenshot is Sony's own catalogue image, fetched live.
- Use it with packages you have the right to use.
