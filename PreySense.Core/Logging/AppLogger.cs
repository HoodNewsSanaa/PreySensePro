using System;
using System.IO;

namespace PreySense
{
    public static class AppLogger
    {
        public static readonly string LogPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "debug.log");
        private static readonly string FallbackLogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PreySense", "debug.log");
        private static readonly object LockObj = new();
        private static StreamWriter? _writer;
        private static string _activeLogPath = LogPath;

        /// <summary>Fork: past this size the log moves to debug.old.log (one older file is kept) and starts afresh.</summary>
        internal const long MaxLogBytes = 1024 * 1024;
        private static int _linesSinceSizeCheck;

        public static void Log(string message)
        {
            if (!IsError(message))
                return;
            Write(message);
        }

        public static void Error(string message) => Write(message);

        private static bool IsError(string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return false;

            return message.Contains("error", StringComparison.OrdinalIgnoreCase)
                || message.Contains("fail", StringComparison.OrdinalIgnoreCase)
                || message.Contains("exception", StringComparison.OrdinalIgnoreCase);
        }

        private static void Write(string message)
        {
            if (string.IsNullOrEmpty(message))
                return;

            lock (LockObj)
            {
                try
                {
                    string logLine = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}";
                    if (_writer == null)
                    {
                        try
                        {
                            _writer = new StreamWriter(new FileStream(_activeLogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), System.Text.Encoding.UTF8)
                            {
                                AutoFlush = true
                            };
                        }
                        catch (UnauthorizedAccessException)
                        {
                            string? dir = Path.GetDirectoryName(FallbackLogPath);
                            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                            _activeLogPath = FallbackLogPath;
                            _writer = new StreamWriter(new FileStream(_activeLogPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), System.Text.Encoding.UTF8)
                            {
                                AutoFlush = true
                            };
                        }
                    }
                    _writer.WriteLine(logLine);
                    System.Diagnostics.Debug.WriteLine(logLine);
                    if (++_linesSinceSizeCheck >= 50 || _writer.BaseStream.Length > MaxLogBytes)
                    {
                        _linesSinceSizeCheck = 0;
                        if (_writer.BaseStream.Length > MaxLogBytes) RotateLocked();
                    }
                }
                catch
                {
                    try { _writer?.Dispose(); } catch { }
                    _writer = null;
                }
            }
        }

        /// <summary>Fork: keeps the log from growing without end: the current one becomes debug.old.log.</summary>
        private static void RotateLocked()
        {
            try
            {
                _writer?.Dispose();
                _writer = null;
                string old = Path.Combine(Path.GetDirectoryName(_activeLogPath) ?? "", "debug.old.log");
                File.Move(_activeLogPath, old, overwrite: true);
            }
            catch { }
        }

        public static void Clear()
        {
            lock (LockObj)
            {
                try
                {
                    _writer?.Dispose();
                    _writer = null;
                    if (File.Exists(_activeLogPath))
                    {
                        File.Delete(_activeLogPath);
                    }
                }
                catch { }
            }
        }
    }
}
