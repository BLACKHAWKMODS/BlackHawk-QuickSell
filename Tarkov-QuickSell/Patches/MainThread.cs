using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace QuickSell.Patches
{
    /// <summary>
    /// SPT 5.0 runs the game on IL2CPP and does not provide a usable synchronization context
    /// to BepInEx plugin continuations. This context is installed and pumped by QuickSellRunner.
    /// </summary>
    internal sealed class MainThreadContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object State)> _queue =
            new ConcurrentQueue<(SendOrPostCallback, object)>();
        private readonly int _threadId = Environment.CurrentManagedThreadId;

        public override void Post(SendOrPostCallback d, object state)
        {
            if (d != null)
                _queue.Enqueue((d, state));
        }

        public override void Send(SendOrPostCallback d, object state)
        {
            if (Environment.CurrentManagedThreadId == _threadId)
            {
                d?.Invoke(state);
                return;
            }

            using (var done = new ManualResetEventSlim())
            {
                Exception error = null;
                Post(_ =>
                {
                    try { d?.Invoke(state); }
                    catch (Exception ex) { error = ex; }
                    finally { done.Set(); }
                }, null);

                done.Wait();
                if (error != null)
                    throw new AggregateException(error);
            }
        }

        public override SynchronizationContext CreateCopy() => this;

        public void Pump()
        {
            int count = _queue.Count;
            while (count-- > 0 && _queue.TryDequeue(out var item))
            {
                try { item.Callback(item.State); }
                catch (Exception ex) { Plugin.LogSource?.LogError($"QuickSell main-thread callback failed: {ex}"); }
            }
        }
    }

    /// <summary>
    /// Bridges IL2CPP tasks to managed tasks without running game-object work on a worker thread.
    /// </summary>
    internal static class MainThread
    {
        private static MainThreadContext _context;
        private static readonly ConcurrentQueue<Action> EarlyActions = new();
        private static readonly List<Action> Polls = new();

        public static void Post(Action action)
        {
            if (action == null) return;

            var context = _context;
            if (context == null)
                EarlyActions.Enqueue(action);
            else
                context.Post(_ => action(), null);
        }

        public static void Pump()
        {
            if (_context == null)
                _context = new MainThreadContext();

            if (SynchronizationContext.Current != _context)
                SynchronizationContext.SetSynchronizationContext(_context);

            while (EarlyActions.TryDequeue(out var action))
                _context.Post(_ => action(), null);

            // Poll only the tasks that were already waiting at the start of this frame.
            // An unfinished poll re-adds itself for the next frame.
            for (int i = Polls.Count - 1; i >= 0; i--)
            {
                var poll = Polls[i];
                Polls.RemoveAt(i);
                poll();
            }

            _context.Pump();
        }

        public static Task<T> Await<T>(Il2CppSystem.Threading.Tasks.Task<T> task)
        {
            if (task == null)
                return Task.FromException<T>(new InvalidOperationException("SPT returned no task"));

            var source = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

            void Poll()
            {
                try
                {
                    if (!task.IsCompleted)
                    {
                        Polls.Add(Poll);
                        return;
                    }

                    if (task.IsFaulted)
                        source.TrySetException(new InvalidOperationException("SPT trader price request failed"));
                    else if (task.IsCanceled)
                        source.TrySetCanceled();
                    else
                        source.TrySetResult(task.Result);
                }
                catch (Exception ex)
                {
                    source.TrySetException(ex);
                }
            }

            Poll();
            return source.Task;
        }
    }
}
