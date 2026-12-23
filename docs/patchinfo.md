# Patch-info authoring reference

This document will guide you through the fields and structure of `patchinfo.json` files. It is not a tutorial on native reverse engineering or IL2CPP internals. See the [README](../README.md) for general usage instructions.

## Files and loading

The canonical definitions are [Shared_Files/patchinfo.json](../Shared_Files/patchinfo.json). Authoring examples are available for [native offsets](../Shared_Files/patchinfo_template/patchinfo_template.json) and [native byte patterns and selectors](../Shared_Files/patchinfo_template/patchinfo_pattern_template.json). Templates contain illustrative method names/settings, not a patch guaranteed to apply to a game.

Both downloads use the same schema:

```json
{
  "versionRanges": [
    {
      "versionRange": "My build range",
      "versionFrom": "10.1.0",
      "versionTo": "11.1.4",
      "cleanLauncherPath": "./clean_launchers/2019.4.16f1/SCPSL.exe",
      "metadataVersion": 24,
      "methods": {
        "patchMethods": [],
        "gameVersionMethod": {
          "name": "GameCore.Version$$.cctor",
          "autoFindOffsets": true
        }
      }
    }
  ]
}
```

An empty `patchMethods` array describes no native edits; the IL2CPP workflow still handles metadata and the launcher. The example above illustrates structure, not useful authentication patches.

Both interfaces use `patchinfo.json` beside the executable by default. Use `--patch-info PATH` or select custom definitions in the GUI. Settings changes reload the definitions. CLI deserialization rejects unknown JSON members. Use `validate` to check feed syntax, selectors, patch syntax and nonempty patch lists for companion use. Use `plan` to resolve a specific game's methods and launcher. Legacy standalone profiles with an empty patch list can still be applied.

The CLI uses Json.NET for manifest loading, report-path discovery and result serialization. Discovery accepts the production parser's comments, trailing commas and case-insensitive member names; execution still rejects unknown schema members. Avoid duplicate properties: discovery conservatively protects every case variant of a recognized input path. If an existing manifest cannot be parsed or inspected, the CLI fails closed without replacing the result file.

## Selecting one patch set

Each `versionRanges` entry is a **complete profile**, including parser/version-reader settings.

Automatic final selection checks these tiers in order:

1. Original `GameAssembly.dll` SHA-256: `gameAssemblySha256`.
2. Exact numeric `version`.
3. Inclusive numeric `versionFrom`–`versionTo` range.
>File Hash > Game Version > Range

A match in a higher tier takes precedence over lower tiers. **Two matches in the same selected tier are an error**; array order does not break ties. The `versionRange` display label does not establish precedence. A hash-only match can select a profile even when no release version can be detected.

| Field | Meaning and constraints |
| --- | --- |
| `versionRange` | Optional display label, default `""`. Used in the GUI and by CLI `--profile`. Give labels unique names. |
| `gameAssemblySha256` | Original `GameAssembly.dll` hash. Exactly 64 hexadecimal characters, compared case-insensitively. |
| `version` | Exact selector with exactly three nonnegative numeric components, such as `13.6.9`. |
| `versionFrom` | Inclusive numeric lower bound, in three-component form. Default `""`. For compatibility, an omitted lower bound with a nonempty `versionRange` means `0.0.0`; prefer explicit bounds. |
| `versionTo` | Inclusive numeric upper bound. Empty or `"Current"` (case-insensitive) means unbounded. A bounded end cannot precede the start. |

Use **one selector kind per profile**: hash, exact version, or range. Hash profiles cannot also supply `version`, `versionFrom` or `versionTo`; exact-version profiles cannot supply range bounds. The display label can coexist with any selector kind. Unbounded `Current` is not evidence that future builds work.

A profile's display string is its nonempty `versionRange`, otherwise its hash prefixed with `SHA-256: `, otherwise its exact `version`, otherwise its range bounds (or `Undefined version range`). CLI `--profile` requires exactly one entry with that exact display string. It is an **initial parser choice, not a forced final patch target**.

### IL2CPP bootstrap and version detection

Before the final game version is known, IL2CPP needs initial metadata parser settings. An original-DLL hash match has priority; an explicit initial profile can supply settings for a custom build. Otherwise the session matches `UnityPlayer.dll`'s product version to the Unity version component in `cleanLauncherPath`. Both suffixed releases such as `2019.3.0b9` and numeric Windows resources such as `2019.3.0.14561972` are recognized. A numeric resource narrows the parser candidates without inventing a release-channel suffix.

Parser settings and game-version readers are resolved separately. Profiles sharing a metadata schema can use different native offsets or automatic offset discovery. The session verifies each distinct reader against the native image and accepts only a version that selects a target with that reader's configuration, preserving hash/exact/range precedence. The final selected target supplies the launcher path. Arbitrary bytes at configured offsets are not sufficient for automatic detection; modern readers must identify instruction-aligned version stores within the named method. Multiple self-consistent native identities are rejected rather than resolved by array order.

When Unity identification is unavailable or matching profiles use different metadata schemas, the original metadata header can identify an unambiguous parser family. Missing or conflicting parser evidence is an error; `--profile` remains an advanced override for custom definitions, not a prerequisite for the bundled builds.

`methods.gameVersionMethod` is optional (`null` by default). A profile selected only by version/range still needs a detectable version; omitting a reader does not make a range automatically match.

| Reader field | Meaning |
| --- | --- |
| `name` | Native ScriptMethod name; default `GameCore.Version$$.cctor`. |
| `autoFindOffsets` | Default `false`. When `true`, searches the supported native version-field layout rather than using the supplied offsets. |
| `hasDemoBuildTypes` | Default `false`, preserving the original build-type enum. Set `true` for the inspected 15.0 layout: native bytes 7/8 mean `PrivateBetaDemo`/`PrivateBetaDemoRC`, and 9/10 mean `Development`/`Nightly`. Controls reading, editing and the GUI choices. |
| `majorOffset`, `minorOffset`, `revisionOffset`, `typeOffset` | Byte offsets relative to the version method for the supported version-byte layout. Default `0`; use values established for the actual build, not template zeros. |

When the default version method is absent, the native reader can use the supported legacy code/metadata release-label analysis. This is not arbitrary string scanning, and detected legacy releases without a type field are read-only in the GUI.

An optional profile-level `buildTypeOverride` sets the native build-type byte during patching, in
both CLI and GUI. Omitted or `null` preserves the existing type. For example, `"buildTypeOverride": 0`
selects **Release**, retaining the major/minor/revision bytes. Values use the selected game's native
enum: 0–8 for the original layout, or 0–10 with `hasDemoBuildTypes: true`. A modern
`gameVersionMethod` with verified instruction-aligned offsets is required. The override is prepared
with the other native writes, rejects overlaps, and appears as an additional entry in CLI `patches`.
Invalid overrides fail before any planned DLL writes are applied. Target selection still uses the
original DLL identity. The supplied 15.0 beta profile preserves the original build type.

## Paths, metadata and launcher settings

| Field | Behavior |
| --- | --- |
| `cleanLauncherPath` | Local clean Unity launcher, default `""`. Required for a complete IL2CPP patch workflow unless overridden with CLI `--clean-launcher`. Use the game's Unity version. |
| `cleanLauncherUrl` | Optional GUI download fallback when the local launcher is missing. Default `null`. CLI never downloads from it. |
| `metadataVersion` | Integer written into the parser's metadata header at byte offset 4. Default `0`, which is a schema default, not a usable value for arbitrary games. |

Il2CppDumper reads metadata and finds native registrations for all IL2CPP profiles.
For metadata version **39**, ModPatch maps method definitions to executable RVAs in on-disk Windows x64 PE images using the fork's code-generation module pointer tables.
It preserves nested type names and resolves overloads by their definition slots.
Older schemas use Il2CppDumper's script output for method lookup and game-version detection.
The version word selects the parser schema. The [November 13 beta qualification](15.0-2026-11-13.md) records the inspected DLL hash.
The stock Unity 6000.4.11f1 fixture checks each definition against linked assemblies, generated C
and linker symbols. [Reproduce the v39 test](../qualification/MetadataV39/README.md).

Both interfaces resolve launcher paths relative to the selected manifest. Explicit CLI paths are relative to the caller's working directory. A replacement launcher must be a separate, nonempty file. Callers supplying one are responsible for matching Unity. Use `--patch-only` to leave an existing launcher in place.

Game destinations, the manifest and launcher input must be distinct. The CLI checks Windows file identities and rejects reports targeting known inputs or recovery data. ModPatch refuses linked destinations. Standalone saves retain verified originals under `.modpatch/originals` and publish `.modpatch/state.json` before replacing files. The DLL is installed last. The journal tracks the original, transaction input and intended output hashes. Unpatch can resume a partial operation if all observed hashes are known.

Loading uses a private parser copy. The GUI and CLI default to writing the selected header during a patch or explicit version edit. The GUI preservation control and CLI `--metadata-mode preserve` keep the runtime file unchanged. GUI unpacking retains its own `GameAssembly.dll.before-unpack-*.bak` copy. Keep this file.

## Native method patches

Entries in `methods.patchMethods` use Il2CppDumper `script.json` names from `ScriptMethod`, for example `CentralAuthManager$$Authentication`.

| Field | Meaning |
| --- | --- |
| `name` | Native method name. Default `""`; supply the actual dumped name. |
| `patchOffset` | Nonnegative byte offset from the method start. Omitted/`null` means zero for an offset patch. Mutually exclusive with `patchPattern`, even if explicitly set to `0`. |
| `patchPattern` | Optional unique, method-scoped byte pattern; see below. |
| `patternOffset` | Signed byte displacement from the pattern match, default `0`. A nonzero value requires `patchPattern`. |
| `patchData` | Nonempty replacement hex data, with optional keywords. Default `""`. |
| `patchSize` | Bytes to overwrite, default `null` (replacement-data length). Must be positive and at least the replacement length; the remainder is filled with `90` (NOP). |
| `nowarning` | Default `false`. Allows a missing method to be skipped; does not make malformed patches or failed pattern matches optional. |
| `patchifnotexists` | Optional native method name. Skip this fallback patch when that method exists. Default `null`; empty has no condition. |

All native writes are planned before the assembly buffer is modified. Empty data, invalid sizes, out-of-file writes and overlapping writes fail preparation. Offset patches are checked against the binary bounds, **not the target method's bounds**; the author must establish a safe method extent. Pattern patches additionally enforce their inferred method bounds. Saving rejects a DLL that changed on disk since loading/the last save. Multi-file IL2CPP saving is not transactional; prepare success does not guarantee every destination was saved.

### Byte patterns

A pattern accepts hex byte pairs, optionally separated by whitespace or hyphens, and full-byte wildcards `??` or a standalone `?` token. Examples: `48 8B ?? ??`, `48-8B-??-??`, `488B????`. Partial-nibble wildcards such as `A?` are invalid. Patterns must be nonempty and contain at least one fixed byte.

```json
{
  "name": "YourType$$YourMethod",
  "patchPattern": "48 8B ?? ??",
  "patternOffset": 0,
  "patchData": "[RET]",
  "patchSize": 2
}
```

The method name must resolve to one native address. The pattern must match **exactly once within that method's inferred native range**. No match or multiple matches fail; there is no global-binary fallback. The entire write after `patternOffset` must remain in that method. A negative `patternOffset` is allowed only if these bounds remain satisfied.

### PatchData keywords

Native `patchData` accepts hexadecimal byte pairs; literal spaces and hyphens are removed before hex decoding. Keywords are case-sensitive:

- `[NOP]` expands to `90`.
- `[RET]` expands to `C3`.
- `[FASM:{assembly code}!]` assembles the enclosed native instructions with optional FASM support. This remains experimental. Supply `fasm_binaries/FASM.exe` in the program directory; missing FASM or assembly failures reject preparation. Ordinary supplied patches do not require authoring assembly code.

These are architecture-specific native machine bytes. Check instruction boundaries, calling conventions, return values and the intended architecture yourself.

### Missing methods and warnings

Required native patches use the same failure policy in GUI and CLI:

| Situation | Behavior |
| --- | --- |
| `patchifnotexists` names an existing method | Skip as `skipped-fallback`. |
| Target method missing with `nowarning: true` | Skip as `skipped-optional`. |
| Required method missing in any patch | Fail preparation before applying any planned writes. |
| Present method but bad/ambiguous pattern, data, size or overlap | Fail regardless of `nowarning`. |

Do not interpret a missing-method warning as successful application of that method's patch. CLI `patches` entries record the applicable outcomes.

## Results and qualification

Result schema 1 includes the tool and definition identity, original and effective build types, on-disk and parser metadata versions, launcher mode, `plannedFiles`, `modifiedFiles`, and machine-readable `error.code` on failure. Each configured outcome has `source: configured` and a zero-based `patchMethodIndex`. A build-type override has a separate source and null index. Only accept a complete report with success and exit code zero. A ModLaunch-managed save uses the launcher's originals and writes a temporary unsuccessful `pending-commit` checkpoint for recovery before replacing files.

Inspection distinguishes `original` (no ModPatch record), `version-edited`, `reverted`, `patched`, `changed` and `recovery-required`. An absent receipt cannot prove stock game files. A player-compatible receipt requires a numeric version, a positive parser version and at least one configured write. Records are capped at 1 MiB. Legacy DLL recovery must reproduce the full base SHA-256. Standalone restoration reports `backup` for a portable backup or `dll-only` when the older installation lacks companion originals.

Before using a custom profile, retain the original DLL hash, game/version evidence, parser settings, unique pattern matches and saved-copy comparison. Verify untouched data as well as intended edits.

### Reading the installed DLL

ModPatch writes a UTF-8 JSON snapshot to the native PE resource in `GameAssembly.dll` with type `RT_RCDATA` (10), name `SCPSL_MODPATCH`, and language ID 0. A .NET 6 or later application can link [ModPatchResourceReader.cs](../SCPSL%20ModPatch/PatchUtils/ModPatchResourceReader.cs) as source. It needs only the runtime libraries and reads the file directly.

```csharp
using var snapshot = SCPSL.ModPatch.Format.ModPatchResourceReader.Read(gameAssemblyPath);
if (snapshot is null) return; // This DLL has no ModPatch resource.
var record = snapshot.RootElement;
if (record.GetProperty("schemaVersion").GetInt32() != 1) return;
string? profile = record.GetProperty("profile").GetString();
```

Schema 1 contains the full input DLL and patch-info hashes (`baseDllSha256`, `patchInfoSha256`), `modPatchVersion`, the selected `profile`, final `gameVersion` and `gameBuildType`, `unityVersion`, and the integer IL2CPP parser `metadataVersion`. Unavailable version fields are JSON null. The baseline is the DLL ModPatch loaded, or the verified original backup when its unpacker retained a hash-linked backup. The metadata version applies to parsing even in metadata-preserve mode.

Each `patches` entry groups the applied `writes` under one `method`. Configured writes contain their zero-based `patchMethodIndex`, resolved `fileOffset`, `beforeHex`, and `afterHex`. Both byte strings cover the full overwritten range, including NOP padding. Version writes contain `source` (`gameVersionEdit` or `buildTypeOverride`) and the same range fields. Earlier schema-1 exports recorded only the index for configured writes. Offsets are absolute on-disk byte positions. Hex strings contain two lowercase digits per byte. The writer checks every applied range after resource insertion and before replacing the DLL. Older schema-1 records can also contain `verified: true`. This snapshot describes the DLL itself. The CLI result also covers the launcher, metadata and optional Unity settings writes.
