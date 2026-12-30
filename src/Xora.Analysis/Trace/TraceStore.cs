using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Xora.Analysis.Trace
{
    public enum TraceNodeKind : byte
    {
        Session = 0,
        Request = 1,
        Method = 2,
        Sql = 3,
    }

    [Flags]
    public enum TraceNodeFlags : byte
    {
        None = 0,

        /// <summary>No exit event: the call was still running when the trace stopped, or its exit was lost.</summary>
        NoExit = 1,

        /// <summary>The method ran SQL itself (a direct SQL child), so parameter values may be inferable.</summary>
        HasSql = 2,

        /// <summary>The statement ran against the model database.</summary>
        ModelDatabase = 4,
    }

    /// <summary>
    /// One node of the execution tree as stored on disk (88 bytes). Times are in 100 ns units relative to the first
    /// event of the trace. Children are linked in execution order (<see cref="FirstChild"/> → <see cref="NextSibling"/>).
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct TraceNode
    {
        public const int Size = 88;

        public int Parent;
        public int FirstChild;
        public int NextSibling;
        public int ChildCount;
        public long Start;
        public long Duration;

        /// <summary>Sum of the children's durations (exclusive time = Duration − ChildTime).</summary>
        public long ChildTime;

        /// <summary>String id: method name, SQL text, or the session/request label.</summary>
        public int Name;

        /// <summary>Method: source file string id. SQL: index of the first bind.</summary>
        public int File;

        /// <summary>Method: line in the trace's source. SQL: number of binds.</summary>
        public int Line;

        /// <summary>Index into <see cref="TraceIndex.Sessions"/>.</summary>
        public int Session;

        public TraceNodeKind Kind;
        public TraceNodeFlags Flags;

        /// <summary>Index into <see cref="TraceIndex.Models"/> (0: not stated in the trace).</summary>
        public ushort Model;

        public int Thread;

        /// <summary>Models present in this subtree: bit (model index − 1) for the first 63 models, bit 63 for the rest.</summary>
        public ulong ModelMask;

        /// <summary>SQL: rows fetched (fetch events) and their total time in 100 ns units.</summary>
        public int FetchCount;

        public long FetchTime;

        /// <summary>SQL: preparation time in 100 ns units (included in <see cref="Duration"/>).</summary>
        public int Prepare;

        public long Exclusive => Math.Max(0, Duration - ChildTime);
    }

    /// <summary>One captured SQL input bind (16 bytes).</summary>
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct TraceBind
    {
        public const int Size = 16;

        /// <summary>String id of the value.</summary>
        public int Value;

        /// <summary>1-based placeholder position (<c>sqlColumnId</c>).</summary>
        public short Column;

        /// <summary>ODBC SQL type (e.g. -9 nvarchar, 4 int, -5 bigint, 93 datetime).</summary>
        public short Type;

        /// <summary>Declared parameter length in bytes.</summary>
        public int Length;

        /// <summary>Owning SQL node.</summary>
        public int Sql;
    }

    /// <summary>
    /// Strings of one trace index, stored in AES-256 encrypted segments. The key is random per import and exists only in
    /// memory, so files left behind (for example after a crash) cannot be read; they are deleted at the next start.
    /// </summary>
    public sealed class TraceStringStore : IDisposable
    {
        private const int SegmentBytes = 64 * 1024;
        private readonly byte[] key = new byte[32];
        private readonly FileStream file;
        private readonly List<long> segmentOffsets = new List<long>();
        private readonly List<(int Segment, int Offset, int Length)> index = new List<(int, int, int)>();
        private readonly Dictionary<string, int> interned = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly MemoryStream pending = new MemoryStream();
        private readonly Dictionary<int, byte[]> cache = new Dictionary<int, byte[]>();
        private readonly LinkedList<int> cacheOrder = new LinkedList<int>();
        private bool sealedForWrite;

        public TraceStringStore(string path)
        {
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(key);
            }

            file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 16, FileOptions.RandomAccess); // encrypted: readers see only cipher text
        }

        public int Count => index.Count;

        public const int Empty = -1;

        /// <summary>Adds a string; interned strings (names, statements) are stored once.</summary>
        public int Add(string value, bool intern)
        {
            if (value == null)
            {
                return Empty;
            }

            if (intern && interned.TryGetValue(value, out var id))
            {
                return id;
            }

            if (sealedForWrite)
            {
                throw new InvalidOperationException("The string store is read-only.");
            }

            var bytes = Encoding.UTF8.GetBytes(value);
            if (pending.Length > 0 && pending.Length + bytes.Length > SegmentBytes)
            {
                FlushSegment();
            }

            id = index.Count;
            index.Add((segmentOffsets.Count, (int)pending.Length, bytes.Length));
            pending.Write(bytes, 0, bytes.Length);
            if (intern)
            {
                interned[value] = id;
            }

            return id;
        }

        /// <summary>Id of an interned string, or -1.</summary>
        public int Find(string value) => value != null && interned.TryGetValue(value, out var id) ? id : Empty;

        /// <summary>Ends writing: flushes the last segment. Interned lookups keep working; new strings can no longer be added.</summary>
        public void Seal()
        {
            if (!sealedForWrite)
            {
                if (pending.Length > 0)
                {
                    FlushSegment();
                }

                file.Flush();
                sealedForWrite = true;
            }
        }

        public string Get(int id)
        {
            if (id < 0 || id >= index.Count)
            {
                return null;
            }

            var (segment, offset, length) = index[id];
            if (!sealedForWrite && segment == segmentOffsets.Count)
            {
                return Encoding.UTF8.GetString(pending.GetBuffer(), offset, length);
            }

            var data = Segment(segment);
            return Encoding.UTF8.GetString(data, offset, length);
        }

        /// <summary>Visits every string id in order (segment by segment), for searches.</summary>
        public void ForEach(Func<int, string, bool> visit)
        {
            for (var id = 0; id < index.Count; id++)
            {
                if (!visit(id, Get(id)))
                {
                    return;
                }
            }
        }

        private void FlushSegment()
        {
            byte[] cipher;
            byte[] iv;
            using (var aes = Aes.Create())
            {
                aes.Key = key;
                aes.GenerateIV();
                iv = aes.IV;
                using (var encryptor = aes.CreateEncryptor())
                {
                    cipher = encryptor.TransformFinalBlock(pending.GetBuffer(), 0, (int)pending.Length);
                }
            }

            lock (file)
            {
                file.Seek(0, SeekOrigin.End);
                segmentOffsets.Add(file.Position);
                file.Write(BitConverter.GetBytes(cipher.Length), 0, 4);
                file.Write(iv, 0, iv.Length);
                file.Write(cipher, 0, cipher.Length);
            }

            pending.SetLength(0);
        }

        private byte[] Segment(int segment)
        {
            lock (cache)
            {
                if (cache.TryGetValue(segment, out var hit))
                {
                    return hit;
                }
            }

            byte[] cipher;
            var iv = new byte[16];
            lock (file)
            {
                file.Seek(segmentOffsets[segment], SeekOrigin.Begin);
                var lengthBytes = new byte[4];
                ReadExactly(lengthBytes);
                ReadExactly(iv);
                cipher = new byte[BitConverter.ToInt32(lengthBytes, 0)];
                ReadExactly(cipher);
            }

            byte[] plain;
            using (var aes = Aes.Create())
            {
                aes.Key = key;
                aes.IV = iv;
                using (var decryptor = aes.CreateDecryptor())
                {
                    plain = decryptor.TransformFinalBlock(cipher, 0, cipher.Length);
                }
            }

            lock (cache)
            {
                cache[segment] = plain;
                cacheOrder.AddLast(segment);
                while (cacheOrder.Count > 256)
                {
                    cache.Remove(cacheOrder.First.Value);
                    cacheOrder.RemoveFirst();
                }
            }

            return plain;
        }

        private void ReadExactly(byte[] buffer)
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var n = file.Read(buffer, read, buffer.Length - read);
                if (n <= 0)
                {
                    throw new EndOfStreamException();
                }

                read += n;
            }
        }

        public void Dispose()
        {
            Array.Clear(key, 0, key.Length);
            lock (cache)
            {
                cache.Clear();
            }

            file.Dispose();
        }
    }

    /// <summary>A growable array of fixed-size records in a memory-mapped file: the data lives in the OS file cache, not the managed heap.</summary>
    public sealed unsafe class MappedRecords : IDisposable
    {
        private readonly FileStream file;
        private readonly int recordSize;
        private MemoryMappedFile map;
        private MemoryMappedViewAccessor view;
        private byte* basePointer;
        private long capacity;

        public MappedRecords(string path, int recordSize, long initialRecords)
        {
            this.recordSize = recordSize;
            file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.RandomAccess);
            Remap(Math.Max(1024, initialRecords));
        }

        public int Count { get; private set; }

        public byte* this[int index] => basePointer + (long)index * recordSize;

        /// <summary>Appends a zeroed record and returns its index.</summary>
        public int Add()
        {
            if (Count >= capacity)
            {
                Remap(capacity * 2);
            }

            return Count++;
        }

        private void Remap(long records)
        {
            ReleaseView();
            file.SetLength(records * recordSize);
            capacity = records;
            map = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
            view = map.CreateViewAccessor(0, 0, MemoryMappedFileAccess.ReadWrite);
            byte* pointer = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
            basePointer = pointer + view.PointerOffset;
        }

        private void ReleaseView()
        {
            if (view != null)
            {
                view.SafeMemoryMappedViewHandle.ReleasePointer();
                view.Dispose();
                map.Dispose();
                view = null;
                map = null;
                basePointer = null;
            }
        }

        public void Dispose()
        {
            ReleaseView();
            file.Dispose();
        }
    }
}
