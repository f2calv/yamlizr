using CasCap.Commands;

namespace CasCap.Api.AzureDevOps.Tests.Unit;

/// <summary>Tests the CLI's plain-text progress reporting.</summary>
[Trait("Category", "Progress")]
public class ProgressReporterTests
{
    // https://github.com/f2calv/yamlizr/issues/373
    [Fact]
    public void Advance_ParallelWorkAndWarnings_ProduceOrderedPlainText()
    {
        using var buffer = new StringWriter();
        using var output = TextWriter.Synchronized(buffer);
        var progress = new ProgressReporter(output, "Processing builds", 100);

        Parallel.For(0, 100, i =>
        {
            if (i == 42) output.WriteLine("WARNING: synthetic warning");
            progress.Advance();
        });

        var text = buffer.ToString();
        var lines = text.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("WARNING: synthetic warning", lines);
        var progressLines = lines.Where(line => line.StartsWith("Processing builds:", StringComparison.Ordinal)).ToArray();
        Assert.Equal("Processing builds: 0/100", progressLines[0]);
        Assert.Equal("Processing builds: 100/100", progressLines[^1]);
        var counts = progressLines.Select(line => int.Parse(line[(line.IndexOf(':') + 1)..line.IndexOf('/')])).ToArray();
        Assert.Equal(counts.Order(), counts);
        Assert.Equal(counts.Length, counts.Distinct().Count());
        Assert.DoesNotContain('\u001b', text);
        Assert.All(lines, line => Assert.True(line.StartsWith("Processing builds:", StringComparison.Ordinal)
            || line == "WARNING: synthetic warning", line));
    }

    // https://github.com/f2calv/yamlizr/issues/373
    [Fact]
    public void EmptyWork_ReportsCompletionWithoutControlCodes()
    {
        using var output = new StringWriter();

        _ = new ProgressReporter(output, "Processing builds", 0);

        Assert.Equal($"Processing builds: 0/0{Environment.NewLine}", output.ToString());
    }
}
