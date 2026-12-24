namespace CasCap.Commands;

/// <summary>Writes ordered, bounded progress updates for parallel work.</summary>
internal sealed class ProgressReporter
{
    private readonly TextWriter _output;
    private readonly string _operation;
    private readonly int _total;
    private readonly int _interval;
    private readonly Lock _lock = new();
    private int _completed;

    /// <summary>Starts reporting an operation with the given number of items.</summary>
    public ProgressReporter(TextWriter output, string operation, int total)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(total);
        _output = output;
        _operation = operation;
        _total = total;
        _interval = Math.Max(1, total / 10);
        _output.WriteLine($"{_operation}: 0/{_total}");
    }

    /// <summary>Records one completed item and writes a periodic or final update.</summary>
    public void Advance()
    {
        lock (_lock)
        {
            if (_completed >= _total)
                throw new InvalidOperationException("Progress cannot exceed the number of items.");

            _completed++;
            if (_completed == _total || _completed % _interval == 0)
                _output.WriteLine($"{_operation}: {_completed}/{_total}");
        }
    }
}
