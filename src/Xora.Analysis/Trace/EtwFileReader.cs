using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Xora.Analysis.Trace
{
    /// <summary>One raw ETW event. Valid only during the callback: <see cref="UserData"/> points into the reader's buffer.</summary>
    public unsafe struct EtwRecord
    {
        public Guid Provider;
        public ushort Id;
        public byte Version;
        public int ProcessId;
        public int ThreadId;

        /// <summary>FILETIME (UTC, 100 ns units).</summary>
        public long Timestamp;

        public byte* UserData;
        public int UserDataLength;
    }

    /// <summary>
    /// Reads an .etl file with the Windows consumer API (<c>OpenTrace</c>/<c>ProcessTrace</c>, advapi32). Payloads are not
    /// interpreted here; see <see cref="EtwManifest"/>. Local file only: no real-time session is opened and nothing is
    /// written. Supports 64-bit processes (Visual Studio 2022 and later).
    /// </summary>
    public static unsafe class EtwFileReader
    {
        public delegate void EventHandler(ref EtwRecord record);

        private const uint ProcessTraceModeEventRecord = 0x10000000;
        private static readonly ulong InvalidHandle = IntPtr.Size == 8 ? ulong.MaxValue : uint.MaxValue;

        /// <summary>Reads every event in order. <paramref name="progress"/> receives the fraction of the file read.</summary>
        public static void Read(string path, EventHandler onEvent, IProgress<double> progress, CancellationToken cancellationToken)
        {
            if (IntPtr.Size != 8)
            {
                throw new PlatformNotSupportedException("Reading .etl files needs a 64-bit process.");
            }

            var length = Math.Max(1, new FileInfo(path).Length);
            Exception callbackError = null;
            EventRecordCallback eventCallback = record =>
            {
                if (callbackError != null)
                {
                    return;
                }

                try
                {
                    var header = (byte*)record;
                    var r = new EtwRecord
                    {
                        ThreadId = *(int*)(header + 8),
                        ProcessId = *(int*)(header + 12),
                        Timestamp = *(long*)(header + 16),
                        Provider = *(Guid*)(header + 24),
                        Id = *(ushort*)(header + 40),
                        Version = *(header + 42),
                        UserDataLength = *(ushort*)(header + 86),
                        UserData = *(byte**)(header + 96),
                    };
                    onEvent(ref r);
                }
                catch (Exception ex)
                {
                    callbackError = ex;
                }
            };
            BufferCallback bufferCallback = logfile =>
            {
                var buffers = *(uint*)((byte*)logfile + 24);
                var bufferSize = *(uint*)((byte*)logfile + 408);
                progress?.Report(Math.Min(1, (double)buffers * bufferSize / length));
                return callbackError == null && !cancellationToken.IsCancellationRequested;
            };

            // The structure and the file name stay in unmanaged memory until CloseTrace: ETW keeps using them.
            const int LogfileSize = 448;
            var logFile = Marshal.AllocHGlobal(LogfileSize);
            var name = Marshal.StringToHGlobalUni(path);
            var handle = InvalidHandle;
            try
            {
                var p = (byte*)logFile;
                for (var i = 0; i < LogfileSize; i++)
                {
                    p[i] = 0;
                }

                *(IntPtr*)p = name;                                                                   // LogFileName
                *(uint*)(p + 28) = ProcessTraceModeEventRecord;                                       // ProcessTraceMode
                *(IntPtr*)(p + 400) = Marshal.GetFunctionPointerForDelegate(bufferCallback);         // BufferCallback
                *(IntPtr*)(p + 424) = Marshal.GetFunctionPointerForDelegate(eventCallback);          // EventRecordCallback
                handle = OpenTrace(logFile);
                if (handle == InvalidHandle)
                {
                    var error = Marshal.GetLastWin32Error();
                    throw new IOException($"The trace file could not be opened ({new Win32Exception(error).Message}). Is it an .etl file?");
                }

                var handles = new[] { handle };
                var status = ProcessTrace(handles, 1, IntPtr.Zero, IntPtr.Zero);
                GC.KeepAlive(eventCallback);
                GC.KeepAlive(bufferCallback);
                if (callbackError != null)
                {
                    throw new InvalidDataException("The trace could not be read: " + callbackError.Message, callbackError);
                }

                cancellationToken.ThrowIfCancellationRequested();
                const int ErrorCancelled = 1223;
                if (status != 0 && status != ErrorCancelled)
                {
                    throw new IOException($"Reading the trace failed ({new Win32Exception(status).Message}).");
                }
            }
            finally
            {
                if (handle != InvalidHandle)
                {
                    CloseTrace(handle);
                }

                Marshal.FreeHGlobal(name);
                Marshal.FreeHGlobal(logFile);
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void EventRecordCallback(IntPtr eventRecord);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private delegate bool BufferCallback(IntPtr logfile);

        // EVENT_TRACE_LOGFILEW, x64 layout (448 bytes): LogFileName @0, LoggerName @8, CurrentTime @16, BuffersRead @24,
        // ProcessTraceMode @28, CurrentEvent (EVENT_TRACE, 88) @32, LogfileHeader (TRACE_LOGFILE_HEADER, 280) @120,
        // BufferCallback @400, BufferSize @408, Filled @412, EventsLost @416, EventRecordCallback @424, IsKernelTrace @432, Context @440.
        // EVENT_RECORD: EVENT_HEADER (80: ThreadId @8, ProcessId @12, TimeStamp @16, ProviderId @24, Id @40, Version @42),
        // BufferContext @80, ExtendedDataCount @84, UserDataLength @86, ExtendedData @88, UserData @96.
        [DllImport("advapi32.dll", SetLastError = true, EntryPoint = "OpenTraceW")]
        private static extern ulong OpenTrace(IntPtr logfile);

        [DllImport("advapi32.dll")]
        private static extern int ProcessTrace([In] ulong[] handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

        [DllImport("advapi32.dll")]
        private static extern int CloseTrace(ulong traceHandle);
    }
}
