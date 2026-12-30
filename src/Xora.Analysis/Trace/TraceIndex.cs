using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Xora.Analysis.Trace
{
    /// <summary>A D365 user session seen in the trace.</summary>
    public sealed class TraceSession
    {
        public int Index { get; set; }

        /// <summary>The session id exactly as traced (e.g. <c>5238@2784@@{GUID}</c>).</summary>
        public string Key { get; set; }

        /// <summary>The user id (UPN or service account) from session management events; null when not traced.</summary>
        public string User { get; set; }

        /// <summary>Index into <see cref="TraceIndex.Users"/>, or -1.</summary>
        public int UserIndex { get; set; } = -1;

        public int Node { get; set; } = -1;

        /// <summary>Short label, e.g. <c>5238</c>, <c>initial</c> or <c>(no session id)</c>.</summary>
        public string Label { get; set; }

        public long Calls { get; set; }
    }

    public sealed class TraceModel
    {
        public int Index { get; set; }

        public string Name { get; set; }

        public long Calls { get; set; }
    }

    public sealed class TraceUser
    {
        public int Index { get; set; }

        /// <summary>The traced user id (personal data: masked unless revealed).</summary>
        public string Id { get; set; }

        /// <summary>Masked alias, e.g. <c>User 2</c>.</summary>
        public string Alias { get; set; }

        public List<int> Sessions { get; } = new List<int>();
    }

    /// <summary>Totals per method or statement, for the hotspot lists and finding correlation.</summary>
    public sealed class TraceAggregate
    {
        public int Name;
        public long Count;
        public long Total;
        public long Exclusive;
        public long Max;
        public int FirstCaller = -1;

        /// <summary>Methods: the traced source path (element kind and name for resolving).</summary>
        public int File = -1;
    }

    /// <summary>
    /// The indexed execution tree of one imported trace: node and bind records in memory-mapped files, strings in an
    /// encrypted store, small tables in memory. Lives in its own folder under the user's local application data and is
    /// deleted by <see cref="Dispose"/> (closing the trace) — or, after a crash, by <see cref="DeleteStale"/>.
    /// </summary>
    public sealed unsafe class TraceIndex : IDisposable
    {
        public const string FolderName = "traces";

        internal TraceIndex(string folder)
        {
            Folder = folder;
            Directory.CreateDirectory(folder);
            Nodes = new MappedRecords(Path.Combine(folder, "nodes.bin"), TraceNode.Size, 1 << 16);
            Binds = new MappedRecords(Path.Combine(folder, "binds.bin"), TraceBind.Size, 1 << 12);
            Strings = new TraceStringStore(Path.Combine(folder, "strings.bin"));
            Models.Add(new TraceModel { Index = 0, Name = "(not stated in the trace)" });
        }

        public string Folder { get; }

        public string SourceFile { get; internal set; }

        public long SourceBytes { get; internal set; }

        public MappedRecords Nodes { get; }

        public MappedRecords Binds { get; }

        public TraceStringStore Strings { get; }

        public List<TraceSession> Sessions { get; } = new List<TraceSession>();

        public List<TraceUser> Users { get; } = new List<TraceUser>();

        public List<TraceModel> Models { get; } = new List<TraceModel>();

        /// <summary>Session nodes in order of first activity.</summary>
        public List<int> Roots { get; } = new List<int>();

        public List<string> Warnings { get; } = new List<string>();

        public List<TraceAggregate> MethodTotals { get; } = new List<TraceAggregate>();

        public List<TraceAggregate> SqlTotals { get; } = new List<TraceAggregate>();

        /// <summary>UTC time of the first event.</summary>
        public DateTime StartUtc { get; internal set; }

        /// <summary>Span from the first to the last event, in 100 ns units.</summary>
        public long Span { get; internal set; }

        public long Events { get; internal set; }

        public long MethodCalls { get; internal set; }

        public long SqlStatements { get; internal set; }

        public long BindCount => Binds.Count;

        /// <summary>Events of the providers Xora reads that did not match their manifest template.</summary>
        public long Undecoded { get; internal set; }

        public long UnmatchedExits { get; internal set; }

        public long OpenAtEnd { get; internal set; }

        public string BuildVersion { get; internal set; }

        public string ManifestFolder { get; internal set; }

        public long ElapsedMilliseconds { get; internal set; }

        public int NodeCount => Nodes.Count;

        public ref TraceNode Node(int id) => ref *(TraceNode*)Nodes[id];

        public ref TraceBind Bind(int index) => ref *(TraceBind*)Binds[index];

        public string Text(int stringId) => Strings.Get(stringId);

        /// <summary>Children of a node in execution order.</summary>
        public IEnumerable<int> Children(int id)
        {
            for (var c = Node(id).FirstChild; c > 0; c = Node(c).NextSibling)
            {
                yield return c;
            }
        }

        /// <summary>Model bit for <see cref="TraceNode.ModelMask"/>.</summary>
        public static ulong ModelBit(int model) => model <= 0 ? 0 : model <= 63 ? 1UL << (model - 1) : 1UL << 63;

        public static string RootFolder(string localAppData) => Path.Combine(localAppData, "Xora", FolderName);

        /// <summary>Creates an empty, uniquely named index folder.</summary>
        public static TraceIndex Create(string rootFolder) => new TraceIndex(Path.Combine(rootFolder, Guid.NewGuid().ToString("N")));

        /// <summary>Deletes index folders that are not in use (left behind by a crash). Returns how many were deleted.</summary>
        public static int DeleteStale(string rootFolder, ICollection<string> inUse)
        {
            if (!Directory.Exists(rootFolder))
            {
                return 0;
            }

            var deleted = 0;
            foreach (var folder in Directory.GetDirectories(rootFolder))
            {
                if (inUse != null && inUse.Contains(folder, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    Directory.Delete(folder, true);
                    deleted++;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // In use by another Visual Studio instance; it deletes its own when done.
                }
            }

            return deleted;
        }

        public void Dispose()
        {
            Nodes.Dispose();
            Binds.Dispose();
            Strings.Dispose();
            try
            {
                Directory.Delete(Folder, true);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Removed at the next start by DeleteStale.
            }
        }
    }
}
