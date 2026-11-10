// Logger.cs -- small append-only log with size-based rotation.
using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace KeyFlow
{
    public static class Logger
    {
        private static readonly object Sync = new object();
        private static string _path;
        private static bool _enabled = true;
        private const long MaxBytes = 2 * 1024 * 1024;

        public static string LogPath { get { return _path; } }
        public static bool Enabled { get { return _enabled; } set { _enabled = value; } }

        public static void Init(string path, bool enabled)
        {
            lock (Sync)
            {
                _path = path;
                _enabled = enabled;
                if (_path == null) return;
                try
                {
                    string dir = Path.GetDirectoryName(_path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                }
                catch { }
            }
        }

        public static void Write(string message)
        {
            if (!_enabled || _path == null) return;
            lock (Sync)
            {
                try
                {
                    FileInfo fi = new FileInfo(_path);
                    if (fi.Exists && fi.Length > MaxBytes)
                    {
                        string bak = _path + ".1";
                        try { if (File.Exists(bak)) File.Delete(bak); File.Move(_path, bak); } catch { }
                    }
                    string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                                  + "  " + message + "\r\n";
                    File.AppendAllText(_path, line, Encoding.UTF8);
                }
                catch { /* logging must never take the app down */ }
            }
        }

        public static void Error(string context, Exception ex)
        {
            Write("ERROR " + context + ": " + (ex == null ? "(null)" : ex.GetType().Name + ": " + ex.Message));
            if (ex != null && ex.StackTrace != null) Write("  " + ex.StackTrace.Replace("\r\n", " | "));
        }
    }
}
