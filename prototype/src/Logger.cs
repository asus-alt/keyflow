// Logger.cs -- small append-only log with size-based rotation.
//
// v0.15: writing is ASYNCHRONOUS.  The keyboard hook used to call
// File.AppendAllText for every word; a slow antivirus/disk could hold the
// callback past the Windows LowLevelHooksTimeout and Windows would silently
// unhook KeyFlow.  Write() now only formats and enqueues the line; a background
// worker thread appends batches to the file.  Call Flush() before reading the
// log in tests and on shutdown.
//
// v0.15: optional redaction of quoted text (config redactText).  With
// RedactText=true every '...' / "..." fragment is replaced by <redacted:N>;
// metadata (app, layout, diff, reason, counters, lengths) stays readable.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace KeyFlow
{
    public static class Logger
    {
        private static readonly object Sync = new object();
        private static string _path;
        private static bool _enabled = true;
        private static bool _redactText;
        private const long MaxBytes = 2 * 1024 * 1024;
        /// <summary>Upper bound of the in-memory queue: the hook never blocks. When the
        /// queue is full the OLDEST lines are dropped (newest diagnostics win).</summary>
        private const int MaxQueuedLines = 8192;

        private static readonly Queue<string> Queue = new Queue<string>();
        private static Thread _worker;
        private static bool _writing;
        private static long _dropped;
        private static readonly Regex Quoted = new Regex("\"[^\"]*\"|'[^']*'", RegexOptions.Compiled);

        public static string LogPath { get { lock (Sync) return _path; } }
        public static bool Enabled
        {
            get { lock (Sync) return _enabled; }
            set { lock (Sync) _enabled = value; }
        }

        /// <summary>v0.15: replace every quoted text fragment with &lt;redacted:N&gt;.</summary>
        public static bool RedactText
        {
            get { lock (Sync) return _redactText; }
            set { lock (Sync) _redactText = value; }
        }

        public static void Init(string path, bool enabled)
        {
            lock (Sync)
            {
                DrainLocked();            // whatever was queued goes to the OLD path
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

        /// <summary>Enqueue one line. Never touches the disk, never blocks on I/O.</summary>
        public static void Write(string message)
        {
            if (message == null) return;
            lock (Sync)
            {
                if (!_enabled || _path == null) return;
                string text = _redactText ? Redact(message) : message;
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                              + "  " + text + "\r\n";
                if (Queue.Count >= MaxQueuedLines)
                {
                    Queue.Dequeue();
                    _dropped++;
                }
                Queue.Enqueue(line);
                if (_worker == null)
                {
                    _worker = new Thread(new ThreadStart(WorkerLoop));
                    _worker.IsBackground = true;
                    _worker.Name = "KeyFlow-log";
                    _worker.Start();
                }
                Monitor.PulseAll(Sync);
            }
        }

        public static void Error(string context, Exception ex)
        {
            Write("ERROR " + context + ": " + (ex == null ? "(null)" : ex.GetType().Name + ": " + ex.Message));
            if (ex != null && ex.StackTrace != null) Write("  " + ex.StackTrace.Replace("\r\n", " | "));
        }

        /// <summary>Block until every queued line has been written. Safe to call from any
        /// thread except the logger worker itself. Never throws, never waits forever.</summary>
        public static void Flush()
        {
            lock (Sync) DrainLocked();
        }

        private static void DrainLocked()
        {
            if (_worker == null) return;
            long start = Stopwatch.GetTimestamp();
            while (Queue.Count > 0 || _writing)
            {
                long elapsed = (Stopwatch.GetTimestamp() - start) * 1000 / Stopwatch.Frequency;
                if (elapsed > 3000) break;
                Monitor.Wait(Sync, (int)(3000 - elapsed));
            }
        }

        private static string Redact(string message)
        {
            return Quoted.Replace(message, delegate(Match m)
            {
                string s = m.Value;
                if (s.Length < 2) return s;
                return s[0] + "<redacted:" + (s.Length - 2).ToString(CultureInfo.InvariantCulture) + ">" + s[s.Length - 1];
            });
        }

        private static void WorkerLoop()
        {
            while (true)
            {
                List<string> batch = new List<string>();
                string path;
                lock (Sync)
                {
                    while (Queue.Count == 0) Monitor.Wait(Sync);
                    if (_dropped > 0)
                    {
                        batch.Add(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                                  + "  logger: queue overflow, " + _dropped + " oldest line(s) dropped\r\n");
                        _dropped = 0;
                    }
                    while (Queue.Count > 0) batch.Add(Queue.Dequeue());
                    path = _path;
                    _writing = true;
                }
                try { if (path != null) WriteBatch(path, batch); }
                catch { /* logging must never take the app down */ }
                lock (Sync)
                {
                    _writing = false;
                    if (Queue.Count == 0) Monitor.PulseAll(Sync);
                }
            }
        }

        private static void WriteBatch(string path, List<string> lines)
        {
            if (lines.Count == 0) return;
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                FileInfo fi = new FileInfo(path);
                if (fi.Exists && fi.Length > MaxBytes)
                {
                    string bak = path + ".1";
                    try { if (File.Exists(bak)) File.Delete(bak); File.Move(path, bak); } catch { }
                }
                StringBuilder sb = new StringBuilder();
                for (int i = 0; i < lines.Count; i++) sb.Append(lines[i]);
                byte[] bytes = Encoding.UTF8.GetBytes(sb.ToString());
                using (FileStream fs = new FileStream(path, FileMode.Append, FileAccess.Write,
                                                      FileShare.ReadWrite | FileShare.Delete))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush();
                }
            }
            catch { }
        }
    }
}