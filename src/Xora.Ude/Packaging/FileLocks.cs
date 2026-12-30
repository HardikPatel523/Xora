using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Xora.Ude.Packaging
{
    /// <summary>Which files cannot be written now, and which processes hold them.</summary>
    public interface IFileLockProbe
    {
        /// <summary>The files of <paramref name="files"/> that cannot be opened for exclusive write.</summary>
        List<string> Locked(IEnumerable<string> files);

        /// <summary>The processes holding <paramref name="files"/>, in words ("Visual Studio's X++ compiler (xppcAgent, 17524)").</summary>
        List<string> Holders(IEnumerable<string> files);
    }

    /// <summary>
    /// Lock checks for a package's compiled files. A compile of the same package that is already running (Visual Studio's
    /// <c>xppcAgent</c> for Dynamics 365 › Build models, which <c>SolutionBuild.BuildState</c> does not report) keeps the
    /// package's <c>.pdb</c> and <c>.netmodule</c> files open, and Xppc then fails with "being used by another process"
    /// minutes into the build. The holders are named with the Windows Restart Manager, which needs no elevation.
    /// </summary>
    public sealed class FileLocks : IFileLockProbe
    {
        public static readonly FileLocks Instance = new FileLocks();

        /// <summary>The compiled files of <paramref name="package"/> a build rewrites: bin\Dynamics.AX.&lt;package&gt;*.dll/.pdb/.netmodule.</summary>
        public static List<string> BuildOutputs(string packagesRoot, string package)
        {
            var bin = Path.Combine(packagesRoot ?? string.Empty, package ?? string.Empty, "bin");
            if (string.IsNullOrEmpty(package) || !Directory.Exists(bin))
            {
                return new List<string>();
            }

            return Directory.EnumerateFiles(bin, "Dynamics.AX." + package + ".*")
                .Where(f => new[] { ".dll", ".pdb", ".netmodule" }.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                .ToList();
        }

        public List<string> Locked(IEnumerable<string> files)
        {
            var locked = new List<string>();
            foreach (var file in files ?? Enumerable.Empty<string>())
            {
                try
                {
                    using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                    }
                }
                catch (FileNotFoundException)
                {
                }
                catch (DirectoryNotFoundException)
                {
                }
                catch (IOException)
                {
                    locked.Add(file);
                }
                catch (UnauthorizedAccessException)
                {
                    // Read-only or ACL: not a lock another process holds; the build reports it if it matters.
                }
            }

            return locked;
        }

        public List<string> Holders(IEnumerable<string> files)
        {
            var list = (files ?? Enumerable.Empty<string>()).Where(f => !string.IsNullOrEmpty(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var holders = new List<string>();
            if (list.Length == 0)
            {
                return holders;
            }

            try
            {
                if (NativeMethods.RmStartSession(out var session, 0, Guid.NewGuid().ToString("N")) != 0)
                {
                    return holders;
                }

                try
                {
                    if (NativeMethods.RmRegisterResources(session, (uint)list.Length, list, 0, null, 0, null) != 0)
                    {
                        return holders;
                    }

                    uint needed = 0, count = 0, reasons = 0;
                    var rc = NativeMethods.RmGetList(session, out needed, ref count, null, ref reasons);
                    if (rc != NativeMethods.ErrorMoreData || needed == 0)
                    {
                        return holders;
                    }

                    var processes = new NativeMethods.RM_PROCESS_INFO[needed];
                    count = needed;
                    if (NativeMethods.RmGetList(session, out needed, ref count, processes, ref reasons) != 0)
                    {
                        return holders;
                    }

                    foreach (var p in processes.Take((int)count))
                    {
                        holders.Add(Describe(p.Process.dwProcessId, p.strAppName));
                    }
                }
                finally
                {
                    NativeMethods.RmEndSession(session);
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException || ex is EntryPointNotFoundException || ex is Win32Exception)
            {
            }

            return holders.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>A process in words, for the developer. Public for tests.</summary>
        public static string Describe(int processId, string fallbackName)
        {
            string name = null;
            try
            {
                using (var process = Process.GetProcessById(processId))
                {
                    name = process.ProcessName;
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException || ex is Win32Exception)
            {
            }

            return Describe(name ?? fallbackName ?? "unknown process") + " (" + (name ?? fallbackName ?? "process") + ", " + processId + ")";
        }

        /// <summary>What a process is, from its image name. Public for tests.</summary>
        public static string Describe(string processName)
        {
            var n = (processName ?? string.Empty).ToLowerInvariant();
            if (n.StartsWith("xppcagent", StringComparison.Ordinal))
            {
                return "Visual Studio's X++ compiler";
            }

            if (n == "xppc")
            {
                return "another X++ compile";
            }

            if (n == "devenv")
            {
                return "Visual Studio";
            }

            if (n == "msvsmon")
            {
                return "the Visual Studio debugger";
            }

            if (n == "w3wp" || n == "iisexpress")
            {
                return "the AOS (IIS)";
            }

            if (n == "batch")
            {
                return "the Batch service";
            }

            if (n == "msbuild")
            {
                return "another build (MSBuild)";
            }

            return processName;
        }

        private static class NativeMethods
        {
            public const int ErrorMoreData = 234;

            [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
            public static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, string strSessionKey);

            [DllImport("rstrtmgr.dll")]
            public static extern int RmEndSession(uint pSessionHandle);

            [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
            public static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames, uint nApplications, RM_UNIQUE_PROCESS[] rgApplications, uint nServices, string[] rgsServiceNames);

            [DllImport("rstrtmgr.dll")]
            public static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo, [In, Out] RM_PROCESS_INFO[] rgAffectedApps, ref uint lpdwRebootReasons);

            [StructLayout(LayoutKind.Sequential)]
            public struct RM_UNIQUE_PROCESS
            {
                public int dwProcessId;
                public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
            }

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            public struct RM_PROCESS_INFO
            {
                public RM_UNIQUE_PROCESS Process;

                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
                public string strAppName;

                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
                public string strServiceShortName;

                public int ApplicationType;
                public uint AppStatus;
                public uint TSSessionId;

                [MarshalAs(UnmanagedType.Bool)]
                public bool bRestartable;
            }
        }
    }
}
