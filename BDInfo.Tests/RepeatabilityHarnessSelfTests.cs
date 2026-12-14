using System.Text;
using BDInfo.Tests.Helpers;
using BDInfo.Tests.Repeatability;
using Xunit.Sdk;

namespace BDInfo.Tests;

[Collection("BDInfoSettings")]
public sealed class RepeatabilityHarnessSelfTests
{
    [Fact]
    public void RepeatabilityRunner_BootstrapsMissingReferencesUpdatesTomlAndVerifiesFolderAndIsoOnSecondRun()
    {
        var tempWorkspace = Path.Combine(Path.GetTempPath(), $"BDInfoRepeatability_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWorkspace);

        try
        {
            var discFolder = Path.Combine(tempWorkspace, "SYNTH_DISC_FOLDER");
            SyntheticBdmvDiscBuilder.CreateBdmvFolder(discFolder);

            var hasIso = OperatingSystem.IsWindows();
            var isoPath = Path.Combine(tempWorkspace, "SYNTH_DISC_IMAGE.iso");
            if (hasIso)
            {
                SyntheticBdmvDiscBuilder.CreateUdfIsoFromFolder(discFolder, isoPath, "SYNTH_UHD_ISO");
                Assert.True(File.Exists(isoPath));
            }

            var tomlPath = Path.Combine(tempWorkspace, "custom_repeatability.toml");
            var tomlBuilder = new StringBuilder();
            tomlBuilder.AppendLine("# Custom Repeatability Config Comment (must survive round-trip update)");
            tomlBuilder.AppendLine("[app_config]");
            tomlBuilder.AppendLine("stream_sizes_hr = true");
            tomlBuilder.AppendLine("generate_stream_diagnostics = true");
            tomlBuilder.AppendLine("extended_stream_diagnostics = true");
            tomlBuilder.AppendLine("generate_text_summary = true");
            tomlBuilder.AppendLine("autosave_report = false");
            tomlBuilder.AppendLine("keep_stream_order = true");
            tomlBuilder.AppendLine("filter_looping_playlists = true");
            tomlBuilder.AppendLine("filter_short_playlists = true");
            tomlBuilder.AppendLine("filter_short_playlists_value = 20");
            tomlBuilder.AppendLine("use_image_prefix = true");
            tomlBuilder.AppendLine("use_image_prefix_value = \"video-\"");
            tomlBuilder.AppendLine("enable_ssif = true");
            tomlBuilder.AppendLine("display_chapter_count = true");
            tomlBuilder.AppendLine("theme = \"Light\"");
            tomlBuilder.AppendLine();
            tomlBuilder.AppendLine("[test_config]");
            tomlBuilder.AppendLine("output_path = \"generated_reports\"");
            tomlBuilder.AppendLine();
            tomlBuilder.AppendLine("[[sources]]");
            tomlBuilder.AppendLine("name = \"folder_uhd\"");
            tomlBuilder.AppendLine($"input = '{discFolder}'");
            tomlBuilder.AppendLine("reference_short = \"\" # inline comment preserved");
            tomlBuilder.AppendLine("reference_full = \"\"");
            tomlBuilder.AppendLine("reference_graph_bitrate_1s = \"\"");
            tomlBuilder.AppendLine("reference_graph_bitrate_5s = \"\"");
            tomlBuilder.AppendLine("reference_graph_bitrate_10s = \"\"");
            tomlBuilder.AppendLine("reference_graph_frame_size = \"\"");
            tomlBuilder.AppendLine("reference_graph_frame_type_count = \"\"");
            tomlBuilder.AppendLine("reference_graph_frame_type_size = \"\"");

            if (hasIso)
            {
                tomlBuilder.AppendLine();
                tomlBuilder.AppendLine("[[sources]]");
                tomlBuilder.AppendLine("name = \"iso_uhd\"");
                tomlBuilder.AppendLine($"input = '{isoPath}'");
                // Deliberately omit reference_* keys in source #2 to verify insertion of missing keys as well.
            }

            File.WriteAllText(tomlPath, tomlBuilder.ToString(), new UTF8Encoding(false));

            // 1. First run: no references exist -> creates 2 subfolders (references + temp), stores 8 baselines/source, updates TOML.
            var firstRun = RepeatabilityTestRunner.Run(tomlPath, enableLiveConsoleOutput: false);
            var expectedSourceCount = hasIso ? 2 : 1;

            Assert.Equal(expectedSourceCount, firstRun.SourceSummaries.Count);
            Assert.True(Directory.Exists(firstRun.ReferencesDirectory));
            Assert.True(Directory.Exists(firstRun.TempDirectory));
            Assert.Equal("references", Path.GetFileName(firstRun.ReferencesDirectory));
            Assert.Equal("temp", Path.GetFileName(firstRun.TempDirectory));

            Assert.Equal(RepeatabilityInputKind.Folder, firstRun.SourceSummaries[0].InputKind);
            Assert.Equal(8, firstRun.SourceSummaries[0].ReferencesCreated);
            Assert.Equal(0, firstRun.SourceSummaries[0].ReferencesVerified);

            if (hasIso)
            {
                Assert.Equal(RepeatabilityInputKind.Iso, firstRun.SourceSummaries[1].InputKind);
                Assert.Equal(8, firstRun.SourceSummaries[1].ReferencesCreated);
                Assert.Equal(0, firstRun.SourceSummaries[1].ReferencesVerified);
            }

            var updatedTomlText = File.ReadAllText(tomlPath, Encoding.UTF8);
            Assert.Contains("# Custom Repeatability Config Comment (must survive round-trip update)", updatedTomlText);
            Assert.Contains("# inline comment preserved", updatedTomlText);

            var reloadedDoc = RepeatabilityTomlDocument.Load(tomlPath);
            foreach (var src in reloadedDoc.Sources)
            {
                Assert.False(string.IsNullOrWhiteSpace(src.ReferenceShort));
                Assert.False(string.IsNullOrWhiteSpace(src.ReferenceFull));
                Assert.True(File.Exists(reloadedDoc.ResolvePath(src.ReferenceShort)));
                Assert.True(File.Exists(reloadedDoc.ResolvePath(src.ReferenceFull)));

                var shortText = File.ReadAllText(reloadedDoc.ResolvePath(src.ReferenceShort), Encoding.UTF8);
                var fullText = File.ReadAllText(reloadedDoc.ResolvePath(src.ReferenceFull), Encoding.UTF8);
                Assert.Contains("Scan has not been run.", shortText);
                Assert.DoesNotContain("Scan has not been run.", fullText);
                Assert.Contains("HDR10", fullText);

                foreach (var (kind, _, suffix) in RepeatabilitySourceConfig.AllGraphs)
                {
                    var graphRef = src.ReferenceGraphs[kind];
                    Assert.Contains(suffix, graphRef);
                    var resolvedGraphPath = reloadedDoc.ResolvePath(graphRef);
                    Assert.True(File.Exists(resolvedGraphPath));
                    var svg = File.ReadAllText(resolvedGraphPath, Encoding.UTF8);
                    Assert.Contains("<svg", svg);
                    Assert.Contains("</svg>", svg);
                }
            }

            // Also verify temporary comparison files were emitted into <output_path>/temp.
            Assert.Equal(expectedSourceCount * 8, Directory.GetFiles(firstRun.TempDirectory).Length);
            Assert.Equal(expectedSourceCount * 8, Directory.GetFiles(firstRun.ReferencesDirectory).Length);

            // 2. Second run: compares against stored references (0 created, 8 verified) and emits sequential progress + summary lines.
            var progressLines = new List<string>();
            var secondRun = RepeatabilityTestRunner.Run(
                tomlPath,
                enableLiveConsoleOutput: false,
                progressLineSink: progressLines.Add);
            foreach (var sourceSummary in secondRun.SourceSummaries)
            {
                Assert.True(sourceSummary.Passed);
                Assert.Equal(0, sourceSummary.ReferencesCreated);
                Assert.Equal(8, sourceSummary.ReferencesVerified);
            }

            Assert.Contains(progressLines, static l => l.StartsWith("folder_uhd", StringComparison.Ordinal) && l.EndsWith("testing", StringComparison.Ordinal));
            Assert.Contains(progressLines, static l => l.StartsWith("folder_uhd", StringComparison.Ordinal) && l.EndsWith("passed", StringComparison.Ordinal));
            Assert.Equal(
                $"Summary: {expectedSourceCount} tested, {expectedSourceCount} passed, 0 failed",
                progressLines[^1]);

            // 3. Perturb one reference SVG and verify source 1 logs failed, source 2 still logs passed, summary counts both,
            // and the thrown exception has an empty StackTrace.
            var firstGraphPath = reloadedDoc.ResolvePath(reloadedDoc.Sources[0].ReferenceGraphs[RepeatabilityGraphKind.FrameTypeCount]);
            var originalSvg = File.ReadAllText(firstGraphPath, Encoding.UTF8);
            File.WriteAllText(
                firstGraphPath,
                originalSvg.Replace("Video Frame Type Counts", "TAMPERED_TITLE", StringComparison.Ordinal),
                new UTF8Encoding(false));

            var failedRunLines = new List<string>();
            var mismatchEx = Assert.Throws<RepeatabilityMismatchException>(
                () => RepeatabilityTestRunner.Run(
                    tomlPath,
                    enableLiveConsoleOutput: false,
                    progressLineSink: failedRunLines.Add));
            Assert.StartsWith("Repeatability mismatch for source 'folder_uhd'", mismatchEx.Message);
            Assert.Contains("frame-type-count", mismatchEx.Message);
            Assert.True(string.IsNullOrEmpty(mismatchEx.StackTrace));
            Assert.Equal("Xunit.Sdk", mismatchEx.GetType().Namespace);
            Assert.Contains(failedRunLines, static l => l.StartsWith("folder_uhd", StringComparison.Ordinal) && l.EndsWith("failed", StringComparison.Ordinal));
            Assert.Equal(
                $"Summary: {expectedSourceCount} tested, {expectedSourceCount - 1} passed, 1 failed",
                failedRunLines[^1]);
        }
        finally
        {
            if (Directory.Exists(tempWorkspace))
            {
                Directory.Delete(tempWorkspace, recursive: true);
            }
        }
    }

    [Fact]
    public void RepeatabilityRunner_AppliesAppConfigFlagsAndSupportsNamedSourceTablesAndEnvOverride()
    {
        var tempWorkspace = Path.Combine(Path.GetTempPath(), $"BDInfoRepeatabilityEnv_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempWorkspace);
        var previousEnv = Environment.GetEnvironmentVariable(RepeatabilityTestRunner.ConfigPathEnvVar);

        try
        {
            var discFolder = Path.Combine(tempWorkspace, "CUSTOM_CFG_DISC");
            SyntheticBdmvDiscBuilder.CreateBdmvFolder(discFolder);

            var tomlPath = Path.Combine(tempWorkspace, "env_override.toml");
            var toml = $"""
                [app_config]
                generate_stream_diagnostics = false
                generate_text_summary = false
                extended_stream_diagnostics = false

                [test_config]
                output_path = "out_reports"

                [sources.named_disc]
                input = '{discFolder}'
                """;
            File.WriteAllText(tomlPath, toml, new UTF8Encoding(false));

            Environment.SetEnvironmentVariable(RepeatabilityTestRunner.ConfigPathEnvVar, tomlPath);
            var resolved = RepeatabilityTestRunner.ResolveDefaultConfigPath();
            Assert.Equal(Path.GetFullPath(tomlPath), resolved);

            var summary = RepeatabilityTestRunner.Run(enableLiveConsoleOutput: false);
            var srcSummary = Assert.Single(summary.SourceSummaries);
            Assert.Equal("named_disc", srcSummary.SourceName);
            Assert.Equal(8, srcSummary.ReferencesCreated);

            var doc = RepeatabilityTomlDocument.Load(tomlPath);
            var fullReport = File.ReadAllText(doc.ResolvePath(doc.Sources[0].ReferenceFull), Encoding.UTF8);
            Assert.DoesNotContain("STREAM DIAGNOSTICS:", fullReport);
            Assert.DoesNotContain("QUICK SUMMARY:", fullReport);
            Assert.DoesNotContain("Mastering display", fullReport);
        }
        finally
        {
            Environment.SetEnvironmentVariable(RepeatabilityTestRunner.ConfigPathEnvVar, previousEnv);
            if (Directory.Exists(tempWorkspace))
            {
                Directory.Delete(tempWorkspace, recursive: true);
            }
        }
    }
}
