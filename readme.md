# AVEVA E3D High-Performance Attribute Exporter (AttFileDump)

A blazing-fast, enterprise-grade .NET (C#) attribute extraction engine for AVEVA E3D. Designed as a direct, high-performance replacement for the default `mattdump` PML macro.

By shifting the heavy lifting—such as database traversal, string manipulation, XML parsing, and disk I/O—from interpreted PML to compiled .NET, and utilizing a highly optimized v2.1 database interop architecture, this utility handles massive enterprise-scale data with ease. It bypasses native PML bottlenecks to deliver exponential speedups (exact performance gains scale dynamically based on database size and your E3D host `architecture, x86 vs. x64`), often reducing multi-hour native extractions down to a matter of minutes while perfectly matching the native AVEVA E3D output format.

## 🚀 Key Features

- **Extreme Performance & Interop Bypass:** Utilizes intelligent attribute caching. In Strict XML mode, the engine entirely bypasses the expensive `element.GetAttributes()` system call, interrogating the database only for specific keys to virtually eliminate .NET/Unmanaged latency.
- **Global Attribute & Expression Inheritance:** Define general attributes (like `NAME`, `DESC`) or complex PML expressions (like `NAME OF SITE`) once in a global configuration block. They automatically cascade to all extracted element types without repetitive manual mapping.
- **Dynamic Tree Pruning (Skip Logic):** Define rules to instantly drop entire hierarchy branches (e.g., skip elements and all their children if `:void` = `True`), with O(1) hash-set lookups to save massive amounts of processing time.
- **XML-Driven Filtering & Aliasing:** Control exactly what is exported for specific element types using an external XML file. Seamlessly rename attributes or override global configuration rules on the fly using the `alias` tag.
- **Smart Regex File Naming:** Automatically sanitizes complex AVEVA names (like `/SITE-PIPING-AREA01`) into safe file names using customizable delimiters. Intelligently handles empty prefixes to ensure clean file names.
- **Multi-File Output:** Automatically split massive database exports into individual text files per root element, or combine them into a single master file.
- **Enterprise Logging & Monitoring:** Uses the shared **AvevaAddins.Common** library, like every other AVEVA add-in: daily rolling log files, optional central Seq logging, and realtime status (progress per site, heartbeat, success/failure) in the AVEVA Status Monitor.
- **Safe Output:** Every file is written as `.tmp` and renamed only when complete. If a site fails, its previous file is kept, the partial output stays in the `.tmp` file, and the other sites are still exported.

## 📋 Prerequisites

- AVEVA E3D Design 3.1 (32-bit). The default Release build targets x86. For a 64-bit AVEVA product use the `Release|X64` configuration.
- `.NET SDK` targeting `.NET Framework 4.8.1`
- The shared library **AvevaAddins.Common** checked out next to this project (`..\AvevaAddins.Common`)

## 📦 Required Assemblies (Dependencies)

**AVEVA Core Libraries** (copied from the E3D 3.1 installation; the project looks in `C:\Temp\E3D3.1\`, override with `/p:AvevaDllDir=...`):
- `Aveva.ApplicationFramework.dll`, `Aveva.ApplicationFramework.Presentation.dll`
- `Aveva.Core.Database.dll`, `Aveva.Core.Database.Filters.dll`, `Aveva.Core.Geometry.dll`, `Aveva.Core.Presentation.dll`
- `PMLNet.dll`, `PMLNetUtilities.dll`

**Shared library and its dependencies** (restored and copied to `bin\Release` by the build):
- `AvevaAddins.Common.dll`
- `Serilog.dll` (assembly 2.0.0.0, Serilog 2.10/2.11) and `Serilog.Sinks.File.dll` (5.0.0.0). E3D 3.1 does not ship Serilog.
- No Seq DLLs: logs go to the status hub, which forwards them to Seq.
- `Newtonsoft.Json.dll` 13 is shipped by E3D 3.1; do not overwrite E3D's copy.

> Serilog 4.x is deliberately **not** used: it needs newer `System.Diagnostics.DiagnosticSource`,
> `System.Threading.Channels` and `System.Memory` versions than E3D 3.1 ships.

## 🛠️ Installation

1. Build with restore (this also builds AvevaAddins.Common):
   ```powershell
   dotnet msbuild AttFileDump.csproj /restore /t:Build /p:Configuration=Release
   ```
2. Copy from `bin\Release` to the add-in folder: `AttFileDump.dll`, `AvevaAddins.Common.dll`, `Serilog.dll`, `Serilog.Sinks.File.dll`, and the three Seq DLLs if Seq is used. Remove any older `Serilog.dll` 4.x from that folder.
3. Import the DLL into your E3D environment using PML: `import 'AttFileDump'`

## 🧩 Application Framework Registration (designAddins.xml)

While the `import 'AttFileDump'` PML command works dynamically, best practice for enterprise deployments is to register the DLL via the AVEVA Application Framework (AAF). This ensures the assembly is loaded into the AppDomain safely at startup.

Create a file named `designAddins.xml` (or `AttFileDump.addin`) and place it in your `%AVEVA_DESIGN_USER%\Addins\` or `%AVEVA_DESIGN_WORK%\Addins\` folder. 

Depending on your target environment, use the appropriate configuration below:

### For AVEVA E3D 2.1 & 3.1 and UE (3.x, 4.x)
The legacy E3D framework uses a straightforward Add-in registration. Since this project is a `[PMLNetCallable]` library and does not implement the `IAddin` UI interface.

#### For E3D 2.1 & 3.1
```xml
<?xml version="1.0" encoding="utf-8"?>
<ArrayOfString xmlns:xsd="http://www.w3.org/2001/XMLSchema" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
  <string>AttFileDump</string>
  <string>AvevaAddins.Common</string>
  <string>Serilog</string>
  <string>Serilog.Sinks.File</string>
</ArrayOfString>
```

#### For UE (3.x, 4.x ..)

```xml
<?xml version="1.0" encoding="utf-8"?>
<ArrayOfString xmlns:xsd="http://www.w3.org/2001/XMLSchema" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
  <string>AttFileDump</string>
</ArrayOfString>
```

## ⚙️ Logging, Seq & Status Hub

Two files, both next to the DLLs in the add-in folder and found automatically:

| File | Contains |
| :--- | :--- |
| `AvevaAddins.Common.config.xml` | Log, state, Seq and status hub settings, shared by all add-ins (Admin Toolkit, AttFileDump, CompoReport) |
| `AttFileDump.config.xml` | The export rules below. `SetXmlConfig(path)` uses another file instead |

```xml
<AvevaAddinsConfig>
  <LogDirectory>C:\Temp\AVEVA\Logs</LogDirectory>      <!-- empty = the output directory -->
  <StateDirectory>C:\Temp\AVEVA\State</StateDirectory>  <!-- empty = C:\Temp\AVEVA\State -->
  <LogLevel>Information</LogLevel>                       <!-- Verbose, Debug, Information, Warning, Error, Fatal -->
  <StatusHub>
    <Url>http://status-hub:5080/api/status</Url>         <!-- empty = hub off -->
  </StatusHub>
</AvevaAddinsConfig>
```

Any of these elements can also be put directly under `<AttDumpConfig>` to override it for
AttFileDump only (older all-in-one XML files keep working that way). The log starts with the files
used and the effective values.

A wrong value never stops the export: an unknown log level falls back to Information, an unusable
log folder falls back to the output folder (then `C:\temp`), and an empty or unreachable hub
only writes a log line.

The hub token is not in any file: the add-in folder is on a shared file server. Each AVEVA server
has its publisher token in the machine environment variable `AVEVA_STATUSHUB_TOKEN` (shared by all
add-ins on that server; see the AvevaAddins.Common README). Without it, the run logs a warning and
continues without the hub.

PML can override each value (the PML value wins over the XML):

| PML method | Overrides |
| :--- | :--- |
| `SetLogLevelName('Debug')` | `LogLevel` |
| `SetLogLevel(REAL)` | `LogLevel`: 0 = Debug, 1 = Information, 2 = Warning, 3 = Error |
| `SetLogDirectory('C:\Logs')` | `LogDirectory` |
| `SetStatusHubUrl(...)` | `StatusHub/Url` |

In the AVEVA Status Monitor, each `ExecuteExtraction()` call is one run of source **AttFileDump**:
one progress step per root element (site), the current site and element count, a heartbeat during
long sites, and Completed or Failed at the end.

## 💻 Usage (PML Interface)

The engine is controlled entirely via PML. The C# logic remains safely encapsulated. Below is a standard PML execution macro:

```pml
import 'AttFileDump'
handle any
  $P CRITICAL ERROR: Failed to load AttFileDump library.
  return
endhandle

  using namespace 'AttFileDump'
  -- 1. Instantiate the Exporter
  !exporter = object AttDump()

  -- optional settings which can be set
  !exporter.SetExportUnsets(false)  $* default set to true if this is not initialised explicitly
  !exporter.SetExportTube(false) $* default set to true if this is not initialised explicitly

  -- 2. Define Target Elements
  !exporter.SetUseElements(true)
  !exporter.AddElementToExport('/SITE-PIPING-AREA01')
  !exporter.AddElementToExport('/SITE-EQUIP-AREA01')

  -- Use this instead of AddElementToExport for an element that needs another file name, e.g. the
  -- name of the matching RVM. Writes OW4-PIPING.txt (no prefix added). Elements with the same file
  -- name go into one file.
  -- !exporter.AddElementToFile('/SITE-PIPING-AREA01', 'OW4-PIPING')

  -- Alternative to 2.
  -- using the CE
  -- !exporter.SetUseCe(true) $* this is used to extract current element only
  -- export attributes from the drawlist at the moment not available.

  -- 3. Dynamic Tree Pruning (Skip Logic)
  -- Skips any element (and its children) where :void is True or 1
  !exporter.SetSkipAttribute(':void')
  !exporter.AddSkipValue('True')
  !exporter.AddSkipValue('1')

  -- 4. Output Naming and Location
  !exporter.SetOutputDirectory('C:\temp\E3D_Exports')
  !exporter.SetFilePrefix('Project_XYZ') -- Leave blank ('') to omit prefix
  !exporter.SetNameDelimiter('_')
  !exporter.SetSingleFileOutput(false) -- Generates one file per Site

  -- 5. XML Configuration: AttFileDump.config.xml next to AttFileDump.dll is used automatically.
  --    Only for another file (without any file, everything is exported):
  -- !exporter.SetXmlConfig('C:\temp\E3D_Exports\ExportConfig.xml')

  -- TRUE = High-Speed Bypass. Elements NOT in the XML are skipped.
  -- FALSE = Elements NOT in the XML dump ALL their default attributes.
  !exporter.SetStrictXmlMode(false)

  -- Attribute names as in ATTLIST (Description, Function, Purpose). false = DESC, FUNC, PURP
  !exporter.SetFullAttributeNames(true) $* default

  -- 6. Logging (optional; overrides LogLevel in the XML, default Information)
  !exporter.SetLogLevelName('Warning')

  -- 7. Execute Extraction
  --    The handle must directly follow the call: it only sees errors of the line before it.
  $P Starting high-speed attribute extraction...
  !exporter.ExecuteExtraction()
  handle any
    $P Extraction encountered an error: $!!error.text
  elsehandle none
    $P Extraction completed successfully. Check the log for details.
  endhandle

  -- Optional: write a sample XML file to start from (not needed for an export)
  -- !exporter.GenerateSampleXml()                          $* writes C:\temp\AttFileDump.config.xml (+ AvevaAddins.Common.config.xml if missing)
  -- !exporter.GenerateSampleXmlTo('C:\temp\E3D_Exports')   $* folder or .xml file name; created if missing
```

### What is exported, and what happens on errors

- **Root elements:** `SetUseCe(true)` exports the current element and its members (or every site
  when the CE is WORLD). `AddElementToExport(...)` exports each named element (site, zone,
  pipe, ...) and its members to its own file. When a site and one of its zones are both added, the
  zone gets its own file and is also in the site's file. Only when both go to the same file is the
  zone not written a second time.
  A name that does not exist is logged and fails the run, after the other elements are exported.
- **Element types:** with `IncludedElements` in the XML, only the listed types are exported. An
  element of any other type is left out **with everything below it**, so list the owners too (`HVAC`
  for ducts). The log ends with one warning that counts the types left out. A root element whose own
  type is not listed fails, and its previous file is kept.
- **Element types with `MEM`:** `BRAN MEM` means every direct member of a `BRAN`, whatever its type.
  It works in `<Type>BRAN MEM</Type>` (what to export) and in `<Element type="BRAN MEM">` (attributes
  for those members). The owner itself must be listed too: `BRAN MEM` does not include `BRAN`. When
  rules overlap, the element type wins, then `MEM`, then `IncludedAttributes`.
- **Assigned file names:** `AddElementToFile` replaces the element name as file name; other elements
  keep their own name. With `SetSingleFileOutput(true)` it is ignored: everything goes into one file. If one
  element in a shared file fails, the whole previous file is kept.
- **`Attribute` or `Expression`:** use `<Attribute>` for a single attribute of the element itself and
  `<Expression>` for anything else, such as `PURP OF SITE`. Under `IncludedAttributes` an entry applies to all
  element types; under `<Element type="EQUI">` only to `EQUI`.
- **Same alias = one line, first value wins:** entries with the same `alias` give one output line.
  They are tried in order (the element type first, then `MEM`, then `IncludedAttributes`, each in XML
  order) and the first that has a value is written; the others are skipped for that element. An entry
  fails when it gives an error (`PURP OF SUBE` on an element with no SUBE above it) or an empty or unset
  value; then the next is tried. Example: one "General purpose" line, from the SUBE at any depth, else
  from the SITE:

  ```xml
  <IncludedAttributes>
    <Expression alias="General purpose">PURP OF SUBE</Expression>
    <Expression alias="General purpose">PURP OF SITE</Expression>
  </IncludedAttributes>
  ```
- **P-point bores:** `<Attribute>P1BORE</Attribute>` (P2BORE, P3BORE, ...) writes the bore of that
  p-point. Put them under `<Element type="BRAN MEM">`, so they are only read for branch members.
- **Line breaks** inside a value are written as a space, so every attribute stays on one line.
- **Attributes from the XML:** the log ends with the number of values written per entry, and a
  warning with the reason for each entry that is not in the output.
- **Files:** each file is written as `<name>.txt.tmp` and renamed to `<name>.txt` when complete.
  When several elements would get the same file name (`/A/B` and `/A:B`), each gets its reference
  number added, e.g. `A_B_123_456.txt`, and the log has a warning. An older `A_B.txt` is not deleted.
- **A failing site** is logged and the export continues with the next site. That site's previous
  file is kept and its partial output stays in the `.tmp` file. At the end, `ExecuteExtraction()`
  raises an error listing the failed sites, so the PML `handle` block sees it.
- **Configuration problems** stop the run before any file is touched: a `SetXmlConfig` file that
  does not exist, a configuration file that cannot be read, or an invalid skip attribute. Invalid entries inside the XML
  (unknown element type or attribute) are skipped with a warning.
- The output folder is created when it does not exist.

## ⚙️ XML Configuration Guide

You can filter exactly what data is exported, and even rename attributes on the fly, using a simple XML configuration file.

Tip: You can generate a sample XML file dynamically by calling `!exporter.GenerateSampleXml()` from PML.

Example `ExportConfig.xml`:

## XML

```
<?xml version="1.0" encoding="utf-8"?>
<AttDumpConfig>
  <Element type="SITE">
    <Attribute alias="Site Name">NAME</Attribute>
    <Attribute>DESC</Attribute>
    <Attribute>PURP</Attribute>
  </Element>
  <Element type="PIPE">
    <Attribute>NAME</Attribute>
    <Attribute>BORE</Attribute>
    <Attribute alias="Specification">PSPE</Attribute>
  </Element>
  <Element type="EQUIPMENT">
    <Attribute>NAME</Attribute>
    <Attribute>DESC</Attribute>
    <Expression alias="Site Name">NAME OF SITE</Expression>
    <Expression alias="Site Purpose">PURP OF SITE</Expression>
  </Element>
</AttDumpConfig>
```

## Strict Mode vs. Non-Strict Mode

The behavior of the XML filter is heavily optimized and controlled by `SetStrictXmlMode(bool)`:

* **Strict Mode (true):** Maximum Performance. If an element type `(e.g., VALV)` is not listed in the XML, its attributes are completely ignored. The engine bypasses the AVEVA attribute dictionary entirely and only fetches the exact keys defined in the XML.

* **Non-Strict Mode (false):** Data Discovery. If an element type is not listed in the XML, the engine defaults to exporting all of its valid system attributes. If an element is listed in the XML, the engine exports all system attributes, applies your custom aliases, and explicitly injects any custom UDAs you defined in the XML.

## 📝 Logging

Logs are written by the shared AvevaAddins.Common logger to `LogDirectory` (default: the output
directory) as `<PROJECT>_AttFileDump_YYYYMMDD.log`, in the same line format as the other add-ins,
and, Information and up, to the status hub, which forwards them to Seq. The logger no longer replaces Serilog's global `Log.Logger`,
so it cannot interfere with other components in the E3D process.

The log records:

- Execution start/end times, total duration, files written, element count and failed sites.

- Each site exported, its destination file and element count.

- Tree pruning events (available in Debug level to reduce disk I/O).

- Warnings for configuration entries that could not be resolved, and errors per failed site.

---
