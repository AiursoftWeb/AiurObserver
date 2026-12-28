namespace Aiursoft.AiurObserver;

public class AsyncObservable<T> : IAsyncObservable<T>
{
    protected readonly List<IConsumer<T>> Observers = new();
    protected readonly object ObserversEditLock = new();
    private IConsumer<T>[] _observerSnapshot = [];

    public ISubscription Subscribe(IConsumer<T> observer)
    {
        lock (ObserversEditLock)
        {
            if (!Observers.Contains(observer))
            {
                Observers.Add(observer);
                Volatile.Write(ref _observerSnapshot, Observers.ToArray());
            }
            else
            {
                throw new Exception("This observer is already subscribed!");
            }
        }

        return new Subscription(Unsubscribe);

        void Unsubscribe()
        {
            lock (ObserversEditLock)
            {
                if (Observers.Remove(observer))
                {
                    Volatile.Write(ref _observerSnapshot, Observers.Count == 0 ? [] : Observers.ToArray());
                }
            }
        }
    }

    public void RemoveAllListeners()
    {
        lock (ObserversEditLock)
        {
            Observers.Clear();
            Volatile.Write(ref _observerSnapshot, []);
        }
    }

    private static Task InvokeObserver(IConsumer<T> observer, T newEvent)
    {
        try
        {
            return observer.Consume(newEvent);
        }
        catch (Exception ex)
        {
            return Task.FromException(ex);
        }
    }

    private static async Task AwaitAndIsolateAsync(Task task, Action<Exception>? onError)
    {
        try
        {
            await task;
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex);
        }
    }

    public Task BroadcastAsync(T newEvent)
    {
        var snapshot = ReadSnapshot();
        if (snapshot.Length == 0)
        {
            return Task.CompletedTask;
        }

        if (snapshot.Length == 1)
        {
            return InvokeObserver(snapshot[0], newEvent);
        }

        List<Task>? pending = null;
        for (var i = 0; i < snapshot.Length; i++)
        {
            var task = InvokeObserver(snapshot[i], newEvent);
            if (!task.IsCompletedSuccessfully)
            {
                pending ??= new List<Task>(snapshot.Length - i);
                pending.Add(task);
            }
        }

        if (pending == null)
        {
            return Task.CompletedTask;
        }

        return pending.Count == 1 ? pending[0] : Task.WhenAll(pending);
    }

    // ReSharper disable once UnusedMember.Global
    public Task BroadcastSafelyAsync(T newEvent, Action<Exception>? onError = null)
    {
        var snapshot = ReadSnapshot();
        if (snapshot.Length == 0)
        {
            return Task.CompletedTask;
        }

        List<Task>? pending = null;
        for (var i = 0; i < snapshot.Length; i++)
        {
            Task task;
            try
            {
                task = snapshot[i].Consume(newEvent);
            }
            catch (Exception ex)
            {
                onError?.Invoke(ex);
                continue;
            }

            if (!task.IsCompletedSuccessfully)
            {
                pending ??= new List<Task>(snapshot.Length - i);
                pending.Add(AwaitAndIsolateAsync(task, onError));
            }
        }

        if (pending == null)
        {
            return Task.CompletedTask;
        }

        return pending.Count == 1 ? pending[0] : Task.WhenAll(pending);
    }

    public int GetListenerCount()
    {
        return ReadSnapshot().Length;
    }

    // Copy-on-write snapshot: writes are serialized by ObserversEditLock; reads are lock-free.
    // ReSharper disable once InconsistentlySynchronizedField
    private IConsumer<T>[] ReadSnapshot() => Volatile.Read(ref _observerSnapshot);
}