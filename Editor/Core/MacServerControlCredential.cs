// SPDX-License-Identifier: MIT
#if UNITY_EDITOR_OSX
using System;
using System.Diagnostics;
using System.Security.Cryptography;
using UnityEditor;

namespace CodingRiver.UPilot
{
    // The launch receipt contains only the opaque reference. SessionState survives a
    // scripting-domain reload in this Editor and is cleared when the Editor exits.
    internal static class MacServerControlCredential
    {
        private const string Prefix = "UPilot.ServerControl.";
        internal static string Configure(ProcessStartInfo child)
        {
            var bytes = new byte[32];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
            var secret = BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
            var key = Guid.NewGuid().ToString("N");
            SessionState.SetString(Prefix + key, secret);
            child.EnvironmentVariables["UPILOT_CONTROL_TOKEN"] = secret;
            return key;
        }

        internal static string Get(string key) => Guid.TryParseExact(key, "N", out _)
            ? SessionState.GetString(Prefix + key, "") : "";

        internal static void Forget(string key)
        {
            if (Guid.TryParseExact(key, "N", out _)) SessionState.EraseString(Prefix + key);
        }
    }
}
#endif
