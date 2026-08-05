using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

#if METALOOP_UNITASK
using Cysharp.Threading.Tasks;
#endif

namespace MetaLoop.Contracts.Async
{
    /// <summary>
    /// Async primitives used by every MetaLoop system.
    ///
    /// Two backends:
    ///   * METALOOP_UNITASK defined  -> Cysharp UniTask (allocation-free, PlayerLoop-driven). Preferred.
    ///   * default                   -> System.Threading.Tasks.ValueTask driven by Unity's
    ///                                  SynchronizationContext (continuations resume on the main
    ///                                  thread during the player loop).
    ///
    /// Enabling UniTask is deliberately a manual two-step (see docs/ARCHITECTURE.md):
    ///   1. add "UniTask" to the `references` array of each MetaLoop asmdef,
    ///   2. add METALOOP_UNITASK to Scripting Define Symbols.
    /// It is NOT wired through asmdef versionDefines on purpose: a versionDefine would flip the
    /// #if on before the assembly reference exists, breaking the build in the window between.
    ///
    /// Call sites alias the task type per-file so the backend swap is a compile-time no-op:
    ///
    ///     #if METALOOP_UNITASK
    ///     using GameTask = Cysharp.Threading.Tasks.UniTask;
    ///     #else
    ///     using GameTask = System.Threading.Tasks.ValueTask;
    ///     #endif
    /// </summary>
    public static class Yielder
    {
#if METALOOP_UNITASK
        public static UniTask Completed => UniTask.CompletedTask;

        public static UniTask NextFrame(CancellationToken ct) => UniTask.NextFrame(ct);

        public static UniTask Delay(int milliseconds, CancellationToken ct)
            => UniTask.Delay(milliseconds, cancellationToken: ct);

        public static UniTask WaitForAsyncOperation(AsyncOperation op, CancellationToken ct)
            => op.ToUniTask(cancellationToken: ct);

        /// <summary>
        /// Fire-and-forget with guaranteed observation. Never use a bare <c>_ =</c> discard on a
        /// task: an exception on a discarded task is silently swallowed on one backend and raised on
        /// a finalizer thread on the other.
        /// </summary>
        public static void Forget(UniTask task) => task.Forget();

        /// <summary>Already-completed task carrying a result. Allocation-free on both backends.</summary>
        public static UniTask<T> FromResult<T>(T value) => UniTask.FromResult(value);
#else
        public static ValueTask<T> FromResult<T>(T value) => new ValueTask<T>(value);

        public static void Forget(ValueTask task)
        {
            if (task.IsCompletedSuccessfully) return;
            _ = ObserveAsync(task);
        }

        private static async Task ObserveAsync(ValueTask task)
        {
            try
            {
                await task.ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                // Cancellation is a normal outcome for streaming work; not an error.
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
            }
        }
#endif

#if !METALOOP_UNITASK
        public static ValueTask Completed => default;

        public static async ValueTask NextFrame(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            // Unity's SynchronizationContext pumps posted continuations once per frame from the
            // player loop, so this resumes on the main thread on a later frame.
            await Task.Yield();
            ct.ThrowIfCancellationRequested();
        }

        public static async ValueTask Delay(int milliseconds, CancellationToken ct)
        {
            await Task.Delay(milliseconds, ct).ConfigureAwait(true);
        }

        public static ValueTask WaitForAsyncOperation(AsyncOperation op, CancellationToken ct)
        {
            if (op == null) throw new ArgumentNullException(nameof(op));
            if (op.isDone) return default;

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationTokenRegistration reg = default;

            void OnCompleted(AsyncOperation _)
            {
                reg.Dispose();
                tcs.TrySetResult(true);
            }

            if (ct.CanBeCanceled)
            {
                reg = ct.Register(static state => ((TaskCompletionSource<bool>)state).TrySetCanceled(), tcs);
            }

            op.completed += OnCompleted;
            return new ValueTask(tcs.Task);
        }
#endif
    }
}
