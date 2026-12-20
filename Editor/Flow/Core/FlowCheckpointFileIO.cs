using System;
using System.IO;

namespace CodingRiver.UPilot.Flow.Core
{
    internal interface IFlowCheckpointFileIO
    {
        FileAttributes GetAttributes(string path);
        Stream OpenRead(string path);
        Stream CreateNew(string path);
        void CreateDirectory(string path);
        void FlushToDisk(Stream stream);
        void Replace(string temporary, string target);
        void Move(string temporary, string target);
    }

    internal sealed class FlowCheckpointPhysicalFileIO : IFlowCheckpointFileIO
    {
        public FileAttributes GetAttributes(string path) => File.GetAttributes(path);
        public Stream OpenRead(string path) => new FileStream(FlowFileStreamPath.ForIO(path), FileMode.Open, FileAccess.Read, FileShare.Read);
        public Stream CreateNew(string path) => new FileStream(FlowFileStreamPath.ForIO(path), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        public void CreateDirectory(string path) => Directory.CreateDirectory(path);
        public void FlushToDisk(Stream stream)
        {
            if (!(stream is FileStream file)) throw new ArgumentException("A physical FileStream is required.", nameof(stream));
            file.Flush(true);
        }
        public void Replace(string temporary, string target) => File.Replace(temporary, target, null);
        public void Move(string temporary, string target) => File.Move(temporary, target);
    }
}
