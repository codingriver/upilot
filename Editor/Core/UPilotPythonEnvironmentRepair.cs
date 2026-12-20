// SPDX-License-Identifier: MIT
using System;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot
{
    // File/environment preparation only. The Manager remains the sole service lifecycle owner.
    internal static class UPilotPythonEnvironmentRepair
    {
        internal static async Task<bool> PrepareAsync(string selectedPython,
            Func<string, CancellationToken, Task> validate,
            Func<CancellationToken, Task<string>> prepareManagedEnvironment,
            Action<string> save, Action validateContext, Action<string> progress,
            Action<Exception> reportInvalidEnvironment, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            validateContext();
            progress?.Invoke("检查 Python 环境");
            try
            {
                await validate(selectedPython, token);
            }
            catch (Exception error) when (!(error is OperationCanceledException) &&
                !(error is PythonPreparationUnconfirmedException))
            {
                token.ThrowIfCancellationRequested();
                validateContext();
                reportInvalidEnvironment(error);
                progress?.Invoke("准备 UPilot Python 环境");
                var preparedPython = await prepareManagedEnvironment(token);
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(preparedPython))
                    throw new InvalidOperationException("Python 环境准备未返回可用解释器。");
                progress?.Invoke("验证 Python 环境");
                await validate(preparedPython, token);
                token.ThrowIfCancellationRequested();
                validateContext();
                if (Lifecycle.LifecycleIdentity.SamePath(selectedPython, preparedPython)) return false;
                save(preparedPython);
                return true;
            }
            token.ThrowIfCancellationRequested();
            validateContext();
            return false;
        }
    }
}
