namespace WhiteSands.AgentPlayer.Worlds;

/// <summary>
/// Runs one piece of World code at a time, on the context World was constructed on, or on the
/// thread pool when there was none. An await inside World resumes here, so World and the bodies
/// it moves never run on two threads at once.
/// </summary>
internal sealed class WorldContext : SynchronizationContext
{
    private readonly SynchronizationContext? _inner;
    private readonly object _gate = new();
    private readonly Queue<(SendOrPostCallback Callback, object? State)> _posted = new();
    private bool _draining;

    public WorldContext(SynchronizationContext? inner)
    {
        _inner = inner is WorldContext world ? world._inner : inner;
    }

    public override void Post(SendOrPostCallback callback, object? state)
    {
        if (_inner == null)
        {
            // The thread pool keeps no order, so one worker at a time empties the queue.
            lock (_posted)
            {
                _posted.Enqueue((callback, state));
                if (_draining)
                {
                    return;
                }

                _draining = true;
            }

            ThreadPool.QueueUserWorkItem(_ => Drain());
        }
        else
        {
            _inner.Post(_ => Send(callback, state), null);
        }
    }

    public override void Send(SendOrPostCallback callback, object? state) => Run(() =>
    {
        callback(state);
        return true;
    });

    public override SynchronizationContext CreateCopy() => this;

    private void Drain()
    {
        while (true)
        {
            (SendOrPostCallback Callback, object? State) next;
            lock (_posted)
            {
                if (_posted.Count == 0)
                {
                    _draining = false;
                    return;
                }

                next = _posted.Dequeue();
            }

            Send(next.Callback, next.State);
        }
    }

    /// <summary>Run a call from the game's own thread.</summary>
    public T Run<T>(Func<T> call)
    {
        lock (_gate)
        {
            var previous = Current;
            SetSynchronizationContext(this);
            try
            {
                return call();
            }
            finally
            {
                SetSynchronizationContext(previous);
            }
        }
    }

    /// <summary>Run a call that may arrive on any thread, such as a tool call.</summary>
    public Task<T> InvokeAsync<T>(Func<T> call)
    {
        var source = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Complete(object? state)
        {
            try
            {
                source.TrySetResult(call());
            }
            catch (Exception error)
            {
                source.TrySetException(error);
            }
        }

        if (_inner == null || Current == _inner)
        {
            Send(Complete, null);
        }
        else
        {
            Post(Complete, null);
        }

        return source.Task;
    }
}
