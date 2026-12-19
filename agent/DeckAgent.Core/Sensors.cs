namespace DeckAgent.Core;

/// <summary>
/// One independent source of PC values. It is read on a worker thread with a time limit, so a source that
/// throws or hangs only ever loses its own values. Problems are logged once, not every second.
/// </summary>
public sealed class SensorPart<T>(string name, Func<T> read, TimeSpan? patience = null, TimeSpan? retry = null)
{
    private readonly TimeSpan _patience = patience ?? TimeSpan.FromSeconds(5);
    private readonly TimeSpan _retry = retry ?? TimeSpan.FromSeconds(30);
    private Task<T>? _running;
    private DateTime _started, _retryAt;
    private T? _last;
    private string _logged = "";

    public string Name => name;
    /// <summary>Null while all is well, else "wait" (no answer yet) or "error".</summary>
    public string? Problem { get; private set; }
    /// <summary>Type of the last error. Never the message: that could name files or users.</summary>
    public string? ErrorType { get; private set; }
    public bool Busy => _running is { IsCompleted: false };

    public T? Read()
    {
        var now = DateTime.UtcNow;
        if (_running is null)
        {
            if (now < _retryAt) return default;
            _started = now;
            _running = Task.Run(read);
            // Only a fresh read is waited for; a stuck one must not slow the others down every second.
            try { _running.Wait(TimeSpan.FromMilliseconds(400)); }
            catch (AggregateException) { }
        }
        if (!_running.IsCompleted)
        {
            if (now - _started < _patience && _last is not null) return _last;
            Problem = "wait";
            if (now - _started >= _patience) Report("no answer");
            return default;
        }
        var done = _running;
        _running = null;
        if (done.IsCompletedSuccessfully)
        {
            (Problem, ErrorType, _logged) = (null, null, "");
            return _last = done.Result;
        }
        var error = done.Exception!.GetBaseException();
        (Problem, ErrorType, _last, _retryAt) = ("error", error.GetType().Name, default, now + _retry);
        Report($"{error.GetType().Name}: {error.Message}");
        return default;
    }

    private void Report(string what)
    {
        if (what == _logged) return;
        _logged = what;
        Log.Write($"sensor {name}: {what}");
    }
}
