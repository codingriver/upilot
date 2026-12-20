using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Current plan hashing and atomic file writes; execution checkpoints use FlowCheckpointFileStore.</summary>
    public static class FlowStepRunStore
    {
        public static string Hash(FlowStepPlan plan, int gizmosPolicyVersion, IFlowPersistenceCodec codec)
        {
            if (codec == null) throw new ArgumentNullException(nameof(codec));
            return HashText(codec.SerializePlanHashProjection(plan, gizmosPolicyVersion));
        }
        public static string HashText(string value)
        {
            using var sha = SHA256.Create();
            return string.Concat(sha.ComputeHash(Encoding.UTF8.GetBytes(value)).Select(b => b.ToString("x2")));
        }
        public static void SaveJson(string path, string json)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temporary = path + ".tmp";
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
    }
}
