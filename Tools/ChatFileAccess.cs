namespace SharpAgent.Tools;

internal sealed class ChatFileAccess
{
    readonly object _gate = new();
    readonly AsyncLocal<Run?> _current = new();
    readonly HashSet<Run> _runs = [];
    readonly HashSet<Run> _waiting = [];
    TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Run? _unrestricted;

    public IDisposable Begin()
    {
        var run = new Run(this, _current.Value);
        lock (_gate) _runs.Add(run);
        _current.Value = run;
        return run;
    }

    public void Reserve(string path)
    {
        var owner = _current.Value;
        var full = PathHelper.FinalPath(path);
        lock (_gate)
        {
            if (_unrestricted != null && _unrestricted != owner)
                throw new ToolException("Другой чат выполняет задачу с неограниченным доступом к файлам. Дождитесь её завершения.");
            foreach (var run in _runs)
                if (run != owner && run.Paths.Any(other => PathHelper.IsInside(full, other) || PathHelper.IsInside(other, full)))
                    throw new ToolException($"Файл или папка «{full}» зарезервированы другой задачей. Дождитесь её завершения.");
            owner?.Paths.Add(full);
        }
    }

    public async Task AcquireExclusiveAsync(CancellationToken ct, Action? onWaiting = null)
    {
        var owner = _current.Value;
        if (owner == null) return;
        bool reported = false;
        try
        {
            while (true)
            {
                Task next;
                lock (_gate)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_unrestricted == owner || _unrestricted == null && !_runs.Any(run => run != owner && run.Paths.Count > 0))
                    {
                        _unrestricted = owner;
                        return;
                    }
                    if (owner.Paths.Count > 0 && _waiting.Any(run => run != owner && run.Paths.Count > 0))
                        throw new ToolException("Два чата удерживают изменяемые файлы и ждут общий доступ. Выполните остальные шаги файловыми инструментами.");
                    _waiting.Add(owner);
                    next = _changed.Task;
                }
                if (!reported)
                {
                    reported = true;
                    onWaiting?.Invoke();
                }
                await next.WaitAsync(ct);
            }
        }
        finally { lock (_gate) _waiting.Remove(owner); }
    }

    sealed class Run(ChatFileAccess access, Run? previous) : IDisposable
    {
        public readonly HashSet<string> Paths = new(StringComparer.OrdinalIgnoreCase);

        public void Dispose()
        {
            lock (access._gate)
            {
                access._runs.Remove(this);
                if (access._unrestricted == this) access._unrestricted = null;
                var changed = access._changed;
                access._changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                changed.TrySetResult();
            }
            access._current.Value = previous;
        }
    }
}
