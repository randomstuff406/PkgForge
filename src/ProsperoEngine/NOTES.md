# PS5 engine (ProsperoPkgTool)

`ProsperoPkgTool.Engine.csproj` compiles the library sources of
[ProsperoPkgTool](https://github.com/pearlxcore/ProsperoPkgTool) (MIT, © 2026 pearlxcore) from
`vendor/ProsperoPkgTool` into `ProsperoPkgTool.dll`. The upstream commit is recorded in
`vendor/ProsperoPkgTool/UPSTREAM_COMMIT.txt`.

- No file is modified. The console front end (`Program.cs`, `CliApplication.cs`,
  `ConsoleProgress.cs`) is not compiled.
- Its embedded key files (`Keys/*.bin`) and `Resources/right.sprx` are embedded under the same
  resource names the library loads them by.
- Before it was added, the source was checked for network, process, registry and native calls;
  there are none, and its build has no custom targets.
- PkgForge uses it only to open PS5 fake (debug) packages: `ProsperoPackageContent.ReadFileBacked`,
  `ProsperoFileBackedPackage.OpenMount` and `ProsperoPackageReader.Read`, wrapped in
  `src/Core/Ps5/Ps5FakePackage.cs`. The tests also use its package builder to create a test package.

To update it, replace `vendor/ProsperoPkgTool/ProsperoPkgTool` with a newer checkout, update
`UPSTREAM_COMMIT.txt`, and run the tests (the `ps5fake` group exercises the engine end to end).
