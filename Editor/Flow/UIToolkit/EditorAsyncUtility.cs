using System.Threading;
using System.Threading.Tasks;
using UnityEditor;

namespace CodingRiver.UPilot.Flow
{
    public static class EditorAsyncUtility
    {
        public static Task NextFrameAsync(CancellationToken cancellationToken)
        {
            return DelayAsync(16, cancellationToken);
        }

        public static Task DelayAsync(int delayMs, CancellationToken cancellationToken)
        {
            var tcs = new TaskCompletionSource<bool>();
            double startedAt = EditorApplication.timeSinceStartup;

            void Tick()
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    EditorApplication.update -= Tick;
                    tcs.TrySetCanceled(cancellationToken);
                    return;
                }

                double elapsedMs = (EditorApplication.timeSinceStartup - startedAt) * 1000d;
                if (elapsedMs < delayMs)
                {
                    return;
                }

                EditorApplication.update -= Tick;
                tcs.TrySetResult(true);
            }

            EditorApplication.update += Tick;
            return tcs.Task;
        }
    }
}
