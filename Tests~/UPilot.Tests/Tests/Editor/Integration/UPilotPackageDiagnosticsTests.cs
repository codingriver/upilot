using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotPackageDiagnosticsTests
    {
        [Test]
        public void HostedPluginWarningUsesProjectLevelAndKeepsItsFormattedMessage()
        {
            var marker = "plugin-log-" + Guid.NewGuid().ToString("N");
            var received = new List<string>();
            var minimum = Logger.MinLevel;
            var mirror = Logger.LogToUnityConsole;
            void Observe(string message, string stack, LogType type)
            {
                if (message.Contains(marker)) received.Add(message);
            }

            Application.logMessageReceived += Observe;
            try
            {
                Logger.MinLevel = Logger.LogLevel.Error;
                Logger.LogToUnityConsole = false;
                PackageDiagnostics.Log("AssetProbe", LogType.Warning, marker);
                Assert.That(received, Is.Empty);

                Logger.MinLevel = Logger.LogLevel.Warning;
                LogAssert.Expect(LogType.Warning, new Regex("AssetProbe.*" + marker + " 1F"));
                PackageDiagnostics.LogFormat("AssetProbe", LogType.Warning, "{0} {1:X}", marker, 31);
                Assert.That(received.Count, Is.EqualTo(1));
            }
            finally
            {
                Logger.MinLevel = minimum;
                Logger.LogToUnityConsole = mirror;
                Application.logMessageReceived -= Observe;
            }
        }

        [Test]
        public void StandalonePluginRetainsNativeExceptionAndWarningTypes()
        {
            var marker = "plugin-standalone-" + Guid.NewGuid().ToString("N");
            LogAssert.Expect(LogType.Warning, marker);
            PackageDiagnostics.WriteToUnity(LogType.Warning, marker, null);
            LogAssert.Expect(LogType.Exception, new Regex(nameof(InvalidOperationException) + ": " + marker));
            PackageDiagnostics.WriteToUnity(LogType.Exception, "", new InvalidOperationException(marker));
        }
    }
}
