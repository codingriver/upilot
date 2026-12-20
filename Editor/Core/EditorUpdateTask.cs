// SPDX-License-Identifier: MIT
using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using UnityEditor;

namespace CodingRiver.UPilot
{
    // Enter from the Editor thread. During background PlayMode the Editor can still
    // process updates while the Player stops draining UnitySynchronizationContext.
    internal static class EditorUpdateTask
    {
        internal static Completion OnEditorUpdate(this Task task) => new(task);
        internal static Completion<T> OnEditorUpdate<T>(this Task<T> task) => new(task);

        internal sealed class ReloadException : OperationCanceledException
        {
            internal ReloadException() : base("Editor domain is reloading.") { }
        }

        internal abstract class CompletionBase : INotifyCompletion
        {
            private readonly Task _task;
            private Action _continuation;
            private bool _reloading;

            protected CompletionBase(Task task) => _task = task;
            public bool IsCompleted => _task.IsCompleted;

            public void OnCompleted(Action continuation)
            {
                _continuation = continuation;
                EditorApplication.update += Tick;
                AssemblyReloadEvents.beforeAssemblyReload += Interrupt;
            }

            private void Tick()
            {
                if (_task.IsCompleted) Resume();
            }

            private void Interrupt()
            {
                _reloading = true;
                Resume();
            }

            private void Resume()
            {
                var continuation = _continuation;
                if (continuation == null) return;
                _continuation = null;
                EditorApplication.update -= Tick;
                AssemblyReloadEvents.beforeAssemblyReload -= Interrupt;
                continuation();
            }

            protected Task CompletedTask()
            {
                if (_reloading) throw new ReloadException();
                if (!_task.IsCompleted) throw new InvalidOperationException("Editor task is still running.");
                return _task;
            }
        }

        internal sealed class Completion : CompletionBase
        {
            internal Completion(Task task) : base(task) { }
            public Completion GetAwaiter() => this;
            public void GetResult() => CompletedTask().GetAwaiter().GetResult();
        }

        internal sealed class Completion<T> : CompletionBase
        {
            internal Completion(Task<T> task) : base(task) { }
            public Completion<T> GetAwaiter() => this;
            public T GetResult() => ((Task<T>)CompletedTask()).GetAwaiter().GetResult();
        }
    }
}
