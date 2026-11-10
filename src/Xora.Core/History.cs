using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Xora.Core
{
    /// <summary>An element file inside a version-control repository.</summary>
    public sealed class VersionedFile
    {
        /// <summary>Repository root (working tree), e.g. <c>C:\AOSService\PackagesLocalDirectory\I4C</c>.</summary>
        public string RepositoryRoot { get; set; }

        /// <summary>Path relative to the root with forward slashes, e.g. <c>I4C/AxTable/CsInvLenTrns.xml</c>.</summary>
        public string RelativePath { get; set; }

        public string FullPath { get; set; }
    }

    /// <summary>A commit that changed a file.</summary>
    public sealed class FileCommit
    {
        public string Hash { get; set; }

        public string Author { get; set; }

        public string Email { get; set; }

        public DateTimeOffset Date { get; set; }

        public string Subject { get; set; }

        /// <summary>The file's path at this commit (files can be renamed or moved).</summary>
        public string Path { get; set; }

        /// <summary>True when the commit deleted the file.</summary>
        public bool Deleted { get; set; }
    }

    public sealed class CommitFile
    {
        /// <summary>A (added), M (modified), D (deleted), R (renamed), …</summary>
        public string Status { get; set; }

        public string Path { get; set; }
    }

    public sealed class CommitDetail
    {
        public string Hash { get; set; }

        public string Author { get; set; }

        public string Email { get; set; }

        public DateTimeOffset Date { get; set; }

        public string Message { get; set; }

        public IReadOnlyList<string> Parents { get; set; } = new string[0];

        public IReadOnlyList<CommitFile> Files { get; set; } = new CommitFile[0];
    }

    /// <summary>
    /// Read-only access to version history of element files. Implemented over local Git (no network); faked in tests.
    /// </summary>
    public interface IVersionControl
    {
        /// <summary>The repository holding <paramref name="filePath"/>, or null when the file is not under version control.</summary>
        VersionedFile Locate(string filePath);

        /// <summary>Commits that changed the file, newest first, following renames.</summary>
        Task<IReadOnlyList<FileCommit>> GetFileHistoryAsync(VersionedFile file, int maxCommits, CancellationToken cancellationToken);

        /// <summary>The file's content at each commit (keyed by hash); null when the file does not exist at that commit.</summary>
        Task<IReadOnlyDictionary<string, string>> GetFileContentsAsync(VersionedFile file, IReadOnlyList<FileCommit> commits, CancellationToken cancellationToken);

        Task<CommitDetail> GetCommitAsync(VersionedFile file, string hash, CancellationToken cancellationToken);

        /// <summary>Web address of a commit on the repository's hosting service (https only), or null when unknown.</summary>
        Task<string> GetCommitUrlAsync(VersionedFile file, string hash, CancellationToken cancellationToken);
    }

    /// <summary>One part of an element whose history can be followed: a method, field, field group, index, control, …</summary>
    public sealed class ElementPart
    {
        /// <summary>
        /// Stable key: the method path for methods (<c>/Tables/CustTable/Methods/insert</c>), otherwise
        /// <c>Category/Name</c> (<c>Fields/AccountNum</c>), <c>Declaration</c> or <c>Properties</c>.
        /// </summary>
        public string Key { get; set; }

        /// <summary>Methods, Declaration, Properties, Fields, FieldGroups, Indexes, Relations, DataSources, Controls, …</summary>
        public string Category { get; set; }

        public string Name { get; set; }

        /// <summary>True for X++ code (methods, declaration): shown with code highlighting.</summary>
        public bool IsCode { get; set; }

        /// <summary>Comparable text of the part (code, or readable "Property: value" lines).</summary>
        public string Text { get; set; }

        /// <summary>Position in the element file (declaration first, then methods in source order, …).</summary>
        public int Order { get; set; }
    }

    /// <summary>A line in a side-by-side diff.</summary>
    public sealed class DiffRow
    {
        /// <summary><c>eq</c> unchanged, <c>mod</c> changed, <c>del</c> removed, <c>add</c> added, <c>skip</c> unchanged lines folded away.</summary>
        public string Type { get; set; }

        public string Left { get; set; }

        public string Right { get; set; }

        /// <summary>1-based line numbers (0 when the side has no line).</summary>
        public int LeftNo { get; set; }

        public int RightNo { get; set; }

        /// <summary>For <c>skip</c>: number of unchanged lines folded.</summary>
        public int Count { get; set; }
    }

    /// <summary>Line-based diff (longest common subsequence) shaped for a side-by-side view with folded context.</summary>
    public static class LineDiff
    {
        /// <summary>Above this many cells (lines × lines) the diff falls back to "everything replaced".</summary>
        public const long MaxCells = 4_000_000;

        /// <summary>Context value that keeps every unchanged line (no folding).</summary>
        public const int WholeText = -1;

        public static IReadOnlyList<DiffRow> Compute(IReadOnlyList<string> before, IReadOnlyList<string> after, int context = 3)
        {
            before = before ?? new string[0];
            after = after ?? new string[0];
            var ops = Operations(before, after);
            var rows = new List<DiffRow>();
            int l = 0, r = 0, i = 0;
            while (i < ops.Count)
            {
                if (ops[i] == '=')
                {
                    rows.Add(new DiffRow { Type = "eq", Left = before[l], Right = after[r], LeftNo = ++l, RightNo = ++r });
                    i++;
                    continue;
                }

                // A run of deletions and insertions: pair them up as changed lines, the rest as pure deletions/insertions.
                var deleted = new List<int>();
                var inserted = new List<int>();
                while (i < ops.Count && ops[i] != '=')
                {
                    if (ops[i] == '-')
                    {
                        deleted.Add(l++);
                    }
                    else
                    {
                        inserted.Add(r++);
                    }

                    i++;
                }

                var pairs = Math.Max(deleted.Count, inserted.Count);
                for (var k = 0; k < pairs; k++)
                {
                    var hasLeft = k < deleted.Count;
                    var hasRight = k < inserted.Count;
                    rows.Add(new DiffRow
                    {
                        Type = hasLeft && hasRight ? "mod" : hasLeft ? "del" : "add",
                        Left = hasLeft ? before[deleted[k]] : null,
                        Right = hasRight ? after[inserted[k]] : null,
                        LeftNo = hasLeft ? deleted[k] + 1 : 0,
                        RightNo = hasRight ? inserted[k] + 1 : 0,
                    });
                }
            }

            return Fold(rows, context);
        }

        public static IReadOnlyList<string> Lines(string text) =>
            string.IsNullOrEmpty(text) ? new string[0] : text.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n').Split('\n');

        /// <summary>Edit script: '=' keep, '-' delete from before, '+' insert from after.</summary>
        private static List<char> Operations(IReadOnlyList<string> a, IReadOnlyList<string> b)
        {
            // Common prefix and suffix are kept outside the quadratic part.
            var start = 0;
            while (start < a.Count && start < b.Count && a[start] == b[start])
            {
                start++;
            }

            var endA = a.Count;
            var endB = b.Count;
            while (endA > start && endB > start && a[endA - 1] == b[endB - 1])
            {
                endA--;
                endB--;
            }

            var ops = new List<char>(Enumerable.Repeat('=', start));
            int n = endA - start, m = endB - start;
            if ((long)n * m > MaxCells)
            {
                ops.AddRange(Enumerable.Repeat('-', n));
                ops.AddRange(Enumerable.Repeat('+', m));
            }
            else
            {
                var lcs = new int[n + 1, m + 1];
                for (var x = n - 1; x >= 0; x--)
                {
                    for (var y = m - 1; y >= 0; y--)
                    {
                        lcs[x, y] = a[start + x] == b[start + y] ? lcs[x + 1, y + 1] + 1 : Math.Max(lcs[x + 1, y], lcs[x, y + 1]);
                    }
                }

                int p = 0, q = 0;
                while (p < n && q < m)
                {
                    if (a[start + p] == b[start + q])
                    {
                        ops.Add('=');
                        p++;
                        q++;
                    }
                    else if (lcs[p + 1, q] >= lcs[p, q + 1])
                    {
                        ops.Add('-');
                        p++;
                    }
                    else
                    {
                        ops.Add('+');
                        q++;
                    }
                }

                ops.AddRange(Enumerable.Repeat('-', n - p));
                ops.AddRange(Enumerable.Repeat('+', m - q));
            }

            ops.AddRange(Enumerable.Repeat('=', a.Count - endA));
            return ops;
        }

        /// <summary>Keeps <paramref name="context"/> unchanged lines around changes and folds the rest into skip rows.</summary>
        private static IReadOnlyList<DiffRow> Fold(List<DiffRow> rows, int context)
        {
            if (context < 0)
            {
                return rows; // WholeText: every line, the viewer folds
            }

            var keep = new bool[rows.Count];
            for (var i = 0; i < rows.Count; i++)
            {
                if (rows[i].Type == "eq")
                {
                    continue;
                }

                for (var k = Math.Max(0, i - context); k <= Math.Min(rows.Count - 1, i + context); k++)
                {
                    keep[k] = true;
                }
            }

            var result = new List<DiffRow>();
            for (var i = 0; i < rows.Count;)
            {
                if (keep[i])
                {
                    result.Add(rows[i++]);
                    continue;
                }

                var j = i;
                while (j < rows.Count && !keep[j])
                {
                    j++;
                }

                result.Add(new DiffRow { Type = "skip", Count = j - i, LeftNo = rows[i].LeftNo, RightNo = rows[i].RightNo });
                i = j;
            }

            return result;
        }
    }
}
