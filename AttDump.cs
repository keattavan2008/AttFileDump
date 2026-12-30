using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Xml.Linq;
using Aveva.Core.PMLNet;
using Aveva.Core.Database;
using Aveva.Core.Database.Filters;
using AvevaAddins.Configuration;
using AvevaAddins.Logging;
using AvevaAddins.Realtime;

namespace AttFileDump
{
    [PMLNetCallable]
    public class AttDump
    {
        private const string Delimiter = ":=";
        private const string Separator = "&end&";

        // Logging and status (shared AvevaAddins.Common library)
        private const string AddinName = "AttFileDump";
        private const string DefaultSampleDirectory = @"C:\temp";
        private const string SampleFileName = "AttFileDump.config.xml";
        private const int ElementProgressInterval = 10000;

        /// <summary>Forwards to the logger of the running extraction (dropped between runs).</summary>
        private static readonly AddinLogRelay Log = new AddinLogRelay();

        /// <summary>State file + realtime status hub; one run per ExecuteExtraction call.</summary>
        private static readonly RunStatusReporter Status = new RunStatusReporter(new RunStatusReporterOptions
        {
            Source = AddinName,
            // Add-in version from this assembly; the host application (E3D 3.1, UE, ...) is
            // detected by the shared library from the running executable.
            SourceVersion = HostApplicationInfo.GetAssemblyVersion(typeof(AttDump).Assembly),
            Log = Log,
            ClearOnProcessExit = true
        });

        // HashSet for maximum loop performance
        private static readonly HashSet<string> IgnoreValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "unset", "=0/0" };

        private static readonly char[] LineBreaks = { '\r', '\n' };

        // Statically cache indent strings to prevent thousands of memory allocations
        private static readonly string[] Indents = Enumerable.Range(0, 50).Select(i => new string(' ', i)).ToArray();

        // Core Parameters
        private bool _useCe = true;
        private bool _useElements;
        private bool _useDrawList; // Reserved for future extension
        private bool _exportUnsets = true;
        private bool _exportTube = true;

        // Naming & Directory Parameters
        private string _outputDirectory = @"C:\temp";
        private string _filePrefix = "";
        private string _nameDelimiter = "_";
        private bool _singleFileOutput;
        private bool _fullAttributeNames = true;
        // Element name -> output file name, for elements added with AddElementToFile
        private readonly Dictionary<string, string> _elementFileNames = new Dictionary<string, string>();

        // XML Configuration Parameters
        private string _xmlConfigPath = "";      // set from PML; empty = AttFileDump.config.xml next to the DLL
        private string _resolvedConfigPath = ""; // file actually used by the current run (empty = none)
        private bool _strictXmlMode;
        // Rules per element type, and per owner type for "BRAN MEM". A null alias = the attribute's own name.
        private Dictionary<DbElementType, Dictionary<string, string>> _xmlFilter;
        private readonly Dictionary<DbElementType, Dictionary<string, string>> _memberFilter = new Dictionary<DbElementType, Dictionary<string, string>>();
        private readonly HashSet<DbElementType> _includedElements = new HashSet<DbElementType>();
        private readonly HashSet<DbElementType> _includedMembersOf = new HashSet<DbElementType>();
        // What happened to each attribute and expression from the XML
        private readonly Dictionary<string, XmlEntryStats> _xmlEntries = new Dictionary<string, XmlEntryStats>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<DbAttribute> _excludedAttributes = new HashSet<DbAttribute>();
        private readonly Dictionary<string, string> _globalAttributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private readonly HashSet<string> _elementNames = new HashSet<string>();

        // Elements left out because their type is not in IncludedElements (their members are left out too)
        private readonly Dictionary<DbElementType, int> _prunedTypes = new Dictionary<DbElementType, int>();

        // Caching structures
        // Key: element type + owner type (null unless there are rules for the owner's members)
        private readonly Dictionary<(DbElementType, DbElementType), TypeExportProfile> _attributeCache =
            new Dictionary<(DbElementType, DbElementType), TypeExportProfile>();
        private readonly Dictionary<DbElementType, int> _exportedTypes = new Dictionary<DbElementType, int>();
        private int _duplicates; // elements left out because their reference was already exported

        // Shared settings set from PML. Null = not set: the XML value (or the default) is used.
        private string _logDirectoryOverride;
        private string _logLevelOverride;
        private string _statusHubUrlOverride;

        // Current run (for progress reporting from inside the hierarchy walk)
        private string _projectCode = "UNKNOWN";
        private string _currentRootName = "";
        private int _currentRootStartCount;

        private readonly struct ExportItem
        {
            public readonly DbAttribute DbAttr;
            public readonly DbExpression DbExpr;
            public readonly string ExportName;
            public bool IsExpression => DbExpr != null;
            /// <summary>P-point number, for PPBORE only.</summary>
            public readonly DbQualifier Point;
            /// <summary>Null for an attribute that does not come from the XML.</summary>
            public readonly XmlEntryStats Stats;
            public ExportItem(DbAttribute attr, string exportName, XmlEntryStats stats, DbQualifier point = null) { DbAttr = attr; DbExpr = null; ExportName = exportName; Stats = stats; Point = point; }
            public ExportItem(DbExpression expr, string exportName, XmlEntryStats stats) { DbAttr = null; DbExpr = expr; ExportName = exportName; Stats = stats; Point = null; }
        }

        private class XmlEntryStats
        {
            public int Written;
            public int Failed;
            public string Reason; // first problem
        }

        /// <summary>One output file with the root elements written to it.</summary>
        private class OutputFile
        {
            public string Name;
            public readonly List<DbElement> Roots = new List<DbElement>();
        }

        private class TypeExportProfile
        {
            /// <summary>
            /// One entry per output line. XML entries with the same alias share a line: they are tried in
            /// order (most specific first) and the first with a value is written.
            /// </summary>
            public readonly List<ExportItem[]> Lines = new List<ExportItem[]>();
            public int MaxNameLength;
        }

        // Dynamic Skip Logic
        private string _skipAttributeName = "";
        private HashSet<string> _skipValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        [PMLNetCallable()]
        public AttDump() { }

        [PMLNetCallable()]
        public void Assign(AttDump that)
        {
            _useCe = that._useCe;
            _useElements = that._useElements;
            _useDrawList = that._useDrawList;
            _exportUnsets = that._exportUnsets;
            _exportTube = that._exportTube;
            _outputDirectory = that._outputDirectory;
            _filePrefix = that._filePrefix;
            _nameDelimiter = that._nameDelimiter;
            _singleFileOutput = that._singleFileOutput;
            _fullAttributeNames = that._fullAttributeNames;
            _xmlConfigPath = that._xmlConfigPath;
            _strictXmlMode = that._strictXmlMode;
            _skipAttributeName = that._skipAttributeName;

            _skipValues = new HashSet<string>(that._skipValues, StringComparer.OrdinalIgnoreCase);

            _elementNames.Clear();
            foreach (string name in that._elementNames) _elementNames.Add(name);
            _elementFileNames.Clear();
            foreach (KeyValuePair<string, string> pair in that._elementFileNames) _elementFileNames[pair.Key] = pair.Value;

            // Log level and the shared logging / status settings
            _logDirectoryOverride = that._logDirectoryOverride;
            _logLevelOverride = that._logLevelOverride;
            _statusHubUrlOverride = that._statusHubUrlOverride;
        }

        #region PML Configuration Methods

        [PMLNetCallable()] public void SetUseCe(bool use) { _useCe = use; if (use) { _useElements = false; _useDrawList = false; } }
        [PMLNetCallable()] public void SetUseElements(bool use) { _useElements = use; if (use) { _useCe = false; _useDrawList = false; } }
        [PMLNetCallable()] public void SetExportUnsets(bool export) { _exportUnsets = export; }
        [PMLNetCallable()] public void SetExportTube(bool export) { _exportTube = export; }
        [PMLNetCallable()] public void AddElementToExport(string elementName) { if (!string.IsNullOrEmpty(elementName)) _elementNames.Add(elementName); }
        [PMLNetCallable()] public void ClearElements() { _elementNames.Clear(); _elementFileNames.Clear(); }

        /// <summary>
        /// Exports the element to a file with this name instead of the element name, e.g. OW4-PIPING writes
        /// OW4-PIPING.txt. No prefix is added. A folder, .rvm or .txt in the name is ignored, so the name of
        /// an .rvm file can be passed as it is. Elements with the same file name go into one file.
        /// Not used with SetSingleFileOutput(true).
        /// </summary>
        [PMLNetCallable()]
        public void AddElementToFile(string elementName, string fileName)
        {
            if (string.IsNullOrEmpty(elementName)) return;
            _elementNames.Add(elementName);
            if (string.IsNullOrWhiteSpace(fileName)) _elementFileNames.Remove(elementName);
            else _elementFileNames[elementName] = fileName;
        }

        /// <summary>True (default) = full names as in the PML ATTLIST (Description); false = abbreviated (DESC).</summary>
        [PMLNetCallable()] public void SetFullAttributeNames(bool full) { _fullAttributeNames = full; }

        [PMLNetCallable()] public void SetOutputDirectory(string dir) { _outputDirectory = dir; }
        [PMLNetCallable()] public void SetFilePrefix(string prefix) { _filePrefix = prefix; }
        [PMLNetCallable()] public void SetNameDelimiter(string delimiter) { _nameDelimiter = string.IsNullOrEmpty(delimiter) ? "_" : delimiter; }
        [PMLNetCallable()] public void SetSingleFileOutput(bool isSingle) { _singleFileOutput = isSingle; }

        /// <summary>
        /// Export configuration to use instead of AttFileDump.config.xml next to AttFileDump.dll.
        /// Empty = that default file (and when it does not exist, everything is exported).
        /// </summary>
        [PMLNetCallable()] public void SetXmlConfig(string xmlPath) { _xmlConfigPath = xmlPath; }
        [PMLNetCallable()] public void SetStrictXmlMode(bool strict) { _strictXmlMode = strict; }
        [PMLNetCallable()] public void SetSkipAttribute(string attributeName) { _skipAttributeName = attributeName; }
        [PMLNetCallable()] public void AddSkipValue(string triggerValue) { if (!string.IsNullOrEmpty(triggerValue)) _skipValues.Add(triggerValue); }

        /// <summary>
        /// 0 = Debug, 1 = Information, 2 = Warning, 3 = Error. Overrides LogLevel from the XML.
        /// The argument is a double because PML passes a REAL as a double.
        /// </summary>
        [PMLNetCallable()]
        public void SetLogLevel(double level)
        {
            switch (Math.Round(level))
            {
                case 0: _logLevelOverride = "Debug"; break;
                case 1: _logLevelOverride = "Information"; break;
                case 2: _logLevelOverride = "Warning"; break;
                case 3: _logLevelOverride = "Error"; break;
                default: _logLevelOverride = "Information"; break;
            }
        }

        /// <summary>Verbose, Debug, Information, Warning, Error or Fatal (same names as the XML LogLevel).</summary>
        [PMLNetCallable()] public void SetLogLevelName(string level) { _logLevelOverride = level; }

        /// <summary>Overrides LogDirectory from the XML. Default: the output directory.</summary>
        [PMLNetCallable()] public void SetLogDirectory(string dir) { _logDirectoryOverride = dir; }

        /// <summary>Overrides StatusHub/Url from the XML; an empty value switches the hub off.</summary>
        [PMLNetCallable()] public void SetStatusHubUrl(string url) { _statusHubUrlOverride = url; }

        #endregion

        /// <summary>
        /// Writes C:\temp\AttFileDump.config.xml, and C:\temp\AvevaAddins.Common.config.xml when that
        /// file does not exist yet.
        /// </summary>
        [PMLNetCallable()]
        public void GenerateSampleXml()
        {
            GenerateSampleXmlTo("");
        }

        /// <summary>
        /// Writes the sample configuration. The path can be a folder (AttFileDump.config.xml is
        /// written in it) or an .xml file name; empty uses C:\temp. Missing folders are created. The
        /// shared AvevaAddins.Common.config.xml is written to the same folder unless it already exists there.
        /// </summary>
        [PMLNetCallable()]
        public void GenerateSampleXmlTo(string path)
        {
            string samplePath = AddinConfigFiles.GetSamplePath(path, DefaultSampleDirectory, SampleFileName);

            string xmlContent = @"<?xml version=""1.0"" encoding=""utf-8""?>
<!--
  AttFileDump export configuration.
  File: AttFileDump.config.xml next to AttFileDump.dll (found automatically; SetXmlConfig overrides).
  Log, state, Seq and status hub settings are in AvevaAddins.Common.config.xml in the same folder.
  To change one of them for this add-in only, add the element here, e.g. <LogLevel>Debug</LogLevel>.
-->
<AttDumpConfig>
  <IncludedElements>
    <Type>SITE</Type>
    <Type>ZONE</Type>
    <Type>PIPE</Type>
    <Type>EQUI</Type>
    <Type>STRU</Type>
    <Type>REST</Type>
    <Type>HANG</Type>
    <Type>HVAC</Type>
    <Type>BRAN</Type>
    <Type>TUBI</Type>
    <Type>ATTA</Type>
    <Type>BEND</Type>
    <Type>BRCO</Type>
    <Type>CAP</Type>
    <Type>CLOS</Type>
    <Type>COUP</Type>
    <Type>CROS</Type>
    <Type>DUCT</Type>
    <Type>ELBO</Type>
    <Type>FBLI</Type>
    <Type>FILT</Type>
    <Type>FLAN</Type>
    <Type>FTUB</Type>
    <Type>GASK</Type>
    <Type>INST</Type>
    <Type>LJSE</Type>
    <Type>OLET</Type>
    <Type>PCOM</Type>
    <Type>REDU</Type>
    <Type>SHU</Type>
    <Type>STIF</Type>
    <Type>TEE</Type>
    <Type>TRAP</Type>
    <Type>UNIO</Type>
    <Type>VALV</Type>
    <Type>VENT</Type>
    <Type>VFWA</Type>
    <Type>VTWA</Type>
    <Type>WELD</Type>
    <Type>ELCONN</Type>
    <Type>NOZZ</Type>
    <Type>PTRA</Type>
    <Type>SUBE</Type>
    <Type>FRMW</Type>
    <Type>SBFR</Type>
    <Type>FLOOR</Type>
    <Type>FITT</Type>
    <Type>GWALL</Type>
    <Type>SCTN</Type>
    <Type>GENSEC</Type>
    <Type>PANE</Type>
    <Type>STWALL</Type>
    <Type>WALL</Type>
    <Type>TMPL</Type>
    <Type>EXTR</Type>
    <Type>BOX</Type>
    <Type>CONE</Type>
    <Type>RTOR</Type>
    <Type>REVO</Type>
    <Type>CYLI</Type>
    <Type>SLCY</Type>
    <Type>CTOR</Type>
    <Type>DISH</Type>
    <Type>SNOU</Type>
    <Type>PYRA</Type>
    <Type>SUBS</Type>
    <!-- ""BRAN MEM"" = every member of a branch, whatever its type:
    <Type>BRAN MEM</Type>
    -->
  </IncludedElements>

  <ExcludedAttributes>
    <Attribute>UWMTXT</Attribute>
    <Attribute>DSCO</Attribute>
    <Attribute>PTSP</Attribute>
    <Attribute>INSC</Attribute>
    <Attribute>SKEY</Attribute>
    <Attribute>STLR</Attribute>
    <Attribute>ORRF</Attribute>
    <Attribute>STMF</Attribute>
    <Attribute>INVF</Attribute>
    <Attribute>UUIDIA</Attribute>
    <Attribute>PROPST</Attribute>
    <Attribute>SPRE</Attribute>
    <Attribute>FSTAT</Attribute>
    <Attribute>MDSYSF</Attribute>
    <Attribute>INPRTR</Attribute>
    <Attribute>OUPRTR</Attribute>
    <Attribute>FAREA</Attribute>
    <Attribute>FPLINE</Attribute>
    <Attribute>FDRA</Attribute>
    <Attribute>FREV</Attribute>
    <Attribute>FRDR</Attribute>
    <Attribute>FSTAT</Attribute>
    <Attribute>PLANU</Attribute>
    <Attribute>MODU</Attribute>
    <Attribute>RLSTOR</Attribute>
    <Attribute>:NOOFSAVE</Attribute>
    <Attribute>:REVDATA</Attribute>
    <Attribute>:SCOPE</Attribute>
    <Attribute>:SDNFREVNO</Attribute>
    <Attribute>:SDNFTRANO</Attribute>
    <Attribute>:SDNFTRRVNO</Attribute>
    <Attribute>:FABELIST</Attribute>
    <Attribute>:FABMODNR</Attribute>
    <Attribute>:FABTARGET</Attribute>
    <Attribute>:FABSOURCE</Attribute>
    <Attribute>:FABDECODE</Attribute>
    <Attribute>:FABPRID</Attribute>
    <Attribute>:FABSTID</Attribute>
    <Attribute>:FABCLID</Attribute>
    <Attribute>:FABEFID</Attribute>
    <Attribute>:FABTRRVNO</Attribute>
    <Attribute>:FABTRANO</Attribute>
    <Attribute>:FABREVNO</Attribute>
    <Attribute>:FABITIME</Attribute>
    <Attribute>:FABIDATE</Attribute>
    <Attribute>:FABETIME</Attribute>
    <Attribute>:FABEDATE</Attribute>
    <Attribute>:SDNFMODNR</Attribute>
    <Attribute>:SDNFEDATE</Attribute>
    <Attribute>:SDNFETIME</Attribute>
    <Attribute>:SDNFIDATE</Attribute>
    <Attribute>:SDNFITIME</Attribute>
    <Attribute>:SDNFEFID</Attribute>
    <Attribute>:SDNFCLID</Attribute>
    <Attribute>:SDNFSTID</Attribute>
    <Attribute>:SDNFPRID</Attribute>
    <Attribute>:SDNFDECODE</Attribute>
    <Attribute>:SDNFSOURCE</Attribute>
    <Attribute>:SDNFTARGET</Attribute>
    <Attribute>:SDNFELIST</Attribute>
    <Attribute>:MDSBARS</Attribute>
    <Attribute>:MDSCP1</Attribute>
    <Attribute>:MDSCP2</Attribute>
    <Attribute>:MDSCP3</Attribute>
    <Attribute>:MDSEDIT</Attribute>
    <Attribute>:MDSHANGGROUP</Attribute>
    <Attribute>:MDSHANGROT</Attribute>
    <Attribute>:MDSHV</Attribute>
    <Attribute>:MDSMAXBORE</Attribute>
    <Attribute>:MDSMAXPIPES</Attribute>
    <Attribute>:MDSMINBORE</Attribute>
    <Attribute>:MDSRANGE</Attribute>
    <Attribute>:MDSAUTOFILE</Attribute>
  </ExcludedAttributes>

  <IncludedAttributes>
    <Attribute alias=""Tube Length"">TULE</Attribute>
    <Attribute alias=""Cut Length"">CLLE</Attribute>
    <Expression alias=""Site Name"">NAME OF SITE</Expression>
    <!-- Same alias = one line: the first entry with a value is written, the others are skipped. -->
    <Expression alias=""General purpose"">PURP OF SUBE</Expression>
    <Expression alias=""General purpose"">PURP OF SITE</Expression>
  </IncludedAttributes>

  <Element type=""EQUI"">
    <Expression alias=""Site Purpose"">Purpose OF SITE</Expression>
  </Element>

  <!-- Rules for every member of an owner type, whatever the member type:
  <Element type=""BRAN MEM"">
    <Expression alias=""Pipe Name"">NAME OF PIPE</Expression>
  </Element>
  -->
</AttDumpConfig>";
            File.WriteAllText(samplePath, xmlContent);
            AddinConfigFiles.WriteSharedSample(Path.GetDirectoryName(Path.GetFullPath(samplePath)));
        }

        // ------------------------------------------------------------------
        // Shared settings, logging and status
        // ------------------------------------------------------------------

        /// <summary>
        /// Shared settings: defaults, then AvevaAddins.Common.config.xml, then this add-in's XML (only
        /// the elements it contains), then the PML overrides. Never throws; corrections (e.g. an
        /// unknown log level) are returned for logging.
        /// </summary>
        private AddinCommonSettings BuildSettings(XDocument configDocument, List<string> notes, out string sharedFile)
        {
            var settings = new AddinCommonSettings { LogDirectory = _outputDirectory ?? string.Empty };
            sharedFile = settings.ApplySharedFile(notes);
            if (configDocument != null)
                settings.ReadFromLinq(configDocument.Root);

            if (!string.IsNullOrWhiteSpace(_logDirectoryOverride)) settings.LogDirectory = _logDirectoryOverride;
            if (_logLevelOverride != null) settings.LogLevel = _logLevelOverride;
            if (_statusHubUrlOverride != null) settings.StatusHubUrl = _statusHubUrlOverride;

            notes.AddRange(settings.Normalize());
            return settings;
        }

        /// <summary>
        /// Creates the run's logger. If the configured log folder cannot be used, the output folder
        /// and then C:\temp are tried, so a wrong LogDirectory never stops the export.
        /// </summary>
        private AddinLogger StartLogging(string projectCode, AddinCommonSettings settings, List<string> notes)
        {
            var candidates = new List<string>();
            foreach (string directory in new[] { settings.LogDirectory, _outputDirectory, DefaultSampleDirectory })
                if (!string.IsNullOrWhiteSpace(directory) &&
                    !candidates.Contains(directory.Trim(), StringComparer.OrdinalIgnoreCase))
                    candidates.Add(directory.Trim());

            foreach (string directory in candidates)
            {
                try
                {
                    AddinLogger logger = AddinLogger.Create(new AddinLoggerOptions
                    {
                        AddinName = AddinName,
                        ProjectName = projectCode,
                        LogDirectory = directory,
                        MinimumLevel = settings.MinimumLevel
                    });
                    if (!string.Equals(directory, settings.LogDirectory, StringComparison.OrdinalIgnoreCase))
                        notes.Add("Log directory '" + settings.LogDirectory + "' could not be used; logging to '" + directory + "'.");
                    settings.LogDirectory = directory;
                    return logger;
                }
                catch (Exception ex)
                {
                    notes.Add("Log directory '" + directory + "' could not be used: " + ex.Message);
                }
            }

            return null; // export continues without a log file
        }

        private void StartStatus(AddinCommonSettings settings)
        {
            // XML StateDirectory, else the shared C:\Temp\AVEVA\State (never inside the log folder).
            string stateDirectory = settings.EffectiveStateDirectory;
            try
            {
                Status.ConfigureStateDirectory(stateDirectory);
            }
            catch (Exception ex)
            {
                Log.Warn("State directory {StateDirectory} could not be used ({Reason}); no state file is written.",
                    stateDirectory, ex.Message);
            }

            Status.ConfigureHub(settings.StatusHubUrl); // token from AVEVA_STATUSHUB_TOKEN; never throws
        }

        private static string GetProjectCode()
        {
            try
            {
                Project project = Project.CurrentProject;
                return project != null && !string.IsNullOrWhiteSpace(project.Code) ? project.Code : "UNKNOWN";
            }
            catch (Exception)
            {
                return "UNKNOWN";
            }
        }

        private static string GetElementName(DbElement element)
        {
            try { return element.GetAsString(DbAttributeInstance.FLNM); }
            catch { return element.ToString(); }
        }

        // ------------------------------------------------------------------
        // Export configuration
        // ------------------------------------------------------------------

        /// <summary>
        /// Loads the export rules. Invalid entries are skipped with a warning; a document that
        /// cannot be processed fails the run before any output file is touched.
        /// </summary>
        private void LoadXmlConfig(XDocument doc)
        {
            _xmlFilter = null;
            _memberFilter.Clear();
            _includedElements.Clear();
            _includedMembersOf.Clear();
            _xmlEntries.Clear();
            _excludedAttributes.Clear();
            _globalAttributes.Clear();

            if (doc == null) return;

            try
            {
                _xmlFilter = new Dictionary<DbElementType, Dictionary<string, string>>();

                var includedElementsNode = doc.Descendants("IncludedElements").FirstOrDefault();
                if (includedElementsNode != null)
                {
                    var unknownTypes = new List<string>();
                    foreach (var child in includedElementsNode.Elements())
                    {
                        string typeStr = child.Value;
                        if (string.IsNullOrWhiteSpace(typeStr)) continue;

                        DbElementType includedType = ResolveElementType(ElementTypeName.Parse(typeStr, out bool members));
                        if (includedType is null) unknownTypes.Add(typeStr.Trim());
                        else if (members) _includedMembersOf.Add(includedType);
                        else _includedElements.Add(includedType);
                    }

                    if (unknownTypes.Count > 0)
                        Log.Warn("Unknown element types in IncludedElements are ignored: {ElementTypes}", string.Join(", ", unknownTypes));
                    // An empty list means "export everything", the opposite of what was configured.
                    if (unknownTypes.Count > 0 && _includedElements.Count + _includedMembersOf.Count == 0)
                        throw new InvalidDataException("none of the types in IncludedElements is known");
                }

                var excludedAttributesNode = doc.Descendants("ExcludedAttributes").FirstOrDefault();
                if (excludedAttributesNode != null)
                {
                    // One line for all: a project without these UDAs would otherwise log dozens.
                    var unknownAttributes = new List<string>();
                    foreach (var child in excludedAttributesNode.Elements())
                    {
                        string attrStr = child.Value;
                        if (string.IsNullOrWhiteSpace(attrStr)) continue;

                        DbAttribute excluded = ResolveAttribute(attrStr);
                        if (excluded is null) unknownAttributes.Add(attrStr.Trim());
                        else _excludedAttributes.Add(excluded);
                    }

                    if (unknownAttributes.Count > 0)
                        Log.Warn("Attributes in ExcludedAttributes that do not exist in this project are ignored: {Attributes}",
                            string.Join(", ", unknownAttributes));
                }

                var includedAttributesNode = doc.Descendants("IncludedAttributes").FirstOrDefault();
                if (includedAttributesNode != null)
                {
                    ReadRules(includedAttributesNode, _globalAttributes);
                }

                foreach (var el in doc.Descendants("Element"))
                {
                    string typeStr = el.Attribute("type")?.Value;
                    if (string.IsNullOrEmpty(typeStr)) continue;

                    DbElementType type = ResolveElementType(ElementTypeName.Parse(typeStr, out bool members));
                    if (type is null)
                    {
                        // One wrong <Element type> must not drop the rules that follow it.
                        Log.Warn("Could not load element rule: unknown element type {ElementType}; this rule is skipped.", typeStr);
                        continue;
                    }

                    var atts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                    ReadRules(el, atts);
                    (members ? _memberFilter : _xmlFilter)[type] = atts;
                }
                Log.Info("Loaded XML Configuration from {ConfigPath}. Rules={Rules} Whitelist={Whitelist} Blacklist={Blacklist}",
                    _resolvedConfigPath, _xmlFilter.Count + _memberFilter.Count, _includedElements.Count + _includedMembersOf.Count,
                    _excludedAttributes.Count);
            }
            catch (Exception ex)
            {
                // Exporting with half the rules would silently produce different files.
                throw new InvalidDataException("Failed to load XML Configuration " + _resolvedConfigPath + ": " + ex.Message, ex);
            }
        }

        /// <summary>Reads Attribute and Expression entries; the value is the alias, or null without one.</summary>
        private void ReadRules(XElement node, Dictionary<string, string> rules)
        {
            foreach (XElement entry in node.Elements())
            {
                string text = entry.Value.Trim();
                if (text.Length == 0) continue;

                string alias = entry.Attribute("alias")?.Value;
                string key;
                if (entry.Name == "Attribute") key = text;
                else if (entry.Name == "Expression")
                {
                    key = "EXP:" + text;
                    alias = alias ?? text;
                }
                else continue;

                rules[key] = alias;
                if (!_xmlEntries.ContainsKey(key)) _xmlEntries.Add(key, new XmlEntryStats());
            }
        }

        // ------------------------------------------------------------------
        // Extraction
        // ------------------------------------------------------------------

        /// <summary>
        /// Exports every root element (site, zone or named element) to its own file, or to one file.
        /// Each file is written as .tmp and renamed when complete, so a failed root keeps the
        /// previous file and leaves its partial output in the .tmp file; the other roots continue.
        /// Throws at the end when the run could not start or any root failed.
        /// </summary>
        [PMLNetCallable()]
        public void ExecuteExtraction()
        {
            var watch = Stopwatch.StartNew();
            _projectCode = GetProjectCode();

            // 1. Read the configuration file once (export rules + shared settings): SetXmlConfig, else
            //    AttFileDump.config.xml next to the DLL. A file set from PML must exist; without the
            //    default file everything is exported, as before. Problems are reported after logging starts.
            bool explicitConfig = !string.IsNullOrWhiteSpace(_xmlConfigPath);
            string configPath = AddinConfigFiles.Resolve(_xmlConfigPath, typeof(AttDump).Assembly);
            _resolvedConfigPath = string.Empty;
            XDocument configDocument = null;
            Exception configError = null;
            if (!File.Exists(configPath))
            {
                if (explicitConfig)
                    configError = new FileNotFoundException("Export configuration file not found: " + configPath, configPath);
            }
            else
            {
                _resolvedConfigPath = configPath;
                try { configDocument = XDocument.Load(configPath); }
                catch (Exception ex)
                {
                    configError = new InvalidDataException(
                        "Export configuration file could not be read: " + configPath + " (" + ex.Message + ")", ex);
                }
            }

            // 2. Logging and status (never stop the export).
            var notes = new List<string>();
            string sharedFile;
            AddinCommonSettings settings = BuildSettings(configDocument, notes, out sharedFile);
            AddinLogger logger = StartLogging(_projectCode, settings, notes);
            Log.Target = logger;
            Status.AttachLogger(logger); // central logs go through the status hub (no-op without a hub)
            StartStatus(settings);

            Log.Info("=== Extraction Started === Project={Project} MDB={Mdb} Config={Config}", _projectCode, GetMdbName(),
                _resolvedConfigPath.Length > 0 ? _resolvedConfigPath : "none (" + configPath + " not found; all elements and attributes)");
            Log.Info("Shared settings: {SharedFile}; effective: {Settings}", sharedFile, settings.Describe());
            foreach (string note in notes)
                Log.Warn("{SettingsWarning}", note);

            var failedRoots = new List<string>();
            int rootCount = 0;
            int filesWritten = 0;
            int processedCount = 0;
            bool runStarted = false;
            Exception runError = null;

            try
            {
                if (configError != null) throw configError;
                if (string.IsNullOrWhiteSpace(_outputDirectory))
                    throw new InvalidOperationException("Output directory is not set.");

                LoadXmlConfig(configDocument);
                _attributeCache.Clear();
                _prunedTypes.Clear();
                _exportedTypes.Clear();
                _duplicates = 0;

                DbAttribute skipAttr = null;
                if (!string.IsNullOrEmpty(_skipAttributeName))
                {
                    skipAttr = ResolveAttribute(_skipAttributeName);
                    // Without it, elements that should be skipped would be exported.
                    if (skipAttr is null)
                        throw new InvalidOperationException("Skip attribute '" + _skipAttributeName + "' is not a valid attribute.");
                }

                Directory.CreateDirectory(_outputDirectory);

                DbElement currentCe = CurrentElement.Element;
                List<DbElement> sortedRoots = ResolveRoots(currentCe, failedRoots, out Dictionary<string, string> assignedFiles);
                if (sortedRoots.Count == 0) throw new InvalidOperationException("No valid elements found to export.");
                rootCount = sortedRoots.Count;

                // One progress step per root element.
                Status.Progress.BeginRun(rootCount + failedRoots.Count);
                Status.Progress.BeginTask(rootCount + failedRoots.Count);
                foreach (string missing in failedRoots) Status.Progress.CompleteStep(false);
                PublishRunStarted(rootCount);
                runStarted = true;

                // Cleared per root: bounded by the largest root instead of growing over the whole run.
                HashSet<string> processed = new HashSet<string>(250000);

                if (_singleFileOutput)
                {
                    string baseFileName = string.IsNullOrEmpty(_filePrefix) ? "Export" : _filePrefix;
                    string fileName = Path.Combine(_outputDirectory, $"{baseFileName}.txt");
                    string tempFileName = fileName + ".tmp";
                    int failedBefore = failedRoots.Count;

                    using (StreamWriter writer = new StreamWriter(tempFileName, false, Encoding.UTF8, 81920))
                    {
                        WriteHeader(writer, currentCe);
                        for (int i = 0; i < sortedRoots.Count; i++)
                            ExportRoot(sortedRoots[i], i, sortedRoots.Count, writer, processed, skipAttr, ref processedCount, failedRoots);
                    }

                    if (failedRoots.Count == failedBefore)
                    {
                        ReplaceFile(tempFileName, fileName);
                        filesWritten = 1;
                        Log.Info("Successfully exported {RootCount} root elements to {FileName}", sortedRoots.Count, fileName);
                    }
                    else
                    {
                        Log.Error(null, "Single-file export incomplete: the previous {FileName} is kept; the partial output is in {TempFile}.",
                            fileName, tempFileName);
                    }
                }
                else
                {
                    int rootIndex = 0;
                    foreach (OutputFile file in PlanFiles(sortedRoots, assignedFiles))
                    {
                        string rootNames = string.Join(", ", file.Roots.Select(GetElementName));
                        string fileName = Path.Combine(_outputDirectory, file.Name + ".txt");
                        string tempFileName = fileName + ".tmp";
                        int failedBefore = failedRoots.Count;
                        int startCount = processedCount;
                        bool written = false;
                        try
                        {
                            using (StreamWriter writer = new StreamWriter(tempFileName, false, Encoding.UTF8, 81920))
                            {
                                WriteHeader(writer, file.Roots[0]);
                                foreach (DbElement root in file.Roots)
                                    ExportRoot(root, rootIndex++, sortedRoots.Count, writer, processed, skipAttr, ref processedCount,
                                        failedRoots, completeStep: false);
                            }

                            if (failedRoots.Count == failedBefore)
                            {
                                ReplaceFile(tempFileName, fileName);
                                written = true;
                                filesWritten++;
                                Log.Info("Exported {Root} to {FileName}. Elements={Elements}", rootNames, fileName,
                                    processedCount - startCount);
                            }
                            else
                            {
                                Log.Error(null, "Export of {Root} failed: the previous {FileName} is kept; the partial output is in {TempFile}.",
                                    rootNames, fileName, tempFileName);
                            }
                        }
                        catch (Exception ex)
                        {
                            // File could not be created or renamed: keep going with the next file.
                            foreach (string name in file.Roots.Select(GetElementName))
                                if (!failedRoots.Contains(name)) failedRoots.Add(name);
                            Log.Error(ex, "Export of {Root} failed: the previous {FileName} is kept; partial output (if any) is in {TempFile}.",
                                rootNames, fileName, tempFileName);
                        }

                        // The whole file is kept or replaced, so its roots succeed or fail together.
                        foreach (DbElement root in file.Roots) Status.Progress.CompleteStep(written);
                    }
                }
            }
            catch (Exception ex)
            {
                runError = ex;
                Log.Error(ex, "Critical failure during extraction process.");
            }
            finally
            {
                watch.Stop();
                LogPrunedTypes();
                LogExportSummary();
                bool success = runError == null && failedRoots.Count == 0;
                if (!runStarted) PublishRunStarted(rootCount);
                PublishRunCompleted(success, rootCount, filesWritten, processedCount, failedRoots, runError, watch.Elapsed);
                Status.Progress.EndTask();
                Status.Progress.EndRun();

                Log.Info(@"=== Extraction Completed in {Duration} === Success={Success} Files={Files} Elements={Elements} FailedRoots={FailedRoots}",
                    watch.Elapsed.ToString(@"hh\:mm\:ss\.fff"), success, filesWritten, processedCount, failedRoots.Count);
                Status.Shutdown(); // ends this run on the hub and removes the state file
                Log.Target = null;
                if (logger != null) logger.Dispose();
            }

            if (runError != null)
                ExceptionDispatchInfo.Capture(runError).Throw();
            if (failedRoots.Count > 0)
                throw new InvalidOperationException("Extraction finished with " + failedRoots.Count +
                    " failed root element(s): " + string.Join(", ", failedRoots) +
                    ". Their previous files were kept; partial output is in .tmp files. See the log for details.");
        }

        /// <summary>
        /// Writes one root's hierarchy. Errors are caught here, so one damaged element only fails
        /// its own root; the root is added to <paramref name="failedRoots"/>.
        /// </summary>
        private void ExportRoot(DbElement root, int index, int total, StreamWriter writer, HashSet<string> processed,
            DbAttribute skipAttr, ref int processedCount, List<string> failedRoots, bool completeStep = true)
        {
            string rootName = GetElementName(root);
            _currentRootName = rootName;
            _currentRootStartCount = processedCount;
            Status.Progress.SetPhase("EXPORT", index + 1, total);
            Status.UpdateState(_projectCode, "Exporting " + rootName);

            bool succeeded = false;
            try
            {
                // Otherwise an empty file would replace the previous one and count as a success.
                DbElementType rootType = root.GetElementType();
                DbElementType rootOwnerType = GetOwnerType(root);
                if (!IsIncluded(rootType, rootOwnerType))
                    throw new InvalidOperationException("Element type " + rootType.ShortName +
                        " is not in IncludedElements of the export configuration, so nothing would be exported.");

                processed.Clear();
                ProcessHierarchy(root, rootOwnerType, 0, writer, processed, skipAttr, ref processedCount);
                succeeded = true;
            }
            catch (Exception ex)
            {
                failedRoots.Add(rootName);
                Log.Error(ex, "Export of {Root} stopped after {Elements} elements.", rootName, processedCount - _currentRootStartCount);
            }

            if (completeStep)
                Status.Progress.CompleteStep(succeeded);
        }

        /// <summary>
        /// Files in export order. Roots with an assigned file name share the file of that name; every
        /// other root gets its own file, named after the element.
        /// </summary>
        private List<OutputFile> PlanFiles(List<DbElement> roots, Dictionary<string, string> assignedFiles)
        {
            var unassigned = new List<DbElement>();
            var references = new List<string>();
            var files = new List<OutputFile>();
            var byName = new Dictionary<string, OutputFile>(StringComparer.OrdinalIgnoreCase);
            foreach (DbElement root in roots)
            {
                string reference = root.GetAsString(DbAttributeInstance.REF);
                if (!assignedFiles.TryGetValue(reference, out string name))
                {
                    unassigned.Add(root);
                    references.Add(reference);
                    continue;
                }

                if (!byName.TryGetValue(name, out OutputFile file))
                {
                    file = new OutputFile { Name = name };
                    byName.Add(name, file);
                    files.Add(file);
                }
                file.Roots.Add(root);
            }

            var collisions = new List<string>();
            string[] names = OutputFileNames.Build(unassigned.Select(GetElementName).ToList(), references,
                _filePrefix, _nameDelimiter, byName.Keys, collisions);
            for (int i = 0; i < names.Length; i++)
            {
                var file = new OutputFile { Name = names[i] };
                file.Roots.Add(unassigned[i]);
                files.Add(file);
            }

            if (collisions.Count > 0)
                Log.Warn("These elements would share a file name, so their reference number is added to it: {Elements}",
                    string.Join(", ", collisions));
            return files;
        }

        /// <summary>Null for an element without an owner.</summary>
        private static DbElementType GetOwnerType(DbElement element)
        {
            DbElement owner = element.Owner;
            return owner.IsValid ? owner.GetElementType() : null;
        }

        /// <summary>Listed by its own type, or as a member ("BRAN MEM") of its owner's type.</summary>
        private bool IsIncluded(DbElementType type, DbElementType ownerType)
        {
            if (_includedElements.Count + _includedMembersOf.Count == 0) return true;
            return _includedElements.Contains(type) || (!(ownerType is null) && _includedMembersOf.Contains(ownerType));
        }

        /// <summary>Implied tube is TUBING (TUBI) in the API; TUBE is a separate type.</summary>
        private static bool IsTube(DbElementType type)
        {
            return type == DbElementTypeInstance.TUBING || type == DbElementTypeInstance.TUBE;
        }

        /// <summary>One line per run, so a type missing from IncludedElements does not go unnoticed.</summary>
        private void LogPrunedTypes()
        {
            if (_prunedTypes.Count == 0) return;
            try
            {
                Log.Warn("Not exported, including everything below them, because the type is not in IncludedElements: {PrunedTypes}",
                    string.Join(", ", _prunedTypes.OrderByDescending(p => p.Value).Select(p => p.Key.ShortName + "=" + p.Value)));
            }
            catch (Exception ex)
            {
                // Called while the run is being closed: must not stop the status and log cleanup.
                Log.Warn("The element types that were not exported could not be listed: {Reason}", ex.Message);
            }
        }

        /// <summary>
        /// Counts per element type, and what happened to the attributes and expressions from the XML: an
        /// entry that was never written is reported with the reason.
        /// </summary>
        private void LogExportSummary()
        {
            try
            {
                if (_exportedTypes.Count == 0) return;
                Log.Info("Exported element types: {ExportedTypes}",
                    string.Join(", ", _exportedTypes.OrderByDescending(p => p.Value).Select(p => p.Key.ShortName + "=" + p.Value)));

                if (_duplicates > 0)
                    Log.Warn("{Count} element(s) were left out because their reference was already exported in the same file.", _duplicates);

                string written = string.Join(", ", _xmlEntries.Where(p => p.Value.Written > 0)
                    .Select(p => EntryText(p.Key) + "=" + p.Value.Written));
                if (written.Length > 0) Log.Info("Values written per XML entry: {XmlEntries}", written);

                foreach (KeyValuePair<string, XmlEntryStats> pair in _xmlEntries.Where(p => p.Value.Written == 0))
                    Log.Warn("XML entry '{XmlEntry}' is not in the output. Unreadable on {Failed} element(s). Reason: {Reason}",
                        EntryText(pair.Key), pair.Value.Failed,
                        pair.Value.Reason ?? "no exported element has a value for it");
            }
            catch (Exception ex)
            {
                // Called while the run is being closed: must not stop the status and log cleanup.
                Log.Warn("The export summary could not be written: {Reason}", ex.Message);
            }
        }

        private static string EntryText(string key)
        {
            return key.StartsWith("EXP:", StringComparison.Ordinal) ? key.Substring(4) : key;
        }

        /// <summary>
        /// Roots to export. A name below site level exports only that element and its members.
        /// Every selected element gets its own file, also a zone inside a selected site (the site's file
        /// contains the zone as well). Only when both go to the same file is the inner one left out, so
        /// it is not written twice. Names that are not found are reported.
        /// </summary>
        /// <param name="assignedFiles">Element reference -> file name, for AddElementToFile.</param>
        private List<DbElement> ResolveRoots(DbElement currentCe, List<string> failedRoots, out Dictionary<string, string> assignedFiles)
        {
            assignedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var candidates = new List<DbElement>();

            if (_useCe)
            {
                if (!currentCe.IsValid) throw new InvalidOperationException("Current Element is not valid.");
                if (currentCe.GetElementType() == DbElementTypeInstance.WORLD)
                {
                    TypeFilter filt = new TypeFilter(DbElementTypeInstance.SITE);
                    DBElementCollection collection = new DBElementCollection(currentCe, filt);
                    foreach (DbElement site in collection) candidates.Add(site);
                }
                else
                {
                    candidates.Add(currentCe);
                }
            }
            else if (_useElements)
            {
                foreach (string name in _elementNames)
                {
                    DbElement ele = null;
                    try { ele = DbElement.GetElement(name); }
                    catch (Exception) { /* reported below */ }

                    if (ele != null && ele.IsValid)
                    {
                        candidates.Add(ele);
                        if (!_singleFileOutput && _elementFileNames.TryGetValue(name, out string assigned))
                            assignedFiles[ele.GetAsString(DbAttributeInstance.REF)] = OutputFileNames.FromAssigned(assigned, _nameDelimiter);
                    }
                    else
                    {
                        failedRoots.Add(name);
                        Log.Error(null, "Element {Element} was not found in the project; it is not exported.", name);
                    }
                }
            }

            // Unique roots, keyed by reference.
            var selected = new Dictionary<string, DbElement>(StringComparer.OrdinalIgnoreCase);
            foreach (DbElement candidate in candidates)
            {
                string reference = candidate.GetAsString(DbAttributeInstance.REF);
                if (!selected.ContainsKey(reference)) selected.Add(reference, candidate);
            }

            var roots = new List<DbElement>();
            foreach (KeyValuePair<string, DbElement> pair in selected)
            {
                DbElement owner = pair.Value.Owner;
                assignedFiles.TryGetValue(pair.Key, out string ownFile);
                string coveredBy = null;
                while (owner.IsValid && owner.GetElementType() != DbElementTypeInstance.WORLD)
                {
                    string ownerReference = owner.GetAsString(DbAttributeInstance.REF);
                    assignedFiles.TryGetValue(ownerReference, out string ownerFile);
                    bool sameFile = _singleFileOutput ||
                                    (ownFile != null && string.Equals(ownFile, ownerFile, StringComparison.OrdinalIgnoreCase));
                    if (sameFile && selected.ContainsKey(ownerReference))
                    {
                        coveredBy = GetElementName(owner);
                        break;
                    }
                    owner = owner.Owner;
                }

                if (coveredBy != null)
                    Log.Info("{Element} is inside {Owner}, which goes to the same file; it is not written twice.",
                        GetElementName(pair.Value), coveredBy);
                else
                    roots.Add(pair.Value);
            }

            return roots.OrderBy(GetDepthFromWorld).ToList();
        }

        private void PublishRunStarted(int roots)
        {
            Status.PublishEvent(_projectCode, RunStatusReporter.RunStartedEvent, "Attribute extraction", null,
                new Dictionary<string, object>
                {
                    { "Mode", _useCe ? "CE" : _useElements ? "Elements" : "None" },
                    { "Roots", roots },
                    { "SingleFile", _singleFileOutput },
                    { "StrictXml", _strictXmlMode },
                    { "OutputDirectory", _outputDirectory ?? string.Empty },
                    { "ConfigFile", _resolvedConfigPath ?? string.Empty },
                    { RunProgress.CompletedKey, 0 },
                    { RunProgress.TotalKey, roots },
                    { RunProgress.FailedKey, 0 },
                    { RunProgress.PhaseKey, string.Empty }
                });
        }

        private void PublishRunCompleted(bool success, int roots, int files, int elements, List<string> failedRoots,
            Exception runError, TimeSpan duration)
        {
            var data = new Dictionary<string, object>
            {
                { "Success", success },
                { "Roots", roots },
                { "FilesWritten", files },
                { "Elements", elements },
                { "FailedRoots", string.Join(", ", failedRoots) },
                { "OutputDirectory", _outputDirectory ?? string.Empty },
                { "DurationSeconds", Math.Round(duration.TotalSeconds, 1) }
            };
            RunProgressSnapshot progress = Status.Progress.Snapshot();
            if (progress != null)
                foreach (KeyValuePair<string, object> pair in progress.ToData())
                    data[pair.Key] = pair.Value;

            string message = runError != null ? runError.Message
                : failedRoots.Count > 0 ? failedRoots.Count + " root element(s) failed"
                : null;
            Status.PublishEvent(_projectCode, RunStatusReporter.RunCompletedEvent, "Attribute extraction finished", message, data);
        }

        private static string GetMdbName()
        {
            try { return MDB.CurrentMDB != null ? MDB.CurrentMDB.Name : "UNKNOWN"; }
            catch (Exception) { return "UNKNOWN"; }
        }

        /// <summary>Swaps a completed .tmp file in for the previous output.</summary>
        private static void ReplaceFile(string tempFileName, string fileName)
        {
            if (File.Exists(fileName))
                File.Replace(tempFileName, fileName, null);
            else
                File.Move(tempFileName, fileName);
        }

        private void ProcessHierarchy(DbElement element, DbElementType ownerType, int currentDepth, StreamWriter writer, HashSet<string> processed, DbAttribute skipAttr, ref int processedCount)
        {
            // Implied tube is no database element: it can report the reference of its component (or of the
            // branch), so the duplicate check on the reference must not be used for it.
            DbElementType elementType = element.GetElementType();
            bool isTube = IsTube(elementType);
            if (!isTube && !processed.Add(element.GetAsString(DbAttributeInstance.REF)))
            {
                _duplicates++;
                return;
            }

            processedCount++;
            if (processedCount % 250000 == 0)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            if (processedCount % ElementProgressInterval == 0)
            {
                Status.UpdateState(_projectCode, string.Format("Exporting {0} ({1:N0} elements)",
                    _currentRootName, processedCount - _currentRootStartCount));
            }

            if (skipAttr != null && element.IsAttributeValid(skipAttr))
            {
                string attrVal = string.Empty;
                try { attrVal = element.GetAsString(skipAttr); } catch (Exception ex)
                { Log.Error(ex, "Could not read skip attribute {SkipAttributeName} of {Element}", _skipAttributeName, element); }

                if (!string.IsNullOrEmpty(attrVal) && _skipValues.Contains(attrVal))
                {
                    Log.Debug("Pruned: Skipped {ElementType} {Element} ({SkipAttributeName} = {AttrVal})", element.GetElementType(), element, _skipAttributeName, attrVal);
                    return;
                }
            }

            if (!_exportTube && isTube) return;

            if (!IsIncluded(elementType, ownerType))
            {
                _prunedTypes.TryGetValue(elementType, out int pruned);
                _prunedTypes[elementType] = pruned + 1;
                return;
            }

            _exportedTypes.TryGetValue(elementType, out int exported);
            _exportedTypes[elementType] = exported + 1;
            WriteElementData(element, elementType, ownerType, currentDepth, writer);

            // A tube has no members of its own; with a shared reference it could return those of its component.
            if (!isTube)
            {
                foreach (DbElement child in element.Members())
                    ProcessHierarchy(child, elementType, currentDepth + 1, writer, processed, skipAttr, ref processedCount);
            }

            WriteIndentedLine(writer, currentDepth * 2, "END");
        }

        private void WriteElementData(DbElement element, DbElementType elementType, DbElementType ownerType, int depth, StreamWriter writer)
        {
            int tab = depth * 2;
            int iTab = tab + 2;
            string elementName;

            try { elementName = element.GetAsString(DbAttributeInstance.FLNM); }
            catch { elementName = element.ToString(); }

            WriteIndentedLine(writer, tab, "NEW " + elementName);

            TypeExportProfile profile = GetCachedProfile(element, elementType, ownerType);

            if (_strictXmlMode && profile.Lines.Count == 0) return;

            int attrSize = profile.MaxNameLength + 3;
            StringBuilder sb = new StringBuilder(128);

            foreach (ExportItem[] line in profile.Lines)
            {
                // Entries with the same alias: the first with a value is written, the others are skipped.
                // An unset value is kept in case none of the others has a value either.
                string attrValue = null;
                ExportItem source = line[0];

                foreach (ExportItem exportItem in line)
                {
                    string value;
                    try
                    {
                        value = exportItem.IsExpression ? EvaluateExpression(element, exportItem.DbExpr) :
                            exportItem.Point != null ? element.GetAsString(exportItem.DbAttr, exportItem.Point) :
                            // Standard attribute extraction
                            element.GetAsString(exportItem.DbAttr);
                    }
                    catch (Exception ex)
                    {
                        // Not valid or not set for this element: normal for an attribute that applies to
                        // some types only. Entries from the XML are counted for the summary.
                        if (exportItem.Stats != null)
                        {
                            exportItem.Stats.Failed++;
                            if (exportItem.Stats.Reason == null) exportItem.Stats.Reason = ex.Message;
                        }
                        continue;
                    }

                    if (string.IsNullOrEmpty(value)) continue;
                    if (!IgnoreValues.Contains(value))
                    {
                        attrValue = value;
                        source = exportItem;
                        break;
                    }
                    if (attrValue == null)
                    {
                        attrValue = value;
                        source = exportItem;
                    }
                }

                if (attrValue != null && WriteFormattedAttribute(attrValue, source.ExportName, iTab, attrSize, writer, sb) && source.Stats != null)
                    source.Stats.Written++;
            }
        }

        /// <summary>EvaluateString only accepts text expressions; EvaluateAsString also numbers, words, references.</summary>
        private static string EvaluateExpression(DbElement element, DbExpression expression)
        {
            if (expression.Type == DbExpressionType.TEXT)
            {
                try { return element.EvaluateString(expression); }
                catch (Exception) { /* tried as any type below */ }
            }
            return element.EvaluateAsString(expression);
        }

        /// <summary>False when there was nothing to write (empty, or unset and unsets are off).</summary>
        private bool WriteFormattedAttribute(string attrValue, string exportName, int iTab, int attrSize, StreamWriter writer, StringBuilder sb)
        {
            if (string.IsNullOrEmpty(attrValue)) return false;

            if (ShouldExportAttribute(attrValue, _exportUnsets))
            {
                attrValue = ProcessAttributeValue(attrValue);
                bool hasDollarUnderscore = attrValue.Contains("$$_");
                if (hasDollarUnderscore) attrValue = attrValue.Replace("$$_", "DOLLARU");

                sb.Clear();
                sb.Append(' ', iTab).Append(exportName).Append(Delimiter);

                // MANUALLY calculate padding to avoid .PadRight() string allocation
                int currentLength = sb.Length;
                int targetLength = iTab + attrSize + Delimiter.Length + 2;
                if (targetLength > currentLength)
                {
                    sb.Append(' ', targetLength - currentLength);
                }

                sb.Append(attrValue);

                // Perform replacements DIRECTLY in the StringBuilder to avoid intermediate string allocations
                if (hasDollarUnderscore) sb.Replace("DOLLARU", "$$_");
                sb.Replace("DOLLARL", "$$L");

                writer.WriteLine(sb.ToString());
                return true;
            }
            return false;
        }

        private TypeExportProfile GetCachedProfile(DbElement element, DbElementType type, DbElementType ownerType)
        {
            bool hasMemberRules = !(ownerType is null) && _memberFilter.ContainsKey(ownerType);
            var cacheKey = (type, hasMemberRules ? ownerType : null);
            if (_attributeCache.TryGetValue(cacheKey, out TypeExportProfile profile)) return profile;

            // Most specific rule wins: type, then "owner MEM", then IncludedAttributes.
            var rules = new Dictionary<string, string>(_globalAttributes, StringComparer.OrdinalIgnoreCase);
            var precedence = new List<string>(); // keys, most specific section first, each section in XML order
            if (_xmlFilter != null && _xmlFilter.TryGetValue(type, out Dictionary<string, string> typeRules))
                precedence.AddRange(typeRules.Keys);
            else
                typeRules = null;
            if (hasMemberRules)
            {
                precedence.AddRange(_memberFilter[ownerType].Keys);
                foreach (KeyValuePair<string, string> rule in _memberFilter[ownerType]) rules[rule.Key] = rule.Value;
            }
            if (typeRules != null)
                foreach (KeyValuePair<string, string> rule in typeRules) rules[rule.Key] = rule.Value;
            precedence.AddRange(_globalAttributes.Keys);
            precedence = precedence.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            profile = new TypeExportProfile();
            var items = new List<ExportItem>();
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // XML attributes by attribute, so a rule matches with the full and with the abbreviated name.
            var xmlAttributes = new Dictionary<DbAttribute, string>();
            var xmlKeys = new Dictionary<DbAttribute, string>();
            foreach (string key in precedence)
            {
                if (key.StartsWith("EXP:", StringComparison.Ordinal)) continue;
                if (AttributeNames.TryParsePointBore(key, out _)) continue; // added below

                DbAttribute attribute = ResolveAttribute(key);
                if (attribute is null)
                    SetReason(key, key.Any(char.IsWhiteSpace)
                        ? "not an attribute name; use <Expression> for an expression such as NAME OF SITE"
                        : "unknown attribute");
                else if (_excludedAttributes.Contains(attribute))
                    SetReason(key, "also listed in ExcludedAttributes");
                else if (!xmlAttributes.ContainsKey(attribute)) // DESC and Description are one attribute
                {
                    xmlAttributes[attribute] = rules[key];
                    xmlKeys[attribute] = key;
                }
            }

            // Non-strict: all attributes of the element first. Strict: only what the XML lists.
            if (!_strictXmlMode)
            {
                foreach (DbAttribute attr in element.GetAttributes())
                {
                    if (_excludedAttributes.Contains(attr)) continue;
                    if (attr.Type == DbAttributeType.STRINGARRAY) continue;

                    XmlEntryStats stats = null;
                    if (xmlAttributes.TryGetValue(attr, out string alias))
                    {
                        stats = _xmlEntries[xmlKeys[attr]];
                        xmlKeys.Remove(attr); // done; the rest is added below
                    }
                    items.Add(new ExportItem(attr, alias ?? GetLabel(attr, usedNames), stats));
                }
            }

            // The other XML entries, in XML order.
            Dictionary<string, DbAttribute> remaining = xmlKeys.ToDictionary(p => p.Value, p => p.Key, StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> rule in rules)
            {
                if (remaining.TryGetValue(rule.Key, out DbAttribute attribute))
                {
                    items.Add(new ExportItem(attribute, rule.Value ?? GetLabel(attribute, usedNames), _xmlEntries[rule.Key]));
                }
                else if (AttributeNames.TryParsePointBore(rule.Key, out int point))
                {
                    var qualifier = new DbQualifier();
                    qualifier.Add(point);
                    items.Add(new ExportItem(DbAttributeInstance.PPBO, rule.Value ?? "P" + point + "BORE",
                        _xmlEntries[rule.Key], qualifier));
                }
                else if (rule.Key.StartsWith("EXP:", StringComparison.Ordinal))
                {
                    try
                    {
                        items.Add(new ExportItem(DbExpression.Parse(rule.Key.Substring(4)), rule.Value, _xmlEntries[rule.Key]));
                    }
                    catch (Exception ex) { SetReason(rule.Key, "invalid PML expression: " + ex.Message); }
                }
            }

            // XML entries with the same alias share one output line, at the place of the first of them.
            // Their order on the line: element type, then "owner MEM", then IncludedAttributes, each in XML order.
            var order = new Dictionary<XmlEntryStats, int>();
            foreach (string key in precedence)
                if (_xmlEntries.TryGetValue(key, out XmlEntryStats entry)) order[entry] = order.Count;

            var lines = new List<List<ExportItem>>();
            var lineByAlias = new Dictionary<string, List<ExportItem>>(StringComparer.OrdinalIgnoreCase);
            foreach (ExportItem item in items)
            {
                if (item.Stats != null && lineByAlias.TryGetValue(item.ExportName, out List<ExportItem> line))
                {
                    line.Add(item);
                    continue;
                }
                line = new List<ExportItem> { item };
                lines.Add(line);
                if (item.Stats != null) lineByAlias[item.ExportName] = line;
            }
            foreach (List<ExportItem> line in lines)
                profile.Lines.Add(line.Count == 1 ? line.ToArray() : line.OrderBy(i => order[i.Stats]).ToArray());

            if (profile.Lines.Count > 0)
                profile.MaxNameLength = profile.Lines.Max(l => l[0].ExportName.Length);

            _attributeCache[cacheKey] = profile;
            return profile;
        }

        private void SetReason(string key, string reason)
        {
            XmlEntryStats stats = _xmlEntries[key];
            if (stats.Reason == null) stats.Reason = reason;
        }

        /// <summary>
        /// Full name (Description), as ATTLIST and Q ATT show it in PML, or the abbreviated name (DESC). The
        /// full name is the query text of the attribute; the .NET ATTLIS and Name are abbreviated.
        /// </summary>
        /// <param name="usedNames">Full names already used for this element type; a second attribute
        /// with the same full name keeps its abbreviated name.</param>
        private string GetLabel(DbAttribute attribute, HashSet<string> usedNames)
        {
            if (_fullAttributeNames)
            {
                try
                {
                    string fullName = attribute.QueryText?.Trim();
                    if (!string.IsNullOrEmpty(fullName) && usedNames.Add(fullName)) return fullName;
                }
                catch (Exception) { /* the abbreviated name is used */ }
            }
            return attribute.Name.ToUpper();
        }

        /// <summary>
        /// Null for an unknown name. The API does not document whether it throws, returns null or
        /// returns an invalid object, so all three are handled.
        /// </summary>
        private static DbAttribute ResolveAttribute(string name)
        {
            try
            {
                DbAttribute attribute = DbAttribute.GetDbAttribute(name.Trim());
                return attribute is null || !attribute.IsValid ? null : attribute;
            }
            catch (Exception) { return null; }
        }

        /// <summary>Null for an unknown name, see <see cref="ResolveAttribute"/>.</summary>
        private static DbElementType ResolveElementType(string name)
        {
            try
            {
                DbElementType type = DbElementType.GetElementType(name.Trim());
                return type is null || !type.IsValid ? null : type;
            }
            catch (Exception) { return null; }
        }

        private int GetDepthFromWorld(DbElement element)
        {
            int d = 0; DbElement p = element;
            while (p.IsValid && p.GetElementType() != DbElementTypeInstance.WORLD) { d++; p = p.Owner; }
            return d;
        }

        private void WriteHeader(StreamWriter writer, DbElement ce)
        {
            writer.WriteLine($"AVEVA_Attributes_File v1.0 , start: NEW , end: END , name_end: {Delimiter} , sep: {Separator}");
            writer.WriteLine("NEW Header Information");
            string date = DateTime.Now.ToString("dd MMM yyyy");
            string time = DateTime.Now.ToString("HH:mm:ss");
            writer.WriteLine($"  Source{Delimiter} AVEVA E3D Design Data {Separator} Date{Delimiter} {date} {Separator} Time{Delimiter} {time}");
            string mdbName = MDB.CurrentMDB != null ? MDB.CurrentMDB.Name : "UNKNOWN";
            string prjCode = Project.CurrentProject != null ? Project.CurrentProject.Code : "UNKNOWN";
            string ceName = ce.IsValid ? ce.GetAsString(DbAttributeInstance.FLNM) : "UNKNOWN";
            writer.WriteLine($"  Project{Delimiter} {prjCode} {Separator} MDB{Delimiter} {mdbName} {Separator} Element{Delimiter} {ceName}");
            writer.WriteLine("END");
        }

        // Uses pre-allocated strings for memory efficiency
        private void WriteIndentedLine(StreamWriter writer, int indent, string text)
        {
            writer.Write(indent < Indents.Length ? Indents[indent] : new string(' ', indent));
            writer.WriteLine(text);
        }

        private string ProcessAttributeValue(string value)
        {
            string trimmed = value.Trim();
            // One line per attribute: a line break inside a value would break the file format.
            if (trimmed.IndexOfAny(LineBreaks) >= 0)
                trimmed = trimmed.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
            if (trimmed.Contains("$$V") || trimmed.Contains("$$v") || trimmed.Contains("|") || trimmed.Contains("$$L"))
            {
                return trimmed.Replace("$$V", "V").Replace("$$v", "v").Replace("|", "||").Replace("$$L", "DOLLARL");
            }
            return trimmed;
        }

        // Uses HashSet for O(1) high-speed lookups instead of string parsing
        private bool ShouldExportAttribute(string attrValue, bool exportUnsets)
        {
            if (exportUnsets) return true;
            return !IgnoreValues.Contains(attrValue);
        }
    }
}
