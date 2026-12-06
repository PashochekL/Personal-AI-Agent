/// <summary>Shows a temporary waiting indicator only in an interactive terminal.</summary>
internal sealed class WaitingSpinner : IAsyncDisposable
{
    private static readonly string[] Frames = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"];
    private readonly TextWriter _writer;
    private readonly bool _interactive;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _animation;

    public WaitingSpinner(TextWriter writer, bool interactive)
    {
        _writer = writer;
        _interactive = interactive;
        if (interactive) _animation = AnimateAsync();
        else
        {
            _writer.WriteLine("Дамир отвечает. Ctrl+C — остановить.");
            _animation = Task.CompletedTask;
        }
    }

    private async Task AnimateAsync()
    {
        var frame = 0;
        try
        {
            while (true)
            {
                _writer.Write($"\r\u001b[2K{Frames[frame++ % Frames.Length]} Дамир отвечает");
                _writer.Flush();
                await Task.Delay(120, _stop.Token);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (IOException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _animation;
        if (_interactive)
        {
            try { _writer.Write("\r\u001b[2K"); _writer.Flush(); }
            catch (IOException) { }
        }
        _stop.Dispose();
    }
}
