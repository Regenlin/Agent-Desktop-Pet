using System;
using System.IO;
using System.Text;

namespace AgentPet.Core
{
    /// <summary>Minimal local log: source, event type, instance id, time. Never prompts or content.</summary>
    public static class Log
    {
        private static readonly object Lock = new object();
        public static string FilePath;

        public static void Info(string msg) { Write("INFO", msg); }
        public static void Error(string msg) { Write("ERROR", msg); }

        private static void Write(string level, string msg)
        {
            if (FilePath == null) return;
            lock (Lock)
            {
                try
                {
                    var fi = new FileInfo(FilePath);
                    if (fi.Exists && fi.Length > 1024 * 1024) File.Delete(FilePath);
                    File.AppendAllText(FilePath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + level + " " + msg + "\r\n", Encoding.UTF8);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
