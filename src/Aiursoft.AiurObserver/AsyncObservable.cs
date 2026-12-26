namespace Aiursoft.AiurObserver;

public class AsyncObservable<T> : IAsyncObservable<T>
{
    protected readonly List<IConsumer<T>> Observers = new();
    protected readonly object ObserversEditLock = new();

    public ISubscription Subscribe(IConsumer<T> observer)
    {
        lock (ObserversEditLock)
        {
            if (!Observers.Contains(observer))
            {
                Observers.Add(observer);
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
                if (Observers.Contains(observer))
                {
                    if (!Observers.Remove(observer)) throw new Exception("Failed to remove observer.");
                }
            }
        }
    }

    public void RemoveAllListeners()
    {
        lock (ObserversEditLock)
        {
            Observers.Clear();
        }
    }

    private IConsumer<T>[] SnapshotObservers()
    {
        lock (ObserversEditLock)
        {
            return Observers.ToArray();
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

    private static async Task InvokeAndIsolateAsync(
        IConsumer<T> observer,
        T newEvent,
        Action<Exception>? onError)
    {
        try
        {
            await observer.Consume(newEvent);
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex);
        }
    }

    public Task BroadcastAsync(T newEvent)
    {
        var snapshot = SnapshotObservers();
        if (snapshot.Length == 0)
        {
            return Task.CompletedTask;
        }

        var tasks = new Task[snapshot.Length];
        for (var i = 0; i < snapshot.Length; i++)
        {
            tasks[i] = InvokeObserver(snapshot[i], newEvent);
        }

        return Task.WhenAll(tasks);
    }

    // ReSharper disable once UnusedMember.Global
    public Task BroadcastSafelyAsync(T newEvent, Action<Exception>? onError = null)
    {
        var snapshot = SnapshotObservers();
        if (snapshot.Length == 0)
        {
            return Task.CompletedTask;
        }

        var tasks = new Task[snapshot.Length];
        for (var i = 0; i < snapshot.Length; i++)
        {
            tasks[i] = InvokeAndIsolateAsync(snapshot[i], newEvent, onError);
        }

        return Task.WhenAll(tasks);
    }

    public int GetListenerCount()
    {
        lock (ObserversEditLock)
        {
            return Observers.Count;
        }
    }
}