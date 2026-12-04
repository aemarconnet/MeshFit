using System;
using System.IO;

namespace MeshFit.SolidWorks
{
    /// <summary>
    /// SOLIDWORKS does not catch .NET exceptions thrown in window-message callbacks: one escaping exception
    /// terminates SOLIDWORKS. Every UI callback therefore runs through <see cref="Run"/>, which logs the
    /// exception to %LOCALAPPDATA%\MeshFit\MeshFit.log and reports it instead.
    /// </summary>
    internal static class Guarded
    {
        private static readonly object Gate = new object();

        public static string LogPath =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MeshFit", "MeshFit.log");

        /// <summary>Receives a one-line description of each caught error (the task pane shows it).</summary>
        public static event Action<string> Reported;

        /// <remarks>
        /// Also catches corrupted-state exceptions (an access violation inside a SOLIDWORKS API call): .NET skips
        /// <c>catch (Exception)</c> for those unless the method is marked as below, and one escaping a window
        /// procedure killed SOLIDWORKS (IPropertyManagerPageLabel.Caption getter, 2026-12-02).
        /// </remarks>
        [System.Runtime.ExceptionServices.HandleProcessCorruptedStateExceptions, System.Security.SecurityCritical]
        public static void Run(string where, Action a)
        {
            try { a(); }
            catch (Exception ex) { Report(where, ex); }
        }

        /// <summary>
        /// For best-effort steps whose failure doesn't matter to the user (naming a feature, status bar text,
        /// disposing a timer): the exception is not shown, but it is written to the log so it isn't lost.
        /// </summary>
        [System.Runtime.ExceptionServices.HandleProcessCorruptedStateExceptions, System.Security.SecurityCritical]
        public static void Quiet(string where, Action a)
        {
            try { a(); }
            catch (Exception ex) { Write($"ignored in {where}: {ex.GetType().Name}: {ex.Message}"); }
        }

        public static void Report(string where, Exception ex)
        {
            Write($"ERROR in {where}: {ex}");
            try { Reported?.Invoke($"Internal error ({where}): {ex.GetBaseException().Message} — details in {LogPath}"); }
            catch { /* never throw from the error path */ }
        }

        /// <summary>
        /// Breadcrumb before/after a heavy or native step, with the process memory, so a crash that leaves no
        /// exception behind still shows in the log where it happened.
        /// </summary>
        public static void Step(string what)
        {
            long mb = 0;
            int gdi = 0, user = 0;
            try
            {
                using (var p = System.Diagnostics.Process.GetCurrentProcess())
                {
                    mb = p.PrivateMemorySize64 >> 20;
                    gdi = GetGuiResources(p.Handle, 0);
                    user = GetGuiResources(p.Handle, 1);
                }
            }
            catch { }
            // Windows allows 10,000 GDI and 10,000 USER handles per process; SOLIDWORKS dies near the limit.
            Write($"· {what} [{mb:N0} MB, GDI {gdi}, USER {user}]" + (gdi > 8000 || user > 8000 ? "  ⚠ handle count near the Windows limit" : ""));
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int GetGuiResources(IntPtr hProcess, int uiFlags);

        [ThreadStatic] private static bool _inFirstChance;
        private static int _firstChanceLogged;
        private static DateTime _firstChanceWindow = DateTime.MinValue;
        private static string _lastFirstChance;
        private const int MaxFirstChanceLinesPerMinute = 20;

        /// <summary>
        /// Logs .NET exceptions raised on the SOLIDWORKS UI thread as they are thrown (before any handler runs).
        /// A managed exception that escapes a window procedure kills SOLIDWORKS before any catch or the
        /// UnhandledException event can log it; this line is then the only record of what was thrown and where.
        /// At most 20 lines a minute, repeats skipped; cancellations are skipped.
        /// </summary>
        public static void InstallFirstChanceLog(int uiThreadId)
        {
            AppDomain.CurrentDomain.FirstChanceException += (s, e) =>
            {
                if (_inFirstChance || System.Threading.Thread.CurrentThread.ManagedThreadId != uiThreadId) return;
                if (e.Exception is OperationCanceledException) return;
                _inFirstChance = true;
                try
                {
                    string key = e.Exception.GetType().FullName + ": " + e.Exception.Message;
                    if (key == _lastFirstChance) return;
                    _lastFirstChance = key;
                    var now = DateTime.UtcNow;
                    if (now - _firstChanceWindow > TimeSpan.FromMinutes(1)) { _firstChanceWindow = now; _firstChanceLogged = 0; }
                    if (++_firstChanceLogged > MaxFirstChanceLinesPerMinute) return;
                    var st = new System.Diagnostics.StackTrace(1, false);
                    var sb = new System.Text.StringBuilder();
                    for (int i = 0; i < Math.Min(14, st.FrameCount); i++)
                    {
                        var mth = st.GetFrame(i)?.GetMethod();
                        if (mth != null) sb.Append("\n      at ").Append(mth.DeclaringType?.FullName).Append('.').Append(mth.Name);
                    }
                    Write($"first-chance {key}{sb}");
                }
                catch { }
                finally { _inFirstChance = false; }
            };
        }

        public static void Write(string line)
        {
            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(LogPath));
                    var fi = new FileInfo(LogPath);
                    if (fi.Exists && fi.Length > 4 * 1024 * 1024) fi.Delete();
                    File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {line}{Environment.NewLine}");
                }
            }
            catch { /* logging must never fail */ }
        }
    }
}
