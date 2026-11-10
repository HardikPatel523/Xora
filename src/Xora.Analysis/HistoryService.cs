using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xora.Core;

namespace Xora.Analysis
{
    /// <summary>
    /// History of an element and of each of its parts (methods, fields, field groups, indexes, controls, …) from the
    /// local version control. Every historical version of the element file is split into parts; a part's history is
    /// the commits in which its text changed. Read-only.
    /// </summary>
    public sealed class HistoryService
    {
        public const string WorkingCopy = "WORKING";

        /// <summary>Pseudo part: the element's whole X++ code (declaration and all methods in file order).</summary>
        public const string SourcePart = "Source";
        public const int DefaultMaxCommits = 400;

        private static readonly string[] CategoryOrder =
        {
            "Declaration", "Methods", "Properties", "Fields", "FieldGroups", "Indexes", "Relations", "DeleteActions",
            "Mappings", "DataSources", "Controls", "Design",
        };

        private readonly IVersionControl vcs;
        private readonly Func<ElementPath, string> fileLocator;
        private readonly Func<string, string, IReadOnlyDictionary<string, ElementPart>> partReader;
        private readonly Func<string, string> readFile;
        private readonly object cacheGate = new object();
        private readonly List<Snapshot> cache = new List<Snapshot>();

        /// <param name="vcs">Version control (local Git).</param>
        /// <param name="fileLocator">Finds an element's XML file (null when not found).</param>
        /// <param name="partReader">Splits element XML (and the element path) into parts, e.g. <c>ElementPartReader.Read</c>.</param>
        /// <param name="readFile">Reads the working copy of a file; defaults to File.ReadAllText (tests pass a fake).</param>
        public HistoryService(IVersionControl vcs, Func<ElementPath, string> fileLocator,
            Func<string, string, IReadOnlyDictionary<string, ElementPart>> partReader, Func<string, string> readFile = null)
        {
            this.vcs = vcs ?? throw new ArgumentNullException(nameof(vcs));
            this.fileLocator = fileLocator ?? throw new ArgumentNullException(nameof(fileLocator));
            this.partReader = partReader ?? throw new ArgumentNullException(nameof(partReader));
            this.readFile = readFile ?? (path => File.Exists(path) ? File.ReadAllText(path) : null);
        }

        /// <summary>History of the element that owns <paramref name="path"/> (an element or method path).</summary>
        public async Task<ElementHistory> GetHistoryAsync(string path, int maxCommits, CancellationToken cancellationToken)
        {
            var watch = Stopwatch.StartNew();
            var element = ElementPath.Parse(ElementPath.Parse(path).ElementRootPath);
            var history = new ElementHistory { ElementId = element.Value, Title = element.ElementName, Kind = element.ElementKindDisplay };
            var snapshot = await LoadAsync(element, Math.Max(1, maxCommits), history, cancellationToken).ConfigureAwait(false);
            if (snapshot == null)
            {
                history.ElapsedMilliseconds = watch.ElapsedMilliseconds;
                return history;
            }

            history.File = snapshot.File.RelativePath;
            history.Repository = snapshot.File.RepositoryRoot;
            history.IsVersioned = true;
            history.Truncated = snapshot.Truncated;

            var changeCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in snapshot.Entries)
            {
                foreach (var change in entry.Changes)
                {
                    changeCount[change.Key] = changeCount.TryGetValue(change.Key, out var n) ? n + 1 : 1;
                }
            }

            var current = snapshot.Versions[snapshot.Entries.Last().Hash];
            var allParts = snapshot.Versions.Values.SelectMany(v => v.Values).GroupBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(g => g.Last());
            history.Parts.AddRange(allParts
                .Select(p => new HistoryPart
                {
                    Key = p.Key,
                    Category = p.Category,
                    Name = p.Name,
                    IsCode = p.IsCode,
                    Exists = current.ContainsKey(p.Key),
                    Changes = changeCount.TryGetValue(p.Key, out var n) ? n : 0,
                })
                .OrderBy(p => CategoryRank(p.Category))
                .ThenBy(p => p.Category, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase));
            history.Commits.AddRange(snapshot.Entries.AsEnumerable().Reverse());
            if (snapshot.Truncated)
            {
                history.Notices.Add(new Notice(NoticeLevel.Info, $"Showing the latest {snapshot.Entries.Count(e => e.Hash != WorkingCopy)} commits of this file; older history is not loaded."));
            }

            history.ElapsedMilliseconds = watch.ElapsedMilliseconds;
            return history;
        }

        /// <summary>Before/after of one part at one commit (or the working copy).</summary>
        public async Task<PartDiff> GetDiffAsync(string elementPath, string partKey, string hash, int maxCommits, CancellationToken cancellationToken)
        {
            var element = ElementPath.Parse(ElementPath.Parse(elementPath).ElementRootPath);
            var snapshot = await LoadAsync(element, Math.Max(1, maxCommits), new ElementHistory(), cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("No history for " + element.ElementName);
            var index = snapshot.Entries.FindIndex(e => string.Equals(e.Hash, hash, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                throw new ArgumentException("Commit not in the loaded history: " + hash);
            }

            var after = snapshot.Versions[snapshot.Entries[index].Hash];
            var before = index > 0 ? snapshot.Versions[snapshot.Entries[index - 1].Hash] : new Dictionary<string, ElementPart>();
            ElementPart newPart, oldPart;
            if (string.Equals(partKey, SourcePart, StringComparison.OrdinalIgnoreCase))
            {
                newPart = AllCode(after);
                oldPart = AllCode(before);
            }
            else
            {
                after.TryGetValue(partKey, out newPart);
                before.TryGetValue(partKey, out oldPart);
            }

            var part = newPart ?? oldPart;
            return new PartDiff
            {
                Key = partKey,
                Hash = snapshot.Entries[index].Hash,
                Name = part?.Name,
                IsCode = part?.IsCode ?? false,
                Kind = oldPart == null && newPart == null ? "absent"
                    : oldPart == null ? (index == 0 && snapshot.Truncated ? "present" : "added")
                    : newPart == null ? "removed"
                    : oldPart.Text == newPart.Text ? "unchanged" : "modified",
                // Every line: the viewer offers "changes only" (folded) and "whole code".
                Rows = LineDiff.Compute(LineDiff.Lines(oldPart?.Text), LineDiff.Lines(newPart?.Text), LineDiff.WholeText).ToList(),
            };
        }

        /// <summary>The element's whole X++ code (declaration and methods in file order), or null when it has none.</summary>
        private static ElementPart AllCode(IReadOnlyDictionary<string, ElementPart> parts)
        {
            var code = parts.Values.Where(p => p.IsCode).OrderBy(p => p.Order).ToList();
            return code.Count == 0 ? null : new ElementPart
            {
                Key = SourcePart,
                Category = "Source",
                Name = "All X++ code",
                IsCode = true,
                Text = string.Join("\n\n", code.Select(p => p.Text)),
            };
        }

        public async Task<CommitDetail> GetCommitAsync(string elementPath, string hash, CancellationToken cancellationToken)
        {
            var file = LocateFile(ElementPath.Parse(ElementPath.Parse(elementPath).ElementRootPath), null);
            return file == null ? null : await vcs.GetCommitAsync(file, hash, cancellationToken).ConfigureAwait(false);
        }

        public async Task<string> GetCommitUrlAsync(string elementPath, string hash, CancellationToken cancellationToken)
        {
            var file = LocateFile(ElementPath.Parse(ElementPath.Parse(elementPath).ElementRootPath), null);
            return file == null ? null : await vcs.GetCommitUrlAsync(file, hash, cancellationToken).ConfigureAwait(false);
        }

        private VersionedFile LocateFile(ElementPath element, ElementHistory history)
        {
            var path = fileLocator(element);
            if (path == null)
            {
                history?.Notices.Add(new Notice(NoticeLevel.Warning, $"The file of {element.ElementName} was not found in the metadata folders."));
                return null;
            }

            var file = vcs.Locate(path);
            if (file == null)
            {
                history?.Notices.Add(new Notice(NoticeLevel.Info, $"{element.ElementName} is not in a Git repository, so there is no local history (Microsoft models and unversioned models have none)."));
            }

            return file;
        }

        private async Task<Snapshot> LoadAsync(ElementPath element, int maxCommits, ElementHistory history, CancellationToken cancellationToken)
        {
            var file = LocateFile(element, history);
            if (file == null)
            {
                return null;
            }

            var key = file.FullPath + "|" + maxCommits;
            var written = FileStamp(file.FullPath);
            lock (cacheGate)
            {
                // A snapshot loaded moments ago for an unchanged file is reused without asking Git again (diff clicks).
                var recent = cache.FirstOrDefault(s => s.Key == key && s.FileStamp == written && DateTime.UtcNow - s.LoadedUtc < TimeSpan.FromSeconds(60));
                if (recent != null)
                {
                    return recent;
                }
            }

            var commits = await vcs.GetFileHistoryAsync(file, maxCommits, cancellationToken).ConfigureAwait(false);
            var working = readFile(file.FullPath);
            var stamp = (commits.FirstOrDefault()?.Hash ?? string.Empty) + "|" + (working?.Length ?? -1) + "|" + (working?.GetHashCode() ?? 0);
            lock (cacheGate)
            {
                var hit = cache.FirstOrDefault(s => s.Key == key && s.Stamp == stamp);
                if (hit != null)
                {
                    return hit;
                }
            }

            if (commits.Count == 0)
            {
                history.Notices.Add(new Notice(NoticeLevel.Info, $"{element.ElementName} has no committed history yet."));
            }

            var contents = await vcs.GetFileContentsAsync(file, commits, cancellationToken).ConfigureAwait(false);
            var chronological = commits.Reverse().ToList();
            var parsed = new IReadOnlyDictionary<string, ElementPart>[chronological.Count];
            Parallel.For(0, chronological.Count, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken }, i =>
            {
                contents.TryGetValue(chronological[i].Hash, out var xml);
                parsed[i] = xml == null ? new Dictionary<string, ElementPart>() : partReader(xml, element.Value);
            });

            var snapshot = new Snapshot { Key = key, Stamp = stamp, FileStamp = written, LoadedUtc = DateTime.UtcNow, File = file, Truncated = commits.Count >= maxCommits };
            IReadOnlyDictionary<string, ElementPart> previous = new Dictionary<string, ElementPart>();
            for (var i = 0; i < chronological.Count; i++)
            {
                var commit = chronological[i];
                var entry = new HistoryCommit
                {
                    Hash = commit.Hash,
                    Author = commit.Author,
                    Email = commit.Email,
                    Date = commit.Date,
                    Subject = commit.Subject,
                };

                // The oldest loaded commit of a truncated history has an unknown predecessor: no changes are claimed for it.
                if (!(i == 0 && snapshot.Truncated))
                {
                    entry.Changes.AddRange(Compare(previous, parsed[i]));
                }

                snapshot.Entries.Add(entry);
                snapshot.Versions[commit.Hash] = parsed[i];
                previous = parsed[i];
            }

            // Uncommitted changes in the working copy appear as the newest entry.
            if (working != null)
            {
                var current = partReader(working, element.Value);
                var changes = Compare(previous, current).ToList();
                if (changes.Count > 0 || chronological.Count == 0)
                {
                    snapshot.Entries.Add(new HistoryCommit { Hash = WorkingCopy, Author = "Working copy", Subject = "Not committed yet", Date = DateTimeOffset.Now, Changes = changes });
                    snapshot.Versions[WorkingCopy] = current;
                }
            }

            if (snapshot.Entries.Count == 0)
            {
                return null;
            }

            lock (cacheGate)
            {
                cache.RemoveAll(s => s.Key == key);
                cache.Add(snapshot);
                if (cache.Count > 4)
                {
                    cache.RemoveAt(0);
                }
            }

            return snapshot;
        }

        private static IEnumerable<PartChange> Compare(IReadOnlyDictionary<string, ElementPart> before, IReadOnlyDictionary<string, ElementPart> after)
        {
            foreach (var part in after.Values)
            {
                if (!before.TryGetValue(part.Key, out var old))
                {
                    yield return new PartChange { Key = part.Key, Kind = "added" };
                }
                else if (old.Text != part.Text)
                {
                    yield return new PartChange { Key = part.Key, Kind = "modified" };
                }
            }

            foreach (var part in before.Values.Where(p => !after.ContainsKey(p.Key)))
            {
                yield return new PartChange { Key = part.Key, Kind = "removed" };
            }
        }

        private static int CategoryRank(string category)
        {
            var index = Array.IndexOf(CategoryOrder, category);
            return index < 0 ? CategoryOrder.Length : index;
        }

        private static string FileStamp(string path)
        {
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? info.LastWriteTimeUtc.Ticks + ":" + info.Length : "missing";
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                return "unknown";
            }
        }

        private sealed class Snapshot
        {
            public string Key { get; set; }

            public string Stamp { get; set; }

            public string FileStamp { get; set; }

            public DateTime LoadedUtc { get; set; }

            public VersionedFile File { get; set; }

            public bool Truncated { get; set; }

            /// <summary>Oldest first; the working copy (if changed) last.</summary>
            public List<HistoryCommit> Entries { get; } = new List<HistoryCommit>();

            public Dictionary<string, IReadOnlyDictionary<string, ElementPart>> Versions { get; } =
                new Dictionary<string, IReadOnlyDictionary<string, ElementPart>>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public sealed class ElementHistory
    {
        public string ElementId { get; set; }

        public string Title { get; set; }

        public string Kind { get; set; }

        /// <summary>File path relative to the repository root.</summary>
        public string File { get; set; }

        public string Repository { get; set; }

        public bool IsVersioned { get; set; }

        public bool Truncated { get; set; }

        public List<HistoryPart> Parts { get; } = new List<HistoryPart>();

        /// <summary>Newest first (the working copy, when changed, comes first).</summary>
        public List<HistoryCommit> Commits { get; } = new List<HistoryCommit>();

        public List<Notice> Notices { get; } = new List<Notice>();

        public long ElapsedMilliseconds { get; set; }
    }

    public sealed class HistoryPart
    {
        public string Key { get; set; }

        public string Category { get; set; }

        public string Name { get; set; }

        public bool IsCode { get; set; }

        /// <summary>False for parts that existed in the past but are gone now.</summary>
        public bool Exists { get; set; }

        /// <summary>Number of loaded commits that changed the part.</summary>
        public int Changes { get; set; }
    }

    public sealed class HistoryCommit
    {
        public string Hash { get; set; }

        public string Author { get; set; }

        public string Email { get; set; }

        public DateTimeOffset Date { get; set; }

        public string Subject { get; set; }

        public List<PartChange> Changes { get; set; } = new List<PartChange>();
    }

    public sealed class PartChange
    {
        public string Key { get; set; }

        /// <summary>added, modified or removed.</summary>
        public string Kind { get; set; }
    }

    public sealed class PartDiff
    {
        public string Key { get; set; }

        public string Hash { get; set; }

        public string Name { get; set; }

        public bool IsCode { get; set; }

        /// <summary>added, modified, removed, unchanged, absent, or present (oldest loaded commit of a truncated history).</summary>
        public string Kind { get; set; }

        public List<DiffRow> Rows { get; set; } = new List<DiffRow>();
    }
}
