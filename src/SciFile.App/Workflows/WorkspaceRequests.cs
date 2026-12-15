namespace SciFile.App.Workflows;

// Query and decode cancellation is cooperative. Keep the database available
// until outstanding readers and watcher callbacks have actually returned.
internal sealed class WorkspaceRequests
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _count;
    private bool _closing;

    public IDisposable? TryStart()
    {
        lock (_gate)
        {
            if (_closing) return null;
            _count++;
            return new Request(this);
        }
    }

    public Task CloseAsync()
    {
        lock (_gate)
        {
            _closing = true;
            if (_count == 0) _drained.TrySetResult();
            return _drained.Task;
        }
    }

    private sealed class Request(WorkspaceRequests owner) : IDisposable
    {
        private bool _done;
        public void Dispose()
        {
            lock (owner._gate)
            {
                if (_done) return;
                _done = true;
                if (--owner._count == 0 && owner._closing) owner._drained.TrySetResult();
            }
        }
    }
}
