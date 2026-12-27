# PkgForge — session handoff

> Context document so a new session can pick up where the last one left off.
> Repo: https://github.com/randomstuff406/PkgForge · local: `D:\PS5\PS5 JB Tools\PKGForge`

## What PkgForge is

A single self-contained `PkgForge.exe` (C# / .NET 10 / WPF) that views, extracts, builds,
rebuilds, merges and looks up PS4 and PS5 `.pkg` packages. Runs as a desktop app, a CLI, and
its own installer. MIT licensed. PS4 engine = LibOrbisPkg (LGPL, vendored). PS5 engine =
ProsperoPkgTool (MIT, vendored).

## Current state (as of this handoff)

- **Build:** `.\build.ps1 -SkipTests` publishes `dist\PkgForge.exe` (~83 MB single file) and
  copies `dist\tools\{orbis-pub,prospero-pub}` next to it. `build.ps1` removes `dist\tools`
  first so re-runs don't nest the folder.
- **Tests:** `tests\PkgForge.Tests` (console program, no framework). **371 checks, 0 failed.**
  Run: `artifacts\bin\PkgForge.Tests\release\PkgForge.Tests.exe <workdir> [--only name]`.
  Set `PKGFORGE_TOOLS=src\App\tools` when running the test exe (tools aren't copied to test output).
- **GitHub:** public repo, `main` branch. Latest commit `bb0638c` (PS5 retail key support).
  Release `v1.0.0` exists with `PkgForge.exe` attached (no tools zip yet).
- **gh CLI:** installed (winget). Auth via a `GH_TOKEN` env var (classic token, account
  `randomstuff406`; the token itself is not stored here — set it per session). The fine-grained
  token could NOT create repos.

## Features already shipped (the original seven)

1. **KeyRing** (`src/Core/Keys/KeyRing.cs`) — bundled leaked Sony keysets + community
   content-ID→passcode/EKPFS DB. Settings UI + tests.
2. **DLC unlockers** — ac_nodata unlock-key packages build + round-trip.
3. **Retail signing** — `SigningMode {Fake,Retail}` through engine/`PackageBuilder`/`Rebuilder`/
   CLI (`--signing retail`)/Settings. Retail key is a hex RSA-2048 in Settings (falls back to fake).
4. **SDK tools / standalone updates** — bundled `orbis-pub-cmd`; `StandaloneUpdateBuilder` +
   `pkgforge update` command + Tools card build standalone PS4 patch packages.
5. **Sources + allow-list** — `SourceRegistry` (Sony/OrbisPatches/ProsperoPatches, tagged
   official/unofficial); other hosts refused; extra hosts + disabled sources in Settings.
6. **Turnstile / paste-link** — app links to community archives; accepts a pasted
   version-XML/manifest/.pkg link.
7. **App UI** — Tools card for standalone updates; Settings sections for keys/sources/SDK/signing.

## PS5 container formats (added this session)

The PS5 engine's `ContainerBackendCatalog` had five formats; only `ps5-pkg` was implemented.
I implemented the other four as `IProsperoContainerBackend`s (inspect/list/extract):

- `ProsperoPfscBackend` — PFSC compressed image (wraps `ProsperoPfscReader`).
- `ProsperoExFatBackend` — raw exFAT image (clean-room exFAT reader).
- `ProsperoFfpkgBackend` — FFPKG/UFS2 image (clean-room UFS2 reader).
- `ProsperoFolderBackend` — unpacked application folder.

Wired into Core: `PackageFormat` gained `Ffpkg/Ffpfsc/ExFat/Folder`; `PackageInspector.Identify`
detects them; new `src/Core/Ps5/Ps5Container.cs` is a uniform front end. Library scan +
`Dialogs.PkgFilter` accept `.pkg/.exfat/.ffpkg/.ffpfsc`. Test: `ps5container` (17 checks).

**Caveat:** exFAT + UFS2 readers are spec-driven, exercised only by synthetic test fixtures.
No real console dump tested yet.

## THE OPEN TASK — GTA VI fpkg

Folder: `D:\PS5\PS5 Game Backups\Grand Theft Auto VI PPSA38500 1.003.001`
= 52 retail data parts (`EP1004-PPSA38500_00-GRANDTHEFTAUTO00_0..51.pkg`, ~208 GB) + 1 `_sc`
metadata part. GTA VI `PPSA38500`, v01.003.001, **required firmware 14.40**, SDK 12.00.

**Goal:** build a PS5 **fpkg** from it that works on **fw 4.xx** (lower the firmware field).

**What's verified:**
- Joining the 52 parts + appending `_sc` → a complete **207.82 GB `FinalizedRetail`** package,
  correct content id. (`pkgforge join <part_0.pkg> --out GTA6-full.pkg`, then append `_sc`.)
- The engine's key ladder is **byte-identical** to LibUltraPkg's and ps5-dump-forge's
  (EKPFS, pfs-image-key, XTS keys all match — verified step by step).
- The **all-zero passcode** derives a valid EKPFS and the superblock ICV validates, but the
  **signed inode table decrypts to garbage** → the all-zero passcode is the *debug/fake* default,
  not this retail package's real passcode. ps5-dump-forge has an explicit `WRONG_PASSCODE` state.
- No known PPSA38500/GTA VI key in the community DB, engine bundled keys, or repo.

**The blocker:** a retail PS5 package's outer PFS is keyed by the **console-provisioned
pfs-image-key** (LibUltraPkg sidecar `pfs_image_key.bin` 32 B + `pfs_image_seed.bin` 16 B), not
the content-id+passcode derivation. The 208 GB of game files stay locked until that key is supplied.

**Key support is now WIRED IN (commit bb0638c):**
- `Settings.Ps5RetailPasscode` (32-char), `Settings.Ps5PfsImageKeyHex` (64-hex),
  `Settings.Ps5PfsImageSeedHex` (32-hex).
- `Ps5FakePackage.RetailEkpfs` (static byte[]) + `TryOpen(..., byte[]? ekpfs)` override.
- Engine `ProsperoPackageContent.ReadFileBacked(..., byte[]? ekpfs)` accepts an EKPFS override;
  `IsCandidate`/`ReadFileBacked` now accept `FinalizedRetail` (guard relaxed).
- Settings UI: two new fields in the KEYS card (`Ps5RetailPasscodeBox`, `Ps5PfsImageKeyBox`).
- `App.ApplySettings()` parses `Ps5PfsImageKeyHex` → `Ps5FakePackage.RetailEkpfs`.

**To finish the GTA VI fpkg (next session):**
1. User dumps the retail key from their **13.60 jailbroken** PS5 (pkg-key dumper homebrew /
   Apollo Save Tool over FTP). They need the **package passcode** OR the **pfs_image_key.bin**.
2. Paste it into Settings → Keys → "PS5 retail passcode" / "PS5 pfs-image-key".
3. Join the 52 parts + `_sc`, open with the key, extract the inner tree, re-sign fake,
   lower `requiredSystemSoftwareVersion` to 4.xx, emit the fpkg. Verify it opens/lists.

**User's console:** firmware **13.60**, jailbroken. (14.42 jb = `BreadJS/elnino` WebKit chain.)
Firmware target is independent of console fw — lowering to 4.xx is a PC-side metadata edit.

## Trusted repos researched (for the key method)

- `BreadJS/elnino` — the 14.42 WebKit jailbreak chain (14.00–14.42).
- `knutwurst/ps5-ultrapack` (123★) — builds PS5 fPKG via **LibUltraPkg** (from SvenGDK's
  LibProsperoPkg / drakmor's fork). Sidecar files: `pfs_image_key.bin`, `pfs_image_seed.bin`,
  `naps_cmac_key.bin`, `pkg_image_key.bin`, `pkg_entry_keys.bin`, `pkg_meta_rsa_key.pem`.
  `--retail-normalize` (default ON) fake-signs retail ELFs + sets retail bit. Tested on retail
  FW 11.60. "Which firmware a package runs on depends on the jailbreak, not on the builder."
- `SvenGDK/LibProsperoPKG` (101★) — the library. EKPFS = `ComputeKeys(cid, passcode, 1, sha3)`.
- `quer3q/ps5-dump-forge` — uses passcode-derived keys; has `WRONG_PASSCODE`/`NATIVE_UNDECODABLE`.
- `manos555555/PS5-Suite` (120★) — FPKG conversion on PC, fw up to 14.42, takes decrypted folder.

## Key file locations

- Engine retail guard: `vendor/ProsperoPkgTool/.../Containers/ProsperoPackageContent.cs`
  (`ReadFileBacked`, ~line 104 guard + ~line 121 ekpfs).
- `src/Core/Ps5/Ps5FakePackage.cs` — `RetailEkpfs`, `TryOpen(..., ekpfs)`, `IsCandidate`.
- `src/Core/Ps5/Ps5Container.cs` — uniform PS5 container front end.
- `src/App/Infrastructure/Settings.cs` — `Ps5RetailPasscode/Ps5PfsImageKeyHex/Ps5PfsImageSeedHex`.
- `src/App/App.xaml.cs` — `ApplySettings()` + `ParseHex`.
- `src/App/Views/MainWindow.xaml(.cs)` — KEYS card retail-key fields + handlers.
- `build.ps1` — publish + tools copy.

## Conventions / gotchas

- Approval prompts disabled; do NOT set `sandbox_permissions`. File policy danger-full-access.
- `dist\PkgForge.exe` gets locked by a running process — `Stop-Process -Name PkgForge` before
  republish.
- Single-file publish does NOT copy the tools folder — `build.ps1` does it manually.
- The engine ships only **public** RSA moduli (encrypt/verify), no retail private key — so retail
  decryption needs the pfs-image-key supplied, not unwrapped.
- Tests exe needs `PKGFORGE_TOOLS` env var pointing at `src\App\tools`.