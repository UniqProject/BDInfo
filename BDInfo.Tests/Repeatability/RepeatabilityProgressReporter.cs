namespace BDInfo.Tests.Repeatability;

internal sealed class RepeatabilityProgressReporter : IDisposable
{
    private readonly bool _writeToConsole;
    private readonly Action<string>? _customLineSink;
    private readonly int _nameColumnWidth;

    public RepeatabilityProgressReporter(
        int maxSourceNameLength,
        bool writeToConsole = true,
        Action<string>? customLineSink = null)
    {
        _writeToConsole = writeToConsole;
        _customLineSink = customLineSink;
        _nameColumnWidth = Math.Max(48, maxSourceNameLength + 8);
    }

    public void ReportSourceStarting(string sourceLabel)
    {
        WriteLine($"{PadLabel(sourceLabel)}testing");
    }

    public void ReportSourceFinished(string sourceLabel, bool passed)
    {
        var status = passed ? "passed" : "failed";
        WriteLine($"{PadLabel(sourceLabel)}{status}");
    }

    public void ReportSummary(int totalTested, int passedCount, int failedCount)
    {
        var dividerWidth = _nameColumnWidth + 7;
        WriteLine(new string('-', dividerWidth));
        WriteLine($"Summary: {totalTested} tested, {passedCount} passed, {failedCount} failed");
    }

    public void Dispose()
    {
    }

    private void WriteLine(string line)
    {
        _customLineSink?.Invoke(line);

        if (_writeToConsole)
        {
            Console.Out.WriteLine(line);
            Console.Out.Flush();
        }
    }

    private string PadLabel(string sourceLabel) =>
        sourceLabel.Length >= _nameColumnWidth
            ? sourceLabel + "    "
            : sourceLabel.PadRight(_nameColumnWidth);
}
