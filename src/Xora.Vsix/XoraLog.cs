using System;
using System.IO;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace Xora.Vsix
{
    /// <summary>
    /// Writes to the "Xora" Output pane and to %LOCALAPPDATA%\Xora\logs. Local only; Xora has no telemetry.
    /// Logs contain element paths and timings, never source code.
    /// </summary>
    internal static class XoraLog
    {
        private static readonly Guid PaneGuid = new Guid("fdc76ee7-7940-4440-95f5-6240872b3e49");
        private static readonly object Gate = new object();
        private static IVsOutputWindowPane pane;

        public static string LogFolder { get; } = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "Xora", "logs");

        public static string LogFile => Path.Combine(LogFolder, "xora-" + DateTime.Now.ToString("yyyyMMdd") + ".log");

        public static void Initialize()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (pane != null || !(Package.GetGlobalService(typeof(SVsOutputWindow)) is IVsOutputWindow output))
            {
                return;
            }

            var guid = PaneGuid;
            output.CreatePane(ref guid, "Xora", 1, 1);
            output.GetPane(ref guid, out pane);
        }

        public static void Info(string message) => Write("INFO ", message);

        public static void Warn(string message) => Write("WARN ", message);

        public static void Error(string message, Exception ex = null) => Write("ERROR", ex == null ? message : message + ": " + ex);

        private static void Write(string level, string message)
        {
            var line = DateTime.Now.ToString("HH:mm:ss.fff") + " " + level + " " + message;
            try
            {
                pane?.OutputStringThreadSafe(line + System.Environment.NewLine);
            }
            catch (Exception)
            {
                // The output pane is best effort.
            }

            try
            {
                lock (Gate)
                {
                    Directory.CreateDirectory(LogFolder);
                    File.AppendAllText(LogFile, line + System.Environment.NewLine);
                }
            }
            catch (IOException)
            {
                // Logging must never break the IDE.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}

