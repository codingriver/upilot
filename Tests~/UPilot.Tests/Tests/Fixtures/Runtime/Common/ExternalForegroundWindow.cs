#if UNITY_EDITOR_WIN
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot.Tests
{
    /// <summary>A test-owned non-Unity process/window, with one fixed lifetime including cleanup.</summary>
    public sealed class ExternalForegroundWindow
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private Process _process;
        private long _handle;
        public IntPtr Handle => new IntPtr(Interlocked.Read(ref _handle));
        public int ProcessId => _process.Id;
        private int RemainingMs => Math.Max(0, 45000 - (int)_clock.ElapsedMilliseconds);
        public void Guard()
        {
            if (RemainingMs <= 3000) throw new TimeoutException("External focus fixture exhausted its original action budget.");
            if (_process == null || _process.HasExited) throw new InvalidOperationException("External focus fixture process exited.");
        }
        public static async Task<ExternalForegroundWindow> CreateAsync()
        {
            var fixture = new ExternalForegroundWindow();
            try
            {
                // A normal, explicitly test-owned WinForms window; no injected keys or third-party app.
                string script = @"
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
$form = New-Object System.Windows.Forms.Form
$form.Text = 'UPilot external focus acceptance'
$form.StartPosition = 'Manual'
$form.Location = New-Object System.Drawing.Point(20,20)
$form.Size = New-Object System.Drawing.Size(320,120)
$form.ShowInTaskbar = $false
$form.Add_Shown({ [Console]::Out.WriteLine($form.Handle.ToInt64()); [Console]::Out.Flush() })
$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = 40000
$timer.Add_Tick({ $form.Close() })
$timer.Start()
try { [System.Windows.Forms.Application]::Run($form) }
finally { $timer.Dispose(); $form.Dispose() }
";
                var start = new ProcessStartInfo {
                    FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell/v1.0/powershell.exe"),
                    Arguments = "-NoProfile -NonInteractive -STA -WindowStyle Hidden -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)),
                    UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true
                };
                await Task.Run(() => {
                    var process = new Process { StartInfo = start };
                    process.OutputDataReceived += (_, e) => {
                        if (long.TryParse(e.Data, out long value) && value != 0) Interlocked.Exchange(ref fixture._handle, value);
                    };
                    if (!process.Start()) { process.Dispose(); throw new InvalidOperationException("External focus helper did not start."); }
                    fixture._process = process;
                    process.BeginOutputReadLine();
                });
                while (fixture.Handle == IntPtr.Zero) { fixture.Guard(); await Task.Delay(20); }
                fixture.RequireIdentity(); return fixture;
            }
            catch
            {
                try { await fixture.CloseAsync(); }
                catch (Exception cleanupError) { UnityEngine.Debug.LogException(cleanupError); }
                throw;
            }
        }
        private void RequireIdentity()
        {
            Guard();
            if (!IsWindow(Handle) || GetWindowThreadProcessId(Handle, out uint processId) == 0
                || processId != ProcessId || processId == GetCurrentProcessId())
                throw new InvalidOperationException("External focus helper window identity changed.");
        }
        public void Activate()
        {
            RequireIdentity();
            SetForegroundWindow(Handle);
            RequireForeground();
        }
        public void RequireForeground()
        {
            RequireIdentity();
            if (GetForegroundWindow() != Handle) throw new InvalidOperationException("The test-owned non-Unity window is not actually foreground.");
        }
        public async Task CloseAsync()
        {
            var process = _process;
            if (process == null) return;
            try
            {
                if (!process.HasExited && Handle != IntPtr.Zero) PostMessage(Handle, 0x0010, IntPtr.Zero, IntPtr.Zero);
                await Task.Run(() => {
                    if (process.HasExited) return;
                    if (process.WaitForExit(Math.Min(1000, RemainingMs))) return;
                    // Kill only this exact child object if the owned WM_CLOSE did not complete.
                    process.Kill();
                    if (!process.WaitForExit(RemainingMs)) throw new TimeoutException("External focus helper cleanup remains unverified.");
                });
            }
            finally { process.Dispose(); _process = null; }
        }
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentProcessId();
    }
}
#endif
