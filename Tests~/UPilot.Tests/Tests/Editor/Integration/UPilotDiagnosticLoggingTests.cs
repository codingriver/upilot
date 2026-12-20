using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotDiagnosticLoggingTests
    {
        private static string ReadGeneralLog(long offset)
        {
            using var stream = new FileStream(Logger.LogFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(offset, SeekOrigin.Begin);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        [Test]
        public void MaintenanceProcessDetailFollowsWarningThresholdWithConsoleSyncOff()
        {
            var marker = "python-detail-" + Guid.NewGuid().ToString("N");
            var minimum = Logger.MinLevel;
            var mirror = Logger.LogToUnityConsole;
            int count = 0;
            void Observe(string message, string stack, LogType type) { if (message.Contains(marker)) count++; }
            Application.logMessageReceived += Observe;
            try
            {
                Logger.LogToUnityConsole = false;
                foreach (var level in new[] { Logger.LogLevel.Error, Logger.LogLevel.Warning })
                {
                    Logger.MinLevel = level;
                    long offset = File.Exists(Logger.LogFilePath) ? new FileInfo(Logger.LogFilePath).Length : 0;
                    var summary = new System.Text.StringBuilder();
                    if (level == Logger.LogLevel.Warning) LogAssert.Expect(LogType.Warning, new Regex(marker));
                    UPilotStatusWindow.ReportPythonProcessDetails(summary, marker);
                    Assert.That(count, Is.EqualTo(level == Logger.LogLevel.Warning ? 1 : 0));
                    Assert.That(File.Exists(Logger.LogFilePath) && ReadGeneralLog(offset).Contains(marker), Is.EqualTo(level == Logger.LogLevel.Warning));
                    Assert.That(summary.ToString(), Does.Contain("Warning"));
                }
            }
            finally
            {
                Application.logMessageReceived -= Observe;
                Logger.MinLevel = minimum; Logger.LogToUnityConsole = mirror;
            }
        }

        [Test]
        public void AuxiliaryStartupHonorsTheSavedLevelAndConsoleSwitch()
        {
            string marker = "aux-log-" + Guid.NewGuid().ToString("N");
            string dir = Path.Combine(Path.GetTempPath(), marker);
            Directory.CreateDirectory(dir);
            string project = Path.Combine(dir, "project.json"), user = Path.Combine(dir, "user.json");
            int count = 0;
            void Observe(string message, string stack, LogType type) { if (message == marker) count++; }
            Application.logMessageReceived += Observe;
            try
            {
                foreach (Logger.LogLevel minimum in Enum.GetValues(typeof(Logger.LogLevel)))
                foreach (bool mirror in new[] { false, true })
                {
                    File.WriteAllText(project, "{\"outputs\":{\"logLevel\":\"" + minimum + "\"}}");
                    File.WriteAllText(user, "{\"logToUnityConsole\":" + (mirror ? "true" : "false") + "}");
                    count = 0;
                    UPilotEditorProcess.LogAuxiliaryStartup(marker, project, user);
                    Assert.That(count, Is.EqualTo(mirror && minimum <= Logger.LogLevel.Info ? 1 : 0));
                }
            }
            finally { Application.logMessageReceived -= Observe; Directory.Delete(dir, true); }
        }

        [Test]
        public void FileAndConsoleRespectEachAcceptedThreshold()
        {
            var previousMinimum = Logger.MinLevel;
            var previousMirror = Logger.LogToUnityConsole;
            var marker = "UPILOT_LOG_MATRIX_" + Guid.NewGuid().ToString("N");
            var observed = new List<LogType>();
            void Observe(string message, string stack, LogType type)
            {
                if (message.Contains(marker)) observed.Add(type);
            }
            Application.logMessageReceived += Observe;
            try
            {
                foreach (Logger.LogLevel minimum in Enum.GetValues(typeof(Logger.LogLevel)))
                foreach (bool mirror in new[] { false, true })
                foreach (Logger.LogLevel level in Enum.GetValues(typeof(Logger.LogLevel)))
                {
                    // Deliberately make the live project disagree with the accepted Flow level.
                    Logger.MinLevel = minimum == Logger.LogLevel.Debug ? Logger.LogLevel.Exception : Logger.LogLevel.Debug;
                    Logger.LogToUnityConsole = mirror;
                    var token = $"{marker}/{minimum}/{mirror}/{level}";
                    var fileInfo = new FileInfo(Logger.LogFilePath);
                    var offset = fileInfo.Exists ? fileInfo.Length : 0;
                    bool file = level >= minimum;
                    bool console = level >= Logger.LogLevel.Error || file && (mirror || level == Logger.LogLevel.Warning);
                    var type = level == Logger.LogLevel.Exception ? LogType.Exception :
                        level == Logger.LogLevel.Error ? LogType.Error : level == Logger.LogLevel.Warning ? LogType.Warning : LogType.Log;
                    observed.Clear();
                    if (console) LogAssert.Expect(type, new Regex(Regex.Escape(token)));
                    Exception cause = null;
                    if (level == Logger.LogLevel.Exception)
                    {
                        try { throw new IOException("original matrix exception"); }
                        catch (IOException original) { cause = original; }
                    }
                    Logger.WriteDiagnostic(level, "Flow", token, minimum, cause, scope: token);
                    Assert.That(observed.Count, Is.EqualTo(console ? 1 : 0), token);
                    if (console) Assert.That(observed[0], Is.EqualTo(type), token);
                    var appended = File.Exists(Logger.LogFilePath) ? ReadGeneralLog(offset) : "";
                    Assert.That(appended.Contains(token), Is.EqualTo(file), token);
                    if (cause != null) Assert.That(appended, Does.Contain(cause.ToString()));
                    Logger.CloseDiagnostics(token);
                }
            }
            finally
            {
                Application.logMessageReceived -= Observe;
                Logger.MinLevel = previousMinimum;
                Logger.LogToUnityConsole = previousMirror;
            }
        }

        [Test]
        public void FirstIsImmediateAndRepeatsAreCountedWithoutQuietPollingNoise()
        {
            long now = 0;
            var output = new List<string>();
            var buffer = new Logger.DiagnosticBuffer((message, type, file) => output.Add(message), () => now);
            buffer.Report("failure", "original", LogType.Error);
            for (int i = 0; i < 17; i++) buffer.Report("failure", "original", LogType.Error);
            Assert.That(output, Is.EqualTo(new[] { "original" }));
            now = 10000; buffer.Poll();
            Assert.That(output.Count, Is.EqualTo(2));
            Assert.That(output[1], Does.Contain("count=17"));
            now = 20000; buffer.Poll();
            Assert.That(output.Count, Is.EqualTo(2));
            now = 70000; buffer.Poll();
            Assert.That(buffer.Count, Is.Zero);
        }

        [Test]
        public void RepeatedErrorUsesTheNewFileThreshold()
        {
            var destinations = new List<bool>();
            var buffer = new Logger.DiagnosticBuffer((message, type, file) => destinations.Add(file), () => 0);
            buffer.Report("fault", "same cause", LogType.Error, file: false);
            buffer.Report("fault", "same cause", LogType.Error, file: false);
            buffer.Report("fault", "same cause", LogType.Error, file: true);
            // The pending console-only count keeps its original destination. The first
            // newly eligible occurrence is immediately visible in the file.
            Assert.That(destinations, Is.EqualTo(new[] { false, false, true }));
        }















    }
}
