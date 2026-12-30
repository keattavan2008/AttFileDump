# Changelog - AttFileDump

All notable changes to this project, newest version first.
Entries up to 2026-12-01 were written afterwards from the Git history.

## 2.10.1.0 - 2026-12-30

### Fixed
- `<Element type="...">` always takes precedence. When it repeats entries of `IncludedAttributes` that share
  an alias, they are tried in the order of the element type; before, the order of `IncludedAttributes` was
  used. The same applies to `MEM` entries.
- An attribute listed with its full name in one section and its abbreviated name in another (`Description` and
  `DESC`) now uses the alias of the most specific section.

## 2.10.0.0 - 2026-12-30

### Changed
- XML entries with the same `alias` give one output line: they are tried in order (element type, then
  `MEM`, then `IncludedAttributes`, each in XML order) and the first with a value is written. An entry
  that gives an error or an empty or unset value falls through to the next. Before, every entry was
  written, so `PURP OF SUBE` and `PURP OF SITE` with the alias "General purpose" gave two lines on every
  member of a SUBE.

## 2.9.4.0 - 2026-12-28

### Removed
- The hard-coded attributes `APOS`, `LPOS`, `DTXR`, `MTXX` (branch members and tubes) and `FLNN` (tubes).
  The output now only has the attributes AVEVA returns for the element and the ones listed in the XML. To
  get one of these back, list it in the XML. The full name of a tube is on its `NEW` line; `FLNN` was the
  same name, but without the slash in front of a branch name.

## 2.9.3.0 - 2026-12-28

### Fixed
- Implied tube (`TUBI`) was dropped as a duplicate when it reports the reference of its component. The
  duplicate check used the reference since 2026-06-29; it is no longer used for tubes.
- `APOS` and `LPOS` of branch members are written again, as in the AVEVA form `cdxattdump.pmlfrm`. They were
  missing since 2026-06-15.

### Added
- The log warns when elements are left out as duplicates.

## 2.9.2.0 - 2026-12-28

First version after the Admin team test of 2.7.0.0. Includes the test builds 2.8.0.0 to 2.9.1.0.

### Added
- `AddElementToFile(element, fileName)`: writes an element to a file with its own name, for example the name
  of the matching RVM. Elements with the same file name go into one file.
- `BRAN MEM` in `<Type>` and `<Element type="...">`: all direct members of an owner type.
- `P1BORE`, `P2BORE`, ... as attributes in the XML (p-point bores).
- `SetFullAttributeNames(false)` for the abbreviated attribute names.
- Log summary per run: exported element types, element types left out, values written per XML entry, and
  the reason for each XML entry that is not in the output.
- `HVAC`, `TUBI`, `REST`, `HANG`, `SLCY`, `CTOR`, `DISH`, `SNOU` and `PYRA` in the sample configuration.

### Changed
- Attribute names are written in full by default: `Description` instead of `DESC`.
- Every added element gets its own file, also a zone inside a site that is exported too. The zone stays in
  the site's file as well.
- `SetLogLevel` takes a REAL (double), the number type PML sends.
- An element whose own type is not in `IncludedElements` fails and keeps its previous file.

### Fixed
- Expressions that do not return text, such as `PURP OF SITE`, were missing from the output.
- Elements with the same file name after replacing special characters overwrote each other. They now get
  their reference number in the name.
- A line break inside a value broke the file format; it is now written as a space.
- An unknown skip attribute now always stops the run.
- The sample macro handles errors and always reaches `Finish`.
- Sample configuration: `FLOO` is not a valid type; it is now `FLOOR`.

### Upgrade notes
- Needs `AvevaAddins.Common.dll` 3.2.0.0. Replace both DLLs together, with AVEVA closed.
- Anything that reads `DESC`, `FUNC` or `PURP` from the files must expect the full names.
- Change `FLOO` to `FLOOR` in your own `AttFileDump.config.xml`.

## 2.7.0.0 - 2026-11-30

### Changed
- The status hub token is read from the environment variable `AVEVA_STATUSHUB_TOKEN` of the server.

### Removed
- `SetStatusHubAccessToken` and `ATTFILEDUMP_STATUSHUB_TOKEN`.

## 2.6.0.0 - 2026-11-30

### Added
- Log lines are sent to the status hub for central logs.

### Changed
- New configuration file names; the XML documentation was extended.
- State files are written to `C:\Temp\AVEVA\State` instead of the log folder.

### Removed
- Direct logging to Seq and `SetSeqServerUrl`. Logs reach Seq through the status hub.

## 2.5.0.0 - 2026-11-17

### Added
- Logging and realtime status through the shared library AvevaAddins.Common, with progress per root element.
- Shared settings in the export XML, which PML can override.
- `GenerateSampleXmlTo(path)`. The output folder is created when it is missing.

### Changed
- A failing site no longer stops the export. Files are written as `.tmp` and renamed when complete, so the
  previous file is kept when a site fails.
- Configuration problems stop the run before any file is touched.
- An element below site level exports only that element and its members.
- Debug and Release build for x86 (E3D 3.1 is 32-bit).

## 1.0.0.0 - 2026-01-24 to 2026-07-01

The version number was not changed in this period.

### Added
- First version of the attribute export as a PML.NET class (March).
- Export options, XML configuration, attribute caching and logging with Serilog (March).
- Dynamic skip logic for elements by attribute value (March).
- README, and GitHub workflows for the build, CodeQL and issue summaries (March to June).

### Changed
- Performance and clarity improvements of the export (June).
- Attribute handling, logging and XML elements revised (June, July).
