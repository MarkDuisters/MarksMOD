# Bakery updater support on Linux (`ExtractZIP`)

Status: implemented in managed code. Not yet exercised in a Unity GUI editor session.

Bakery's updater (`Bakery > Utilities > Check for patches`) downloads
`bakery-csharp.zip`, `bakery-compiled.zip` and `bakery-rtpreview-csharp.zip`, unzips them into
`BakeryPatchCache`, and on the next editor start merges that cache over `Assets/Bakery` and
`Assets/Editor/x64/Bakery`. The only native part upstream is `ExtractZIP`, an export of the
closed-source `frender.dll`.

## What ships now

Two managed files in `MarksMOD/Core/`, plus patch rules:

| File | Role |
|---|---|
| `Core/BakeryZip.cs` | Managed `ExtractZIP`: same parameters, same return contract, `System.IO.Compression` instead of miniz. |
| `Core/BakeryUpdateHost.cs` | Takes over the apply step: stages the cache, patches it, verifies, stops the Wine host, merges with rollback, updates version markers. |
| `Editor/BakeryLinuxPatcher.cs` | Registers `BakeryUpdateHost.StagePatcher` from `[InitializeOnLoadMethod]` and exposes `PatchStagedTree`. |
| `Editor/BakeryLinuxPatchRules.cs` | Rewrites `ExtractZIP(` to `BakeryZip.Extract(` and inserts the `BakeryUpdateHost.TryApply(...)` takeover at the top of `ftUpdater.PatchAsk`. |

`MarksMOD/Core/BakeryProcess.cs` keeps the old `ExtractZIP` P/Invoke so installs patched by older
MarksMOD versions still compile. The glue export is unchanged and now unused.

## Flow

1. `ftUpdater` downloads and extracts as upstream does. `BakeryZip.Extract` fills
   `BakeryPatchCache/Runtime` and `/Editor`.
2. On the next editor start, `ftUpdater.PatchAsk` runs `BakeryUpdateHost.TryApply(...)` before the
   upstream merge code. The early return makes the upstream `Copy()` calls dead code on Linux.
3. The host asks the same "Apply patch?" question, then runs the patcher over the staged editor
   tree (`BakeryPatchCache/Editor/...`), locating the scripts directory by searching for
   `ftRenderLightmap.cs`. The staged tree mirrors `Assets/Bakery` and
   `Assets/Editor/x64/Bakery`, so the rules apply exactly as they do to the project.
4. If any rule no longer matches upstream code, the update is refused: the cache is renamed to
   `BakeryPatchCache.failed`, a dialog lists the failing rules and points at that folder, and
   nothing in the project is modified. This is the normal failure mode after a Bakery release that
   changes the patched files: it needs a matching MarksMOD release. Keeping the folder means the
   downloaded files can be inspected without re-downloading.
5. Otherwise the Wine host is stopped (it holds `frender.dll` mapped, and `bakery-compiled.zip`
   replaces that file), then the staged tree is merged over the project. Existing files are backed
   up into `BakeryPatchCache/merge-backup` and restored if a copy fails.
6. The pristine files captured while staging are promoted into `Native/backup~` (replacing older
   backups for the same targets), so a later `Restore Bakery` restores the version that was
   installed, not the previous one.
7. Version markers (`*-dver.txt` → `*-cver.txt`), cache removal, `AssetDatabase.Refresh` and a
   confirmation dialog follow. `MarksMOD/` is never overwritten by an update.

`bakery-compiled.zip` is merged on purpose: it refreshes `frender.dll`, the OptiX payload and the
shader blobs that the Wine host loads by name. That is how the GPU side stays current.

## `BakeryZip` contract

`int Extract(string zipFilename, int skipInnerFolders, string onlyFolder, string outPath)`

| return | meaning |
|---|---|
| 0 | everything extracted |
| 1 | zip unreadable or not a zip |
| 2 | zip has no entries |
| 3 | an entry failed to inflate |
| 4 | an output file could not be created |

Semantics match upstream: directory entries are skipped, `skipInnerFolders` leading `/` components
are dropped, `onlyFolder` must match the next component exactly and is removed from the destination,
the destination is `outPath + "/" + remainder`, parent directories are created before writing, and
existing files are overwritten.

Deliberate differences from the DLL:

- Upstream returns `1000 + mz_zip_get_last_error()` when miniz fails to init; the managed version
  returns `1`. Nothing keys on that value.
- Entries containing `..` or absolute paths are skipped instead of written (zip slip). No Bakery
  zip contains them.
- Backslashes in entry names are normalised to `/`.
- Skipping more components than the name has skips the entry instead of writing into `outPath`.

## Patch rules and upgrades

The asmdef rule is structural: it inserts `"MarksMOD.Core"` (or `"GUID:<MarksMOD.Core guid>"` when
the file already uses GUID references) into the `references` array instead of anchoring on a
neighbouring entry such as `"BakeryAPV"`, which upstream changes between releases. Bakery also ships
`BakeryEditorAssembly_asmdef.txt` and copies it over the asmdef from `ftDefine` on editor load;
`BakeryLinuxPatcher.NormalizeAsmdefTemplate` performs that copy during patching so Unity compiles the
final asmdef (with our reference) on the first reload, and the template cannot overwrite the patch
afterwards.

`NormalizeLegacyFixPosPtx` handles Bakery's `fixPos3DLegacy.ptx` casing. Upstream 1.986 ships the
file as `fixPos3Dlegacy.ptx` while its own `ftraceRTX9.exe` still opens `fixPos3DLegacy.ptx`; on a
case-sensitive filesystem that leaves both files and Unity warns. Versions from 1.985 onward are
canonicalised to the capital-L name, earlier versions to the lowercase name, the newer copy wins if
both exist, and the sidecar `.meta` is moved or removed along with it. Runs on both the staged tree
and the installed scripts.

Bakery's own updater window keeps its title. The dialogs shown by the host use `Bakery / MarksMOD`,
matching the rest of the mod's UI.

`PatchVersion` is now 20, and `PatchUpdater` first migrates a v18 install
(`BakeryProcess.ExtractZIP` → `BakeryZip.Extract`) before falling back to the pristine
`ExtractZIP(` anchor. `IsFilePatched` for `ftUpdater.cs` requires both `BakeryZip.Extract` and
`BakeryUpdateHost.TryApply`, so an older patched install is re-patched on the next wizard run.

Verified offline: applying the current rules to
`MarksMOD/Native/backup~/ftUpdater.cs.*.bak` and to a v18-patched `ftUpdater.cs` produces
byte-identical output (4 extraction calls rewritten, 1 takeover line inserted).

## Verification state

- `BakeryZip` was exercised standalone against synthetic zips: nested trees, runtime and editor
  layouts, unfiltered extraction, unwritable destinations, missing file, non-zip input, empty zip,
  filter miss, over-skip, traversal entries, existing-file overwrite. All cases pass.
- `BakeryLinuxPatcher`, `BakeryLinuxPatchRules`, `BakeryUpdateHost`, `BakeryZip` and
  `BakeryProcess` compile against the Unity API surface (stubbed build).
- Not yet run: an interactive Unity session with a real Bakery zip, the full apply/restart cycle,
  and a bake after the update. Until that passes, do not advertise in-editor updates as supported.

## Manual test checklist

1. Install MarksMOD on a Linux project, press PATCH!, bake once.
2. `Bakery > Utilities > Check for patches`, enter an invoice, let it download.
3. Restart Unity. The "Apply patch?" dialog appears, then "Bakery patch applied".
4. Confirm `BakeryPatchCache` is gone, `*-cver.txt` matches `*-dver.txt`, and `ftUpdater.cs` still
   contains `BakeryZip.Extract`.
5. Bake again and compare with the pre-update bake.
6. Negative test: drop a zip whose `ftRenderLightmap.cs` no longer matches the rules into the cache
   flow and confirm the update is refused with the current Bakery files untouched.
