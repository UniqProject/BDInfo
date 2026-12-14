using System.Globalization;
using System.Text;
using BDInfoLib;

namespace BDInfo.Tests.Repeatability;

internal sealed class RepeatabilityAppConfig
{
    public bool StreamSizesHR { get; set; } = true;
    public bool GenerateStreamDiagnostics { get; set; } = true;
    public bool ExtendedStreamDiagnostics { get; set; } = true;
    public bool GenerateTextSummary { get; set; } = true;
    public bool AutosaveReport { get; set; }
    public bool KeepStreamOrder { get; set; } = true;
    public bool FilterLoopingPlaylists { get; set; } = true;
    public bool FilterShortPlaylists { get; set; } = true;
    public int FilterShortPlaylistsValue { get; set; } = 20;
    public bool UseImagePrefix { get; set; } = true;
    public string UseImagePrefixValue { get; set; } = "video-";
    public bool EnableSSIF { get; set; } = true;
    public bool DisplayChapterCount { get; set; }
    public AppTheme Theme { get; set; } = AppTheme.System;

    public void ApplyToApplication()
    {
        BDInfoLibSettings.ResetToDefault();
        BDInfoSettings.ResetToDefault();

        BDInfoSettings.SizeFormatHR = StreamSizesHR;
        BDInfoSettings.GenerateStreamDiagnostics = GenerateStreamDiagnostics;
        BDInfoLibSettings.ExtendedStreamDiagnostics = ExtendedStreamDiagnostics;
        BDInfoSettings.GenerateTextSummary = GenerateTextSummary;
        BDInfoSettings.AutosaveReport = AutosaveReport;
        BDInfoLibSettings.KeepStreamOrder = KeepStreamOrder;
        BDInfoLibSettings.FilterLoopingPlaylists = FilterLoopingPlaylists;
        BDInfoLibSettings.FilterShortPlaylists = FilterShortPlaylists;
        BDInfoLibSettings.FilterShortPlaylistsValue = FilterShortPlaylistsValue;
        BDInfoSettings.UseImagePrefix = UseImagePrefix;
        BDInfoSettings.UseImagePrefixValue = UseImagePrefixValue;
        BDInfoLibSettings.EnableSSIF = EnableSSIF;
        BDInfoSettings.DisplayChapterCount = DisplayChapterCount;
        BDInfoSettings.Theme = Theme;
    }
}

internal sealed class RepeatabilityTestSectionConfig
{
    public string OutputPath { get; set; } = "repeatability_output";
    public string ReferencesSubfolder { get; set; } = "references";
    public string TempSubfolder { get; set; } = "temp";
    public int SvgWidth { get; set; } = 1280;
    public int SvgHeight { get; set; } = 720;
}

internal enum RepeatabilityGraphKind
{
    Bitrate1s = 0,
    Bitrate5s = 1,
    Bitrate10s = 2,
    FrameSize = 3,
    FrameTypeCount = 4,
    FrameTypeSize = 5
}

internal sealed class RepeatabilitySourceConfig
{
    internal const string KeyInput = "input";
    internal const string KeyReferenceShort = "reference_short";
    internal const string KeyReferenceFull = "reference_full";
    internal const string KeyGraphBitrate1s = "reference_graph_bitrate_1s";
    internal const string KeyGraphBitrate5s = "reference_graph_bitrate_5s";
    internal const string KeyGraphBitrate10s = "reference_graph_bitrate_10s";
    internal const string KeyGraphFrameSize = "reference_graph_frame_size";
    internal const string KeyGraphFrameTypeCount = "reference_graph_frame_type_count";
    internal const string KeyGraphFrameTypeSize = "reference_graph_frame_type_size";

    public static readonly IReadOnlyList<(RepeatabilityGraphKind Kind, string TomlKey, string FileSuffix)> AllGraphs =
    [
        (RepeatabilityGraphKind.Bitrate1s, KeyGraphBitrate1s, "bitrate-01s"),
        (RepeatabilityGraphKind.Bitrate5s, KeyGraphBitrate5s, "bitrate-05s"),
        (RepeatabilityGraphKind.Bitrate10s, KeyGraphBitrate10s, "bitrate-10s"),
        (RepeatabilityGraphKind.FrameSize, KeyGraphFrameSize, "frame-size"),
        (RepeatabilityGraphKind.FrameTypeCount, KeyGraphFrameTypeCount, "frame-type-count"),
        (RepeatabilityGraphKind.FrameTypeSize, KeyGraphFrameTypeSize, "frame-type-size")
    ];

    internal int SectionId { get; init; }
    public string Name { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public string Input { get; set; } = string.Empty;
    public string? Playlist { get; set; }
    public ushort? VideoPid { get; set; }
    public int? Angle { get; set; }
    public string ReferenceShort { get; set; } = string.Empty;
    public string ReferenceFull { get; set; } = string.Empty;

    public Dictionary<RepeatabilityGraphKind, string> ReferenceGraphs { get; } = new()
    {
        [RepeatabilityGraphKind.Bitrate1s] = string.Empty,
        [RepeatabilityGraphKind.Bitrate5s] = string.Empty,
        [RepeatabilityGraphKind.Bitrate10s] = string.Empty,
        [RepeatabilityGraphKind.FrameSize] = string.Empty,
        [RepeatabilityGraphKind.FrameTypeCount] = string.Empty,
        [RepeatabilityGraphKind.FrameTypeSize] = string.Empty
    };
}

internal sealed class RepeatabilityTomlDocument
{
    private sealed class SectionSpan
    {
        public required int SectionId { get; init; }
        public required int HeaderLineIndex { get; init; }
        public int EndLineIndex { get; set; }
        public Dictionary<string, int> KeyLineIndices { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly List<string> _lines;
    private readonly Dictionary<int, SectionSpan> _sourceSpans = [];
    private bool _isDirty;

    private RepeatabilityTomlDocument(
        string filePath,
        List<string> lines,
        RepeatabilityAppConfig appConfig,
        RepeatabilityTestSectionConfig testConfig,
        List<RepeatabilitySourceConfig> sources,
        Dictionary<int, SectionSpan> sourceSpans)
    {
        FilePath = Path.GetFullPath(filePath);
        ConfigDirectory = Path.GetDirectoryName(FilePath) ?? Environment.CurrentDirectory;
        _lines = lines;
        AppConfig = appConfig;
        TestConfig = testConfig;
        Sources = sources;
        _sourceSpans = sourceSpans;
    }

    public string FilePath { get; }
    public string ConfigDirectory { get; }
    public RepeatabilityAppConfig AppConfig { get; }
    public RepeatabilityTestSectionConfig TestConfig { get; }
    public IReadOnlyList<RepeatabilitySourceConfig> Sources { get; }
    public bool HasPendingUpdates => _isDirty;

    public static RepeatabilityTomlDocument Load(string filePath)
    {
        var fullPath = Path.GetFullPath(filePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"Repeatability TOML configuration file not found: '{fullPath}'.", fullPath);
        }

        var rawText = File.ReadAllText(fullPath, Encoding.UTF8);
        return Parse(fullPath, rawText);
    }

    public static RepeatabilityTomlDocument Parse(string filePath, string rawText)
    {
        var normalized = rawText.Replace("\r\n", "\n").Replace('\r', '\n');
        var rawLines = normalized.Split('\n');
        // Drop single trailing empty split element produced by final newline so Save() doesn't grow trailing blank lines.
        var lines = rawLines.Length > 0 && rawLines[^1].Length == 0
            ? new List<string>(rawLines[..^1])
            : new List<string>(rawLines);

        var appConfig = new RepeatabilityAppConfig();
        var testConfig = new RepeatabilityTestSectionConfig();
        var sources = new List<RepeatabilitySourceConfig>();
        var sourceSpans = new Dictionary<int, SectionSpan>();

        var currentCategory = string.Empty;
        RepeatabilitySourceConfig? currentSource = null;
        SectionSpan? currentSourceSpan = null;
        var nextSourceId = 0;

        for (var lineIdx = 0; lineIdx < lines.Count; lineIdx++)
        {
            var stripped = StripTomlComment(lines[lineIdx]).Trim();
            if (stripped.Length == 0)
            {
                continue;
            }

            if (stripped.StartsWith("[[", StringComparison.Ordinal) && stripped.EndsWith("]]", StringComparison.Ordinal))
            {
                CloseCurrentSourceSpan(currentSourceSpan, lineIdx - 1, lines);
                var tableName = stripped[2..^2].Trim();
                if (IsSourceTableHeader(tableName, out var inlineName))
                {
                    var id = nextSourceId++;
                    currentCategory = "source";
                    currentSource = new RepeatabilitySourceConfig
                    {
                        SectionId = id,
                        Name = inlineName
                    };
                    sources.Add(currentSource);
                    currentSourceSpan = new SectionSpan
                    {
                        SectionId = id,
                        HeaderLineIndex = lineIdx,
                        EndLineIndex = lineIdx
                    };
                    sourceSpans[id] = currentSourceSpan;
                }
                else
                {
                    throw new FormatException($"Line {lineIdx + 1}: Unsupported TOML array-of-tables section '[[{tableName}]]'.");
                }

                continue;
            }

            if (stripped.StartsWith('[') && stripped.EndsWith(']'))
            {
                CloseCurrentSourceSpan(currentSourceSpan, lineIdx - 1, lines);
                currentSource = null;
                currentSourceSpan = null;

                var tableName = stripped[1..^1].Trim();
                if (IsAppConfigHeader(tableName))
                {
                    currentCategory = "app";
                }
                else if (IsTestConfigHeader(tableName))
                {
                    currentCategory = "test";
                }
                else if (IsNamedSourceHeader(tableName, out var sourceName))
                {
                    var id = nextSourceId++;
                    currentCategory = "source";
                    currentSource = new RepeatabilitySourceConfig
                    {
                        SectionId = id,
                        Name = sourceName
                    };
                    sources.Add(currentSource);
                    currentSourceSpan = new SectionSpan
                    {
                        SectionId = id,
                        HeaderLineIndex = lineIdx,
                        EndLineIndex = lineIdx
                    };
                    sourceSpans[id] = currentSourceSpan;
                }
                else
                {
                    throw new FormatException($"Line {lineIdx + 1}: Unknown TOML section '[{tableName}]'.");
                }

                continue;
            }

            var eqIndex = stripped.IndexOf('=');
            if (eqIndex <= 0)
            {
                throw new FormatException($"Line {lineIdx + 1}: Expected 'key = value' in TOML configuration.");
            }

            var key = UnquoteKey(stripped[..eqIndex].Trim());
            var rawValue = stripped[(eqIndex + 1)..].Trim();

            switch (currentCategory)
            {
                case "app":
                    ApplyAppConfigEntry(appConfig, key, rawValue, lineIdx + 1);
                    break;

                case "test":
                    ApplyTestConfigEntry(testConfig, key, rawValue, lineIdx + 1);
                    break;

                case "source" when currentSource is not null && currentSourceSpan is not null:
                    currentSourceSpan.KeyLineIndices[key] = lineIdx;
                    currentSourceSpan.EndLineIndex = lineIdx;
                    ApplySourceConfigEntry(currentSource, key, rawValue, lineIdx + 1);
                    break;

                default:
                    throw new FormatException($"Line {lineIdx + 1}: Key '{key}' must appear inside [app_config], [test_config], or a [[sources]] section.");
            }
        }

        CloseCurrentSourceSpan(currentSourceSpan, lines.Count - 1, lines);

        return new RepeatabilityTomlDocument(
            filePath,
            lines,
            appConfig,
            testConfig,
            sources,
            sourceSpans);
    }

    public string ResolvePath(string configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            return string.Empty;
        }

        return Path.IsPathRooted(configuredPath)
            ? Path.GetFullPath(configuredPath)
            : Path.GetFullPath(Path.Combine(ConfigDirectory, configuredPath));
    }

    public string FormatReferencePathForConfig(string fullReferencePath)
    {
        if (!Path.IsPathRooted(TestConfig.OutputPath))
        {
            var relative = Path.GetRelativePath(ConfigDirectory, fullReferencePath);
            if (!relative.StartsWith("..", StringComparison.Ordinal))
            {
                return relative.Replace('\\', '/');
            }
        }

        return Path.GetFullPath(fullReferencePath).Replace('\\', '/');
    }

    public void UpdateSourceReference(RepeatabilitySourceConfig source, string tomlKey, string configPathValue)
    {
        switch (NormalizeIdentifier(tomlKey))
        {
            case "referenceshort":
                source.ReferenceShort = configPathValue;
                break;
            case "referencefull":
                source.ReferenceFull = configPathValue;
                break;
            case "referencegraphbitrate1s" or "referencegraphbitrate01s":
                source.ReferenceGraphs[RepeatabilityGraphKind.Bitrate1s] = configPathValue;
                break;
            case "referencegraphbitrate5s" or "referencegraphbitrate05s":
                source.ReferenceGraphs[RepeatabilityGraphKind.Bitrate5s] = configPathValue;
                break;
            case "referencegraphbitrate10s":
                source.ReferenceGraphs[RepeatabilityGraphKind.Bitrate10s] = configPathValue;
                break;
            case "referencegraphframesize":
                source.ReferenceGraphs[RepeatabilityGraphKind.FrameSize] = configPathValue;
                break;
            case "referencegraphframetypecount":
                source.ReferenceGraphs[RepeatabilityGraphKind.FrameTypeCount] = configPathValue;
                break;
            case "referencegraphframetypesize":
                source.ReferenceGraphs[RepeatabilityGraphKind.FrameTypeSize] = configPathValue;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(tomlKey), $"Unknown source reference key '{tomlKey}'.");
        }

        if (!_sourceSpans.TryGetValue(source.SectionId, out var span))
        {
            throw new InvalidOperationException($"Source section {source.SectionId} was not found in TOML document.");
        }

        var formattedValue = FormatTomlBasicString(configPathValue);

        if (span.KeyLineIndices.TryGetValue(tomlKey, out var existingLineIndex))
        {
            _lines[existingLineIndex] = ReplaceLineValuePreservingComment(_lines[existingLineIndex], tomlKey, formattedValue);
        }
        else
        {
            var insertIndex = span.EndLineIndex + 1;
            _lines.Insert(insertIndex, $"{tomlKey} = {formattedValue}");
            ShiftLineIndicesAfterInsertion(insertIndex);
            span.KeyLineIndices[tomlKey] = insertIndex;
            span.EndLineIndex = Math.Max(span.EndLineIndex, insertIndex);
        }

        _isDirty = true;
    }

    public void SaveIfDirty()
    {
        if (!_isDirty)
        {
            return;
        }

        var content = string.Join("\r\n", _lines) + "\r\n";
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        File.WriteAllText(FilePath, content, utf8NoBom);
        _isDirty = false;
    }

    private void ShiftLineIndicesAfterInsertion(int insertedLineIndex)
    {
        foreach (var span in _sourceSpans.Values)
        {
            if (span.EndLineIndex >= insertedLineIndex)
            {
                span.EndLineIndex++;
            }

            var keys = span.KeyLineIndices.Keys.ToList();
            foreach (var key in keys)
            {
                if (span.KeyLineIndices[key] >= insertedLineIndex)
                {
                    span.KeyLineIndices[key]++;
                }
            }
        }
    }

    private static void CloseCurrentSourceSpan(SectionSpan? span, int maxLineIndex, List<string> lines)
    {
        if (span is null)
        {
            return;
        }

        var end = Math.Min(maxLineIndex, lines.Count - 1);
        while (end > span.HeaderLineIndex && string.IsNullOrWhiteSpace(lines[end]))
        {
            end--;
        }

        if (end > span.EndLineIndex)
        {
            span.EndLineIndex = end;
        }
    }

    private static string ReplaceLineValuePreservingComment(string originalLine, string key, string formattedValue)
    {
        var leadingLength = originalLine.Length - originalLine.TrimStart().Length;
        var leadingWhitespace = originalLine[..leadingLength];
        var commentIndex = FindCommentStartIndex(originalLine);

        if (commentIndex >= 0)
        {
            var beforeComment = originalLine[..commentIndex];
            var trailingSpaceLen = beforeComment.Length - beforeComment.TrimEnd().Length;
            var spacer = trailingSpaceLen > 0 ? beforeComment[^trailingSpaceLen..] : " ";
            return $"{leadingWhitespace}{key} = {formattedValue}{spacer}{originalLine[commentIndex..]}";
        }

        return $"{leadingWhitespace}{key} = {formattedValue}";
    }

    private static bool IsAppConfigHeader(string header) =>
        NormalizeIdentifier(header) is "appconfig" or "bdinfoconfig" or "applicationconfig" or "app" or "settings";

    private static bool IsTestConfigHeader(string header) =>
        NormalizeIdentifier(header) is "testconfig" or "repeatabilityconfig" or "test";

    private static bool IsSourceTableHeader(string header, out string inlineName)
    {
        inlineName = string.Empty;
        return NormalizeIdentifier(header) is "sources" or "source";
    }

    private static bool IsNamedSourceHeader(string header, out string sourceName)
    {
        sourceName = string.Empty;
        if (header.StartsWith("sources.", StringComparison.OrdinalIgnoreCase))
        {
            sourceName = UnquoteKey(header["sources.".Length..].Trim());
            return sourceName.Length > 0;
        }

        if (header.StartsWith("source.", StringComparison.OrdinalIgnoreCase))
        {
            sourceName = UnquoteKey(header["source.".Length..].Trim());
            return sourceName.Length > 0;
        }

        return false;
    }

    private static void ApplyAppConfigEntry(RepeatabilityAppConfig cfg, string key, string rawValue, int lineNumber)
    {
        switch (NormalizeIdentifier(key))
        {
            case "streamsizeshr" or "sizeformathr":
                cfg.StreamSizesHR = ParseTomlBool(rawValue, key, lineNumber);
                break;
            case "generatestreamdiagnostics":
                cfg.GenerateStreamDiagnostics = ParseTomlBool(rawValue, key, lineNumber);
                break;
            case "extendedstreamdiagnostics":
                cfg.ExtendedStreamDiagnostics = ParseTomlBool(rawValue, key, lineNumber);
                break;
            case "generatetextsummary":
                cfg.GenerateTextSummary = ParseTomlBool(rawValue, key, lineNumber);
                break;
            case "autosavereport":
                cfg.AutosaveReport = ParseTomlBool(rawValue, key, lineNumber);
                break;
            case "keepstreamorder":
                cfg.KeepStreamOrder = ParseTomlBool(rawValue, key, lineNumber);
                break;
            case "filterloopingplaylists":
                cfg.FilterLoopingPlaylists = ParseTomlBool(rawValue, key, lineNumber);
                break;
            case "filtershortplaylists":
                cfg.FilterShortPlaylists = ParseTomlBool(rawValue, key, lineNumber);
                break;
            case "filtershortplaylistsvalue":
                cfg.FilterShortPlaylistsValue = ParseTomlInt(rawValue, key, lineNumber);
                break;
            case "useimageprefix":
                cfg.UseImagePrefix = ParseTomlBool(rawValue, key, lineNumber);
                break;
            case "useimageprefixvalue":
                cfg.UseImagePrefixValue = ParseTomlString(rawValue, key, lineNumber);
                break;
            case "enablessif":
                cfg.EnableSSIF = ParseTomlBool(rawValue, key, lineNumber);
                break;
            case "displaychaptercount":
                cfg.DisplayChapterCount = ParseTomlBool(rawValue, key, lineNumber);
                break;
            case "theme" or "selectedtheme":
                var themeText = ParseTomlString(rawValue, key, lineNumber);
                if (!Enum.TryParse<AppTheme>(themeText, ignoreCase: true, out var parsedTheme))
                {
                    throw new FormatException($"Line {lineNumber}: Invalid theme '{themeText}'. Expected Light, Dark, or System.");
                }
                cfg.Theme = parsedTheme;
                break;
            default:
                throw new FormatException($"Line {lineNumber}: Unknown [app_config] key '{key}'.");
        }
    }

    private static void ApplyTestConfigEntry(RepeatabilityTestSectionConfig cfg, string key, string rawValue, int lineNumber)
    {
        switch (NormalizeIdentifier(key))
        {
            case "outputpath":
                cfg.OutputPath = ParseTomlString(rawValue, key, lineNumber);
                break;
            case "referencessubfolder":
                cfg.ReferencesSubfolder = ParseTomlString(rawValue, key, lineNumber);
                break;
            case "tempsubfolder" or "temporarysubfolder":
                cfg.TempSubfolder = ParseTomlString(rawValue, key, lineNumber);
                break;
            case "svgwidth":
                cfg.SvgWidth = ParseTomlInt(rawValue, key, lineNumber);
                break;
            case "svgheight":
                cfg.SvgHeight = ParseTomlInt(rawValue, key, lineNumber);
                break;
            default:
                throw new FormatException($"Line {lineNumber}: Unknown [test_config] key '{key}'.");
        }
    }

    private static void ApplySourceConfigEntry(RepeatabilitySourceConfig src, string key, string rawValue, int lineNumber)
    {
        switch (NormalizeIdentifier(key))
        {
            case "name":
                src.Name = ParseTomlString(rawValue, key, lineNumber);
                break;
            case "enabled":
                src.Enabled = ParseTomlBool(rawValue, key, lineNumber);
                break;
            case "input":
                src.Input = ParseTomlString(rawValue, key, lineNumber);
                break;
            case "playlist":
                var pl = ParseTomlString(rawValue, key, lineNumber);
                src.Playlist = string.IsNullOrWhiteSpace(pl) ? null : pl;
                break;
            case "videopid" or "streampid" or "pid":
                var pidVal = ParseTomlInt(rawValue, key, lineNumber);
                if (pidVal is < 0 or > ushort.MaxValue)
                {
                    throw new FormatException($"Line {lineNumber}: video_pid '{pidVal}' is outside 0..65535.");
                }
                src.VideoPid = pidVal == 0 ? null : (ushort)pidVal;
                break;
            case "angle" or "angleindex":
                src.Angle = ParseTomlInt(rawValue, key, lineNumber);
                break;
            case "referenceshort":
                src.ReferenceShort = ParseTomlString(rawValue, key, lineNumber);
                break;
            case "referencefull":
                src.ReferenceFull = ParseTomlString(rawValue, key, lineNumber);
                break;
            case "referencegraphbitrate1s" or "referencegraphbitrate01s":
                src.ReferenceGraphs[RepeatabilityGraphKind.Bitrate1s] = ParseTomlString(rawValue, key, lineNumber);
                break;
            case "referencegraphbitrate5s" or "referencegraphbitrate05s":
                src.ReferenceGraphs[RepeatabilityGraphKind.Bitrate5s] = ParseTomlString(rawValue, key, lineNumber);
                break;
            case "referencegraphbitrate10s":
                src.ReferenceGraphs[RepeatabilityGraphKind.Bitrate10s] = ParseTomlString(rawValue, key, lineNumber);
                break;
            case "referencegraphframesize":
                src.ReferenceGraphs[RepeatabilityGraphKind.FrameSize] = ParseTomlString(rawValue, key, lineNumber);
                break;
            case "referencegraphframetypecount":
                src.ReferenceGraphs[RepeatabilityGraphKind.FrameTypeCount] = ParseTomlString(rawValue, key, lineNumber);
                break;
            case "referencegraphframetypesize":
                src.ReferenceGraphs[RepeatabilityGraphKind.FrameTypeSize] = ParseTomlString(rawValue, key, lineNumber);
                break;
            default:
                throw new FormatException($"Line {lineNumber}: Unknown source key '{key}'.");
        }
    }

    private static string NormalizeIdentifier(string identifier)
    {
        var sb = new StringBuilder(identifier.Length);
        foreach (var ch in identifier)
        {
            if (ch is '_' or '-')
            {
                continue;
            }

            sb.Append(char.ToLowerInvariant(ch));
        }

        return sb.ToString();
    }

    private static string UnquoteKey(string key)
    {
        if (key.Length >= 2 &&
            ((key[0] == '"' && key[^1] == '"') || (key[0] == '\'' && key[^1] == '\'')))
        {
            return key[1..^1];
        }

        return key;
    }

    private static int FindCommentStartIndex(string line)
    {
        var inBasic = false;
        var inLiteral = false;
        var escaped = false;

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (inBasic)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                if (ch == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (ch == '"')
                {
                    inBasic = false;
                }

                continue;
            }

            if (inLiteral)
            {
                if (ch == '\'')
                {
                    inLiteral = false;
                }

                continue;
            }

            if (ch == '"')
            {
                inBasic = true;
            }
            else if (ch == '\'')
            {
                inLiteral = true;
            }
            else if (ch == '#')
            {
                return i;
            }
        }

        return -1;
    }

    private static string StripTomlComment(string line)
    {
        var idx = FindCommentStartIndex(line);
        return idx >= 0 ? line[..idx] : line;
    }

    private static bool ParseTomlBool(string rawValue, string key, int lineNumber) =>
        rawValue switch
        {
            "true" => true,
            "false" => false,
            _ => throw new FormatException($"Line {lineNumber}: Expected boolean ('true' or 'false') for '{key}', got '{rawValue}'.")
        };

    private static int ParseTomlInt(string rawValue, string key, int lineNumber)
    {
        var cleaned = rawValue.Replace("_", string.Empty, StringComparison.Ordinal);
        if (cleaned.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (int.TryParse(cleaned.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hexVal))
            {
                return hexVal;
            }
        }
        else if (int.TryParse(cleaned, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intVal))
        {
            return intVal;
        }

        throw new FormatException($"Line {lineNumber}: Expected integer for '{key}', got '{rawValue}'.");
    }

    private static string ParseTomlString(string rawValue, string key, int lineNumber)
    {
        if (rawValue.Length >= 2 && rawValue[0] == '\'' && rawValue[^1] == '\'')
        {
            return rawValue[1..^1];
        }

        if (rawValue.Length >= 2 && rawValue[0] == '"' && rawValue[^1] == '"')
        {
            var inner = rawValue[1..^1];
            var sb = new StringBuilder(inner.Length);
            for (var i = 0; i < inner.Length; i++)
            {
                var ch = inner[i];
                if (ch != '\\')
                {
                    sb.Append(ch);
                    continue;
                }

                if (++i >= inner.Length)
                {
                    throw new FormatException($"Line {lineNumber}: Unterminated escape sequence in '{key}'.");
                }

                var esc = inner[i];
                switch (esc)
                {
                    case '\\': sb.Append('\\'); break;
                    case '"': sb.Append('"'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'u' when i + 4 < inner.Length &&
                                  ushort.TryParse(inner.AsSpan(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var codeUnit):
                        sb.Append((char)codeUnit);
                        i += 4;
                        break;
                    default:
                        throw new FormatException($"Line {lineNumber}: Invalid TOML escape '\\{esc}' in '{key}'.");
                }
            }

            return sb.ToString();
        }

        throw new FormatException($"Line {lineNumber}: Expected quoted TOML string for '{key}', got '{rawValue}'.");
    }

    private static string FormatTomlBasicString(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '\\': sb.Append(@"\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append(@"\n"); break;
                case '\r': sb.Append(@"\r"); break;
                case '\t': sb.Append(@"\t"); break;
                default: sb.Append(ch); break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }
}
