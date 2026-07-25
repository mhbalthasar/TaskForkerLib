// Copyright (c) 2026 Balthasar
// Author: Balthasar
// Licensed under the Apache License, Version 2.0 (Apache-2.0).

namespace TaskForkerLib.Guardian;

internal sealed class GuardianEventDispatcher
{
    private readonly object _gate = new();
    private readonly Dictionary<Delegate, Task> _handlerTails = new();

    public void Dispatch(EventHandler? handlers, object sender, string eventName)
    {
        if (handlers == null)
            return;
        foreach (EventHandler handler in handlers.GetInvocationList())
            Queue(handler, () => handler(sender, EventArgs.Empty), eventName);
    }

    public void Dispatch<T>(EventHandler<T>? handlers, object sender, T args, string eventName)
    {
        if (handlers == null)
            return;
        foreach (EventHandler<T> handler in handlers.GetInvocationList())
            Queue(handler, () => handler(sender, args), eventName);
    }

    public static void QueueCritical(Action action, string operationName)
    {
        var thread = new Thread(() => InvokeSafely(action, operationName))
        {
            IsBackground = true,
            Name = $"TaskForker-{operationName}",
        };
        thread.Start();
    }

    private void Queue(Delegate handler, Action action, string eventName)
    {
        Task next;
        lock (_gate)
        {
            var previous = _handlerTails.GetValueOrDefault(handler, Task.CompletedTask);
            next = previous.ContinueWith(
                _ => InvokeSafely(action, eventName),
                CancellationToken.None,
                TaskContinuationOptions.DenyChildAttach,
                TaskScheduler.Default);
            _handlerTails[handler] = next;
        }

        _ = next.ContinueWith(
            completed => RemoveCompletedTail(handler, completed),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void RemoveCompletedTail(Delegate handler, Task completed)
    {
        lock (_gate)
        {
            if (_handlerTails.TryGetValue(handler, out var current) && ReferenceEquals(current, completed))
                _handlerTails.Remove(handler);
        }
    }

    private static void InvokeSafely(Action action, string operationName)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[TaskForker] {operationName} handler failed: {ex.Message}");
        }
    }
}
