# Changes to LibOrbisPkg

PkgForge compiles LibOrbisPkg (GNU LGPL v3) from the unmodified sources in `vendor/LibOrbisPkg`
(OpenOrbis fork, commit `92a4e7f8e5914cb06b52ba3ae6b0675da438a051`, 22 August 2026) into its own
assembly, `LibOrbisPkg.dll`. Five files are excluded from that and replaced by patched copies in
`src/Engine/Patched/`. Each copy starts with a header saying it is modified. Nothing under
`vendor/` is edited.

To see a change exactly, compare a patched file with its original, skipping the header:

```powershell
git diff --no-index vendor/LibOrbisPkg/LibOrbisPkg/PFS/PFSCReader.cs src/Engine/Patched/PFSCReader.cs
```

| File | Problem in the original | Change |
|---|---|---|
| `PFS/PFSCReader.cs` | A compressed sector was read with a single `DeflateStream.Read`, which on .NET 6 and later may return fewer bytes than asked. Extracting a package with a compressed image could silently produce corrupt files. | The sector is read to completion; a short sector is zero-filled. |
| `Util/MemoryMapped.cs` | `ChunkedMemoryReader` read the whole remaining count instead of the bytes left in the current chunk, over-reading fragmented files and the end of the image. `StreamReader` assumed one `Read` fills the buffer and was not safe for concurrent use. `StreamWrapper.Read` reported bytes past the end. | Reads exactly the bytes in the chunk; `StreamReader` loops and locks; `StreamWrapper` clamps to the length. |
| `PFS/XtsDecryptReader.cs` | Created new AES objects on every read and two more per 4 KiB sector, and decrypted one 16-byte block per call, which made extraction slow. | Same AES-XTS-128 algorithm and public surface; a sector is decrypted with one hardware-accelerated call, ciphers are pooled per reader so concurrent reads never share one, and runs of sectors are read at once. |
| `PFS/FlatPathTable.cs` | The path hash used culture-sensitive `char.ToUpper`, producing a wrong table under some Windows locales (for example Turkish). | Uses `ToUpperInvariant`. |
| `PKG/PkgBuilder.cs` | Files in `sce_sys` named like entries the builder generates itself (`license.dat`, `playgo-chunk.*`, `psreserved.dat`…) were added a second time, giving duplicate entries. A missing `sce_sys` folder crashed with an unhelpful error. The space reserved for `playgo-chunk.sha` was an estimate that was too small for some package sizes ("Playgo Chunk hash file was not allocated enough space"). | Generated names are never taken from disk; a clear error for a missing `sce_sys`; the reservation is computed as a fixed point of the final package size. |

How each change is covered by the tests in `tests/PkgForge.Tests`:

- `pfsc`: a synthetic PFSC image with compressed, stored and mixed sectors is read whole, at
  unaligned offsets and from 32 threads at once.
- `app`, `rebuild`, `merge`, `dlc`: packages built by the engine's own (unchanged) XTS encryption
  are decrypted by the rewritten reader and compared byte for byte with the sources.
- `playgo`: packages are built across the body-size boundary where the original estimate failed.
- `app`: a package whose `sce_sys` holds generated-name files has exactly one of each entry.

The culture fix is a one-line change checked by reading it; the tests do not switch locale.

Other known upstream issues are handled outside the library rather than by patching it: dates in
projects are parsed as UTC by PkgForge's own builder wrapper, encrypted `sce_sys` entries are
decrypted during extraction, trees above the flat-path-table limit of 98,304 nodes are refused, and
update (patch) projects are refused because the library cannot tie them to a base game.
