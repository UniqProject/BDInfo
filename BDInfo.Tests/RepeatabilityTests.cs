using BDInfo.Tests.Repeatability;

namespace BDInfo.Tests;

[Collection("BDInfoSettings")]
public sealed class RepeatabilityTests
{
    /// <summary>
    /// Runs the TOML-configured repeatability workflow across all configured Blu-ray folders and ISOs.
    /// Override the TOML file via the <c>BDINFO_REPEATABILITY_CONFIG</c> environment variable:
    /// <c>dotnet test BDInfo.Tests\BDInfo.Tests.csproj -c Release --filter RepeatabilityTests -e BDINFO_REPEATABILITY_CONFIG="D:\my-repeatability.toml"</c>
    /// </summary>
    [Fact(DisplayName = "Repeatability")]
    public void VerifyConfiguredSourcesRepeatability()
    {
        var envValue = Environment.GetEnvironmentVariable(RepeatabilityTestRunner.ConfigPathEnvVar);
        if (!string.IsNullOrWhiteSpace(envValue))
        {
            foreach (var entry in envValue.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                RunWithConfig(Path.GetFullPath(entry));
            }

            return;
        }

        RunWithConfig(RepeatabilityTestRunner.ResolveDefaultConfigPath());
    }

    internal static void RunWithConfig(string? configFilePath)
    {
        var summary = RepeatabilityTestRunner.Run(configFilePath);
        Assert.NotNull(summary);
    }
}
