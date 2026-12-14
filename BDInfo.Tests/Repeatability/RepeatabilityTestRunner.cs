using System.Text;
using BDInfo.ViewModels;
using BDInfoLib;
using BDInfoLib.BDROM;
using Xunit.Sdk;

namespace Xunit.Sdk
{
    /// <summary>
    /// Placed in the <c>Xunit.Sdk</c> namespace with an empty <see cref="StackTrace"/> so xUnit and VSTest
    /// display only the clean mismatch message without an exception type prefix or stack trace dump.
    /// </summary>
    internal sealed class RepeatabilityMismatchException : XunitException
    {
        public RepeatabilityMismatchException(string message)
            : base(message)
        {
        }

        public override string? StackTrace => string.Empty;
    }
}

namespace BDInfo.Tests.Repeatability
{
internal enum RepeatabilityInputKind
{
    Folder,
    Iso
}

internal sealed record RepeatabilitySourceRunSummary(
    string SourceName,
    string InputPath,
    RepeatabilityInputKind InputKind,
    bool Passed,
    int ReferencesCreated,
    int ReferencesVerified,
    IReadOnlyList<string> FailureMessages);

internal sealed record RepeatabilityRunSummary(
    string ConfigFilePath,
    string ReferencesDirectory,
    string TempDirectory,
    IReadOnlyList<RepeatabilitySourceRunSummary> SourceSummaries);

internal static class RepeatabilityTestRunner
{
    public const string ConfigPathEnvVar = "BDINFO_REPEATABILITY_CONFIG";
    public const string DefaultConfigFileName = "repeatability.toml";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string ResolveDefaultConfigPath()
    {
        var envOverride = Environment.GetEnvironmentVariable(ConfigPathEnvVar);
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            return Path.GetFullPath(envOverride.Trim());
        }

        // Prefer the source-tree BDInfo.Tests/repeatability.toml so first-run TOML updates persist in the repo workspace.
        var dir = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var projectCandidate = Path.Combine(dir.FullName, "BDInfo.Tests", DefaultConfigFileName);
            if (File.Exists(projectCandidate))
            {
                return projectCandidate;
            }

            if (string.Equals(dir.Name, "BDInfo.Tests", StringComparison.OrdinalIgnoreCase))
            {
                var directCandidate = Path.Combine(dir.FullName, DefaultConfigFileName);
                if (File.Exists(directCandidate))
                {
                    return directCandidate;
                }
            }

            dir = dir.Parent;
        }

        var cwdCandidate = Path.Combine(Environment.CurrentDirectory, DefaultConfigFileName);
        if (File.Exists(cwdCandidate))
        {
            return Path.GetFullPath(cwdCandidate);
        }

        return Path.Combine(AppContext.BaseDirectory, DefaultConfigFileName);
    }

    public static RepeatabilityRunSummary Run(
        string? configFilePath = null,
        bool enableLiveConsoleOutput = true,
        Action<string>? progressLineSink = null)
    {
        var resolvedConfigPath = string.IsNullOrWhiteSpace(configFilePath)
            ? ResolveDefaultConfigPath()
            : Path.GetFullPath(configFilePath);

        var doc = RepeatabilityTomlDocument.Load(resolvedConfigPath);
        var enabledSources = doc.Sources.Where(static s => s.Enabled).ToList();

        var outputRoot = doc.ResolvePath(doc.TestConfig.OutputPath);
        var referencesDir = Path.Combine(outputRoot, doc.TestConfig.ReferencesSubfolder);
        var tempDir = Path.Combine(outputRoot, doc.TestConfig.TempSubfolder);

        if (enabledSources.Count == 0)
        {
            return new RepeatabilityRunSummary(resolvedConfigPath, referencesDir, tempDir, []);
        }

        Directory.CreateDirectory(referencesDir);
        Directory.CreateDirectory(tempDir);

        var maxLabelLen = enabledSources.Max(s => ResolveSourceLabel(doc, s).Length);
        using var progress = enableLiveConsoleOutput || progressLineSink is not null
            ? new RepeatabilityProgressReporter(
                maxLabelLen,
                writeToConsole: enableLiveConsoleOutput,
                customLineSink: progressLineSink)
            : null;

        var summaries = new List<RepeatabilitySourceRunSummary>(enabledSources.Count);
        var allFailureMessages = new List<string>();
        var passedSources = 0;
        var failedSources = 0;

        try
        {
            doc.AppConfig.ApplyToApplication();

            for (var index = 0; index < enabledSources.Count; index++)
            {
                var source = enabledSources[index];
                var label = ResolveSourceLabel(doc, source, index + 1);
                progress?.ReportSourceStarting(label);

                var summary = ExecuteSingleSource(doc, source, label, index + 1, referencesDir, tempDir);
                summaries.Add(summary);
                progress?.ReportSourceFinished(label, summary.Passed);

                if (summary.Passed)
                {
                    passedSources++;
                }
                else
                {
                    failedSources++;
                    allFailureMessages.AddRange(summary.FailureMessages);
                }
            }

            progress?.ReportSummary(summaries.Count, passedSources, failedSources);
        }
        finally
        {
            BDInfoLibSettings.ResetToDefault();
            BDInfoSettings.ResetToDefault();
        }

        if (allFailureMessages.Count > 0)
        {
            throw new RepeatabilityMismatchException(string.Join("\n\n", allFailureMessages));
        }

        return new RepeatabilityRunSummary(resolvedConfigPath, referencesDir, tempDir, summaries);
    }

    private static string ResolveSourceLabel(RepeatabilityTomlDocument doc, RepeatabilitySourceConfig source, int ordinal = 0)
    {
        if (!string.IsNullOrWhiteSpace(source.Name))
        {
            return source.Name;
        }

        if (!string.IsNullOrWhiteSpace(source.Input))
        {
            var resolved = doc.ResolvePath(source.Input);
            var trimmed = resolved.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var name = Path.GetFileNameWithoutExtension(trimmed);
            if (!string.IsNullOrWhiteSpace(name))
            {
                return name;
            }
        }

        return ordinal > 0 ? $"source{ordinal}" : "source";
    }

    private static RepeatabilitySourceRunSummary ExecuteSingleSource(
        RepeatabilityTomlDocument doc,
        RepeatabilitySourceConfig source,
        string sourceLabel,
        int ordinal,
        string referencesDir,
        string tempDir)
    {
        var failures = new List<string>();
        var createdCount = 0;
        var verifiedCount = 0;
        var inputPath = string.Empty;
        var inputKind = RepeatabilityInputKind.Folder;

        try
        {
            if (string.IsNullOrWhiteSpace(source.Input))
            {
                failures.Add($"Source #{ordinal} ('{sourceLabel}') is missing a required 'input' path.");
                return new RepeatabilitySourceRunSummary(sourceLabel, inputPath, inputKind, false, 0, 0, failures);
            }

            inputPath = doc.ResolvePath(source.Input);
            if (Directory.Exists(inputPath))
            {
                inputKind = RepeatabilityInputKind.Folder;
            }
            else if (File.Exists(inputPath))
            {
                inputKind = RepeatabilityInputKind.Iso;
            }
            else
            {
                failures.Add($"Source '{sourceLabel}' input was not found as either a folder or an ISO file: '{inputPath}'.");
                return new RepeatabilitySourceRunSummary(sourceLabel, inputPath, inputKind, false, 0, 0, failures);
            }

            var filePrefix = $"{ordinal:D2}_{SanitizeFileSlug(sourceLabel)}";

            using var mainVm = new MainWindowViewModel();

            // 1. Detect Folder vs ISO and invoke the matching ingress function (which also executes the short scan).
            if (inputKind == RepeatabilityInputKind.Folder)
            {
                mainVm.LoadFolder(inputPath);
            }
            else
            {
                mainVm.LoadIso(inputPath);
            }

            // 2. Short scan -> generate report -> compare against reference (or store reference & update TOML on first run).
            var shortReportVm = mainVm.CreateReportViewModel();
            CompareOrBootstrapArtifact(
                doc,
                source,
                sourceLabel,
                artifactDescription: "short scan report",
                tomlKey: RepeatabilitySourceConfig.KeyReferenceShort,
                configuredRefPath: source.ReferenceShort,
                generatedContent: shortReportVm.ReportText,
                referencesDir: referencesDir,
                tempDir: tempDir,
                artifactFileName: $"{filePrefix}_report_short.txt",
                failures: failures,
                ref createdCount,
                ref verifiedCount);

            // 3. Full scan -> generate report -> compare against reference (or store reference & update TOML on first run).
            mainVm.RunFullScan();
            var fullReportVm = mainVm.CreateReportViewModel();
            CompareOrBootstrapArtifact(
                doc,
                source,
                sourceLabel,
                artifactDescription: "full scan report",
                tomlKey: RepeatabilitySourceConfig.KeyReferenceFull,
                configuredRefPath: source.ReferenceFull,
                generatedContent: fullReportVm.ReportText,
                referencesDir: referencesDir,
                tempDir: tempDir,
                artifactFileName: $"{filePrefix}_report_full.txt",
                failures: failures,
                ref createdCount,
                ref verifiedCount);

            // 4. Generate all 6 available bitrate/frame graphs, export each as SVG, and compare or store reference.
            var (targetPlaylist, targetVideoPid, targetAngle) = ResolveChartTarget(mainVm, fullReportVm, source, sourceLabel);
            foreach (var (kind, tomlKey, fileSuffix) in RepeatabilitySourceConfig.AllGraphs)
            {
                var chartVm = new ChartWindowViewModel((int)kind, targetPlaylist, targetVideoPid, targetAngle);
                var svgContent = chartVm.ExportToSvgString(doc.TestConfig.SvgWidth, doc.TestConfig.SvgHeight);
                var configuredGraphRef = source.ReferenceGraphs.TryGetValue(kind, out var existingRef)
                    ? existingRef
                    : string.Empty;

                CompareOrBootstrapArtifact(
                    doc,
                    source,
                    sourceLabel,
                    artifactDescription: $"SVG graph '{fileSuffix}'",
                    tomlKey: tomlKey,
                    configuredRefPath: configuredGraphRef,
                    generatedContent: svgContent,
                    referencesDir: referencesDir,
                    tempDir: tempDir,
                    artifactFileName: $"{filePrefix}_{fileSuffix}.svg",
                    failures: failures,
                    ref createdCount,
                    ref verifiedCount);
            }
        }
        catch (Exception ex)
        {
            failures.Add($"Error while testing source '{sourceLabel}': {ex.Message}");
        }

        return new RepeatabilitySourceRunSummary(
            SourceName: sourceLabel,
            InputPath: inputPath,
            InputKind: inputKind,
            Passed: failures.Count == 0,
            ReferencesCreated: createdCount,
            ReferencesVerified: verifiedCount,
            FailureMessages: failures);
    }

    private static (TSPlaylistFile Playlist, ushort VideoPid, int AngleIndex) ResolveChartTarget(
        MainWindowViewModel mainVm,
        ReportWindowViewModel reportVm,
        RepeatabilitySourceConfig source,
        string sourceLabel)
    {
        TSPlaylistFile? targetPlaylist;
        if (!string.IsNullOrWhiteSpace(source.Playlist))
        {
            var requested = source.Playlist.Trim().ToUpperInvariant();
            if (!requested.EndsWith(".MPLS", StringComparison.Ordinal))
            {
                requested += ".MPLS";
            }

            if (!mainVm.BdRom.PlaylistFiles.TryGetValue(requested, out targetPlaylist))
            {
                throw new InvalidOperationException(
                    $"Source '{sourceLabel}' configured playlist '{source.Playlist}', which was not found on the disc.");
            }
        }
        else
        {
            targetPlaylist = reportVm.SelectedPlaylist ?? reportVm.Playlists.FirstOrDefault();
        }

        if (targetPlaylist is null)
        {
            throw new InvalidOperationException(
                $"Source '{sourceLabel}' produced no valid playlists for SVG graph generation.");
        }

        var targetAngle = source.Angle ?? reportVm.SelectedAngle;
        if (targetAngle < 0 || targetAngle > targetPlaylist.AngleStreams.Count)
        {
            throw new InvalidOperationException(
                $"Source '{sourceLabel}' configured angle {targetAngle}, which is outside available range 0..{targetPlaylist.AngleStreams.Count}.");
        }

        ushort targetVideoPid;
        if (source.VideoPid is { } explicitPid)
        {
            if (targetPlaylist.VideoStreams.All(v => v.PID != explicitPid))
            {
                throw new InvalidOperationException(
                    $"Source '{sourceLabel}' configured video_pid 0x{explicitPid:X4} ({explicitPid}), which is not present in playlist {targetPlaylist.Name}.");
            }

            targetVideoPid = explicitPid;
        }
        else
        {
            var defaultVideo = targetPlaylist.VideoStreams.FirstOrDefault()
                ?? throw new InvalidOperationException(
                    $"Source '{sourceLabel}' playlist {targetPlaylist.Name} has no video streams for SVG graph generation.");
            targetVideoPid = defaultVideo.PID;
        }

        return (targetPlaylist, targetVideoPid, targetAngle);
    }

    private static void CompareOrBootstrapArtifact(
        RepeatabilityTomlDocument doc,
        RepeatabilitySourceConfig source,
        string sourceLabel,
        string artifactDescription,
        string tomlKey,
        string configuredRefPath,
        string generatedContent,
        string referencesDir,
        string tempDir,
        string artifactFileName,
        List<string> failures,
        ref int createdCount,
        ref int verifiedCount)
    {
        var tempFilePath = Path.Combine(tempDir, artifactFileName);
        File.WriteAllText(tempFilePath, generatedContent, Utf8NoBom);

        var resolvedReferencePath = doc.ResolvePath(configuredRefPath);
        var hasExistingReference = !string.IsNullOrWhiteSpace(configuredRefPath) && File.Exists(resolvedReferencePath);

        if (!hasExistingReference)
        {
            var autoReferencePath = Path.Combine(referencesDir, artifactFileName);
            File.WriteAllText(autoReferencePath, generatedContent, Utf8NoBom);

            var configValue = doc.FormatReferencePathForConfig(autoReferencePath);
            doc.UpdateSourceReference(source, tomlKey, configValue);
            doc.SaveIfDirty();

            createdCount++;
            return;
        }

        var expectedText = File.ReadAllText(resolvedReferencePath, Encoding.UTF8);
        var mismatch = TryBuildMismatchMessage(
            expectedText,
            generatedContent,
            sourceLabel,
            artifactDescription,
            resolvedReferencePath,
            tempFilePath);

        if (mismatch is not null)
        {
            failures.Add(mismatch);
            return;
        }

        verifiedCount++;
    }

    private static string? TryBuildMismatchMessage(
        string expectedRaw,
        string actualRaw,
        string sourceLabel,
        string artifactDescription,
        string referencePath,
        string tempPath)
    {
        var expected = NormalizeLineEndings(expectedRaw);
        var actual = NormalizeLineEndings(actualRaw);
        if (string.Equals(expected, actual, StringComparison.Ordinal))
        {
            return null;
        }

        var expectedLines = expected.Split('\n');
        var actualLines = actual.Split('\n');
        var minLen = Math.Min(expectedLines.Length, actualLines.Length);
        var diffLine = minLen + 1;
        for (var i = 0; i < minLen; i++)
        {
            if (!string.Equals(expectedLines[i], actualLines[i], StringComparison.Ordinal))
            {
                diffLine = i + 1;
                break;
            }
        }

        var expectedSnippet = diffLine <= expectedLines.Length ? expectedLines[diffLine - 1] : "<EOF>";
        var actualSnippet = diffLine <= actualLines.Length ? actualLines[diffLine - 1] : "<EOF>";

        return
            $"Repeatability mismatch for source '{sourceLabel}' ({artifactDescription}) at line {diffLine}:\n" +
            $"  Reference: {referencePath}\n" +
            $"  Generated: {tempPath}\n" +
            $"  Expected : {expectedSnippet}\n" +
            $"  Actual   : {actualSnippet}";
    }

    private static string NormalizeLineEndings(string text) =>
        text.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static string SanitizeFileSlug(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "source";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                sb.Append('_');
            }
            else if (Array.IndexOf(invalid, ch) < 0)
            {
                sb.Append(ch);
            }
        }

        return sb.Length > 0 ? sb.ToString() : "source";
    }
}
}
