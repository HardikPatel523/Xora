using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Xora.Analysis;
using Xora.Core;
using Xora.Metadata;

namespace Xora.Tests
{
    [TestClass]
    public class LineDiffTests
    {
        [TestMethod]
        public void PairsChangedLines_AndFoldsUnchangedContext()
        {
            var before = Enumerable.Range(1, 20).Select(i => "line " + i).ToList();
            var after = before.ToList();
            after[9] = "line 10 changed";
            after.Insert(15, "inserted");

            var rows = LineDiff.Compute(before, after, context: 2);

            var mod = rows.Single(r => r.Type == "mod");
            Assert.AreEqual("line 10", mod.Left);
            Assert.AreEqual("line 10 changed", mod.Right);
            Assert.AreEqual(10, mod.LeftNo);
            Assert.AreEqual(10, mod.RightNo);
            var add = rows.Single(r => r.Type == "add");
            Assert.AreEqual("inserted", add.Right);
            Assert.AreEqual(0, add.LeftNo);
            Assert.IsTrue(rows.First().Type == "skip" && rows.First().Count == 7, "lines 1-7 are folded");
            Assert.IsTrue(rows.Count(r => r.Type == "skip") >= 2);
        }

        [TestMethod]
        public void WholeText_KeepsEveryLine()
        {
            var before = Enumerable.Range(1, 20).Select(i => "line " + i).ToList();
            var after = before.ToList();
            after[9] = "line 10 changed";

            var rows = LineDiff.Compute(before, after, LineDiff.WholeText);

            Assert.AreEqual(20, rows.Count, "every line, nothing folded");
            Assert.IsFalse(rows.Any(r => r.Type == "skip"));
            Assert.AreEqual(19, rows.Count(r => r.Type == "eq"));
            Assert.AreEqual("mod", rows[9].Type);
        }

        [TestMethod]
        public void AddedAndRemovedParts_AreAllAddsOrDeletes()
        {
            CollectionAssert.AreEqual(new[] { "add", "add" }, LineDiff.Compute(new string[0], new[] { "a", "b" }).Select(r => r.Type).ToArray());
            CollectionAssert.AreEqual(new[] { "del" }, LineDiff.Compute(new[] { "a" }, null).Select(r => r.Type).ToArray());
            Assert.AreEqual(0, LineDiff.Lines(null).Count);
            CollectionAssert.AreEqual(new[] { "a", "b" }, LineDiff.Lines("a\r\nb\r\n").ToArray());
        }
    }

    [TestClass]
    public class ElementPartReaderTests
    {
        private const string Table = @"<?xml version=""1.0"" encoding=""utf-8""?>
<AxTable xmlns:i=""http://www.w3.org/2001/XMLSchema-instance"">
  <Name>CsInvLenTrns</Name>
  <SourceCode>
    <Declaration><![CDATA[public class CsInvLenTrns extends common
{
}]]></Declaration>
    <Methods>
      <Method><Name>insert</Name><Source><![CDATA[public void insert()
{
    super();
}]]></Source></Method>
    </Methods>
  </SourceCode>
  <Label>@I4C:Lengths</Label>
  <TableGroup>Transaction</TableGroup>
  <Fields>
    <AxTableField xmlns="""" i:type=""AxTableFieldString"">
      <Name>LengthId</Name>
      <ExtendedDataType>CsInvLengthId</ExtendedDataType>
      <Mandatory>Yes</Mandatory>
    </AxTableField>
    <AxTableField xmlns="""" i:type=""AxTableFieldReal"">
      <Name>Qty</Name>
    </AxTableField>
  </Fields>
  <FieldGroups>
    <AxTableFieldGroup>
      <Name>Overview</Name>
      <Fields>
        <AxTableFieldGroupField><DataField>LengthId</DataField></AxTableFieldGroupField>
      </Fields>
    </AxTableFieldGroup>
  </FieldGroups>
  <Indexes />
</AxTable>";

        [TestMethod]
        public void Table_HasCodePropertiesFieldsAndFieldGroups()
        {
            var parts = ElementPartReader.Read(Table, "/Tables/CsInvLenTrns");

            Assert.IsTrue(parts["Declaration"].IsCode);
            Assert.AreEqual("insert", parts["/Tables/CsInvLenTrns/Methods/insert"].Name);
            StringAssert.Contains(parts["/Tables/CsInvLenTrns/Methods/insert"].Text, "super();");
            Assert.AreEqual("Label: @I4C:Lengths\nTableGroup: Transaction", parts["Properties"].Text);
            var field = parts["Fields/LengthId"];
            Assert.AreEqual("Fields", field.Category);
            Assert.IsFalse(field.IsCode);
            Assert.AreEqual("Name: LengthId\nExtendedDataType: CsInvLengthId\nMandatory: Yes", field.Text);
            Assert.IsTrue(parts.ContainsKey("Fields/Qty"));
            StringAssert.Contains(parts["FieldGroups/Overview"].Text, "DataField: LengthId");
        }

        [TestMethod]
        public void Form_ControlsExcludeTheirChildren_AndBadXmlIsEmpty()
        {
            var form = @"<AxForm><Name>F</Name><SourceCode><Methods /></SourceCode>
<DataSources><AxFormDataSource><Name>CsInvLenTrns</Name><Table>CsInvLenTrns</Table></AxFormDataSource></DataSources>
<Design><Caption>@I4C:F</Caption><Controls>
  <AxFormControl><Name>Tab</Name><Type>Tab</Type><Controls><AxFormControl><Name>Grid</Name><Type>Grid</Type></AxFormControl></Controls></AxFormControl>
</Controls></Design></AxForm>";

            var parts = ElementPartReader.Read(form, "/Forms/F");

            Assert.AreEqual("Name: CsInvLenTrns\nTable: CsInvLenTrns", parts["DataSources/CsInvLenTrns"].Text);
            Assert.AreEqual("Name: Tab\nType: Tab", parts["Controls/Tab"].Text, "a control's own text excludes its child controls");
            Assert.IsTrue(parts.ContainsKey("Controls/Grid"));
            Assert.AreEqual("Caption: @I4C:F", parts["Design"].Text);
            Assert.AreEqual(0, ElementPartReader.Read("<not xml", "/Forms/F").Count);
        }
    }

    [TestClass]
    public class GitVersionControlTests
    {
        [TestMethod]
        public void OnlyReadOnlySubcommandsAreAllowed()
        {
            CollectionAssert.AreEquivalent(new[] { "log", "cat-file", "show", "remote" }, GitVersionControl.AllowedCommands.ToArray());
            foreach (var bad in new[] { "commit", "push", "fetch", "pull", "checkout", "reset", "config", "gc", "clean", "rm", "add", "tag", "branch", "merge", "rebase", "stash" })
            {
                Assert.ThrowsException<InvalidOperationException>(() => GitVersionControl.BuildArguments(@"C:\Repo", new[] { bad }), bad);
            }

            Assert.ThrowsException<InvalidOperationException>(() => GitVersionControl.BuildArguments(@"C:\Repo", new[] { "remote", "add", "x", "y" }));
            Assert.ThrowsException<InvalidOperationException>(() => GitVersionControl.BuildArguments(@"C:\Repo", new[] { "remote", "set-url", "origin" }));
        }

        [TestMethod]
        public void Arguments_DisableExternalToolsAndTrustOnlyThisRepository()
        {
            var args = GitVersionControl.BuildArguments(@"C:\AOSService\PackagesLocalDirectory\I4C", new[] { "log", "-n", "1" });

            CollectionAssert.IsSubsetOf(new[] { "--no-pager", "safe.directory=C:/AOSService/PackagesLocalDirectory/I4C", "core.fsmonitor=false" }, args.ToArray());
            Assert.IsFalse(args.Contains("safe.directory=*"), "never trust every repository");
            CollectionAssert.AreEqual(new[] { "log", "-n", "1" }, args.Skip(args.Count - 3).ToArray());
        }

        [DataTestMethod]
        [DataRow("plain", "plain")]
        [DataRow("with space", "\"with space\"")]
        [DataRow("a\"b", "\"a\\\"b\"")]
        [DataRow(@"C:\dir with space\", "\"C:\\dir with space\\\\\"")]
        [DataRow("", "\"\"")]
        public void Quote_FollowsWindowsArgumentRules(string input, string expected)
        {
            Assert.AreEqual(expected, GitVersionControl.Quote(input));
        }

        [TestMethod]
        public void CommitUrl_AzureDevOpsAndGitHubOnly_CredentialsStripped()
        {
            Assert.AreEqual("https://innovitesax7.visualstudio.com/CsAX7/_git/I4C/commit/876c8dbb0",
                GitVersionControl.CommitUrl("https://innovitesax7.visualstudio.com/CsAX7/_git/I4C", "876c8dbb0"));
            Assert.AreEqual("https://dev.azure.com/org/proj/_git/repo/commit/abcdef1",
                GitVersionControl.CommitUrl("https://user:secret@dev.azure.com/org/proj/_git/repo", "abcdef1"));
            Assert.AreEqual("https://github.com/HardikPatel523/Xora/commit/abcdef1", GitVersionControl.CommitUrl("https://github.com/HardikPatel523/Xora.git", "abcdef1"));
            Assert.IsNull(GitVersionControl.CommitUrl("http://dev.azure.com/org/proj/_git/repo", "abcdef1"), "https only");
            Assert.IsNull(GitVersionControl.CommitUrl("git@github.com:a/b.git", "abcdef1"));
            Assert.IsNull(GitVersionControl.CommitUrl("https://evil.example.com/x", "abcdef1"), "unknown hosts are not opened");
            Assert.IsNull(GitVersionControl.CommitUrl("https://github.com/a/b", "not-a-hash"));
        }

        [TestMethod]
        public void Locate_FindsTheRepositoryRootByWalkingUp()
        {
            var root = Path.Combine(Path.GetTempPath(), "XoraGit_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, ".git"));
            Directory.CreateDirectory(Path.Combine(root, "I4C", "AxTable"));
            var file = Path.Combine(root, "I4C", "AxTable", "T.xml");
            File.WriteAllText(file, "<AxTable />");
            try
            {
                var located = new GitVersionControl("git.exe").Locate(file);
                Assert.AreEqual(root, located.RepositoryRoot);
                Assert.AreEqual("I4C/AxTable/T.xml", located.RelativePath);
                Assert.IsNull(new GitVersionControl("git.exe").Locate(Path.Combine(Path.GetTempPath(), "nowhere", "x.xml")));
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }
    }

    [TestClass]
    public class HistoryServiceTests
    {
        private const string Element = "/Tables/T";
        private const string File = @"C:\Repo\M\AxTable\T.xml";

        private static string Xml(string insertBody, bool withQty, string label = "@L1") => $@"<AxTable xmlns:i=""http://www.w3.org/2001/XMLSchema-instance""><Name>T</Name>
<SourceCode><Methods><Method><Name>insert</Name><Source><![CDATA[public void insert()
{{
{insertBody}
}}]]></Source></Method></Methods></SourceCode><Label>{label}</Label>
<Fields><AxTableField><Name>Id</Name><Mandatory>Yes</Mandatory></AxTableField>{(withQty ? "<AxTableField><Name>Qty</Name></AxTableField>" : string.Empty)}</Fields></AxTable>";

        private static (HistoryService Service, FakeVersionControl Vcs) Create(string working)
        {
            var vcs = new FakeVersionControl(File)
                .Commit("c1", "Ana", "Create T", Xml("    super();", false))
                .Commit("c2", "Ben", "Add Qty", Xml("    super();", true))
                .Commit("c3", "Ana", "Validate before insert", Xml("    this.validate();\n    super();", true))
                .Commit("c4", "Cy", "Relabel", Xml("    this.validate();\n    super();", true, "@L2"));
            var service = new HistoryService(vcs, p => p.Value == Element ? File : null, ElementPartReader.Read, path => working);
            return (service, vcs);
        }

        [TestMethod]
        public async Task ElementHistory_RecordsWhichPartsEachCommitChanged()
        {
            var (service, _) = Create(Xml("    this.validate();\n    super();", true, "@L2"));

            var history = await service.GetHistoryAsync(Element + "/Methods/insert", 100, CancellationToken.None);

            Assert.IsTrue(history.IsVersioned);
            CollectionAssert.AreEqual(new[] { "c4", "c3", "c2", "c1" }, history.Commits.Select(c => c.Hash).ToArray(), "newest first; no working-copy entry when nothing is uncommitted");
            CollectionAssert.AreEquivalent(new[] { "Properties" }, history.Commits[0].Changes.Select(c => c.Key).ToArray());
            CollectionAssert.AreEquivalent(new[] { Element + "/Methods/insert" }, history.Commits[1].Changes.Select(c => c.Key).ToArray());
            Assert.AreEqual("added", history.Commits[2].Changes.Single().Kind);
            Assert.AreEqual("Fields/Qty", history.Commits[2].Changes.Single().Key);
            Assert.IsTrue(history.Commits[3].Changes.All(c => c.Kind == "added"), "the first commit adds every part");
            var insert = history.Parts.Single(p => p.Key == Element + "/Methods/insert");
            Assert.AreEqual(2, insert.Changes, "created in c1, changed in c3");
            Assert.IsTrue(insert.IsCode && insert.Exists);
            Assert.AreEqual("Methods", history.Parts[0].Category, "code first");
        }

        [TestMethod]
        public async Task PartDiff_ShowsBeforeAndAfterOfThatPartOnly()
        {
            var (service, _) = Create(null);

            var diff = await service.GetDiffAsync(Element, Element + "/Methods/insert", "c3", 100, CancellationToken.None);

            Assert.AreEqual("modified", diff.Kind);
            Assert.IsTrue(diff.IsCode);
            Assert.IsTrue(diff.Rows.Any(r => r.Type == "add" && r.Right == "    this.validate();"));
            var field = await service.GetDiffAsync(Element, "Fields/Qty", "c2", 100, CancellationToken.None);
            Assert.AreEqual("added", field.Kind);
            Assert.AreEqual("unchanged", (await service.GetDiffAsync(Element, "Fields/Id", "c4", 100, CancellationToken.None)).Kind);
            Assert.IsFalse(diff.Rows.Any(r => r.Type == "skip"), "every line is sent; the viewer folds for 'changes only'");
        }

        [TestMethod]
        public async Task SourcePart_IsTheWholeCodeWithTheCommitsChanges()
        {
            var (service, _) = Create(null);

            var diff = await service.GetDiffAsync(Element, HistoryService.SourcePart, "c3", 100, CancellationToken.None);

            Assert.AreEqual("modified", diff.Kind);
            Assert.IsTrue(diff.IsCode);
            Assert.AreEqual("All X++ code", diff.Name);
            Assert.AreEqual("public void insert()", diff.Rows[0].Right, "the code starts with the first method");
            Assert.IsTrue(diff.Rows.Any(r => r.Type == "add" && r.Right == "    this.validate();"));
            Assert.AreEqual("unchanged", (await service.GetDiffAsync(Element, HistoryService.SourcePart, "c4", 100, CancellationToken.None)).Kind, "a relabel does not change the code");
            Assert.AreEqual("added", (await service.GetDiffAsync(Element, HistoryService.SourcePart, "c1", 100, CancellationToken.None)).Kind);
        }

        [TestMethod]
        public async Task UncommittedChanges_AppearAsTheWorkingCopy()
        {
            var (service, _) = Create(Xml("    this.validate();\n    super();", false, "@L2"));

            var history = await service.GetHistoryAsync(Element, 100, CancellationToken.None);

            Assert.AreEqual(HistoryService.WorkingCopy, history.Commits[0].Hash);
            Assert.AreEqual("removed", history.Commits[0].Changes.Single(c => c.Key == "Fields/Qty").Kind);
            Assert.IsFalse(history.Parts.Single(p => p.Key == "Fields/Qty").Exists);
            Assert.AreEqual("removed", (await service.GetDiffAsync(Element, "Fields/Qty", HistoryService.WorkingCopy, 100, CancellationToken.None)).Kind);
        }

        [TestMethod]
        public async Task TruncatedHistory_ClaimsNoChangesForTheOldestLoadedCommit()
        {
            var (service, _) = Create(null);

            var history = await service.GetHistoryAsync(Element, 2, CancellationToken.None);

            CollectionAssert.AreEqual(new[] { "c4", "c3" }, history.Commits.Select(c => c.Hash).ToArray());
            Assert.AreEqual(0, history.Commits[1].Changes.Count, "c3's predecessor is not loaded");
            Assert.IsTrue(history.Truncated);
            Assert.IsTrue(history.Notices.Any(n => n.Text.Contains("latest 2 commits")));
        }

        [TestMethod]
        public async Task UnversionedOrMissingFiles_SaySo()
        {
            var service = new HistoryService(new FakeVersionControl(null), p => p.Value == Element ? File : null, ElementPartReader.Read, path => null);

            var unversioned = await service.GetHistoryAsync(Element, 100, CancellationToken.None);
            var missing = await service.GetHistoryAsync("/Tables/Nope", 100, CancellationToken.None);

            Assert.IsFalse(unversioned.IsVersioned);
            Assert.IsTrue(unversioned.Notices.Any(n => n.Text.Contains("not in a Git repository")));
            Assert.IsTrue(missing.Notices.Any(n => n.Text.Contains("not found")));
        }
    }

    /// <summary>In-memory version history of one file.</summary>
    internal sealed class FakeVersionControl : IVersionControl
    {
        private readonly string file;
        private readonly List<(FileCommit Commit, string Content)> commits = new List<(FileCommit, string)>();

        public FakeVersionControl(string file)
        {
            this.file = file;
        }

        public FakeVersionControl Commit(string hash, string author, string subject, string content)
        {
            commits.Add((new FileCommit { Hash = hash, Author = author, Subject = subject, Date = new DateTimeOffset(2026, 1, commits.Count + 1, 9, 0, 0, TimeSpan.Zero), Path = "M/AxTable/T.xml" }, content));
            return this;
        }

        public VersionedFile Locate(string filePath) =>
            file != null && string.Equals(filePath, file, StringComparison.OrdinalIgnoreCase)
                ? new VersionedFile { RepositoryRoot = @"C:\Repo", RelativePath = "M/AxTable/T.xml", FullPath = filePath }
                : null;

        public Task<IReadOnlyList<FileCommit>> GetFileHistoryAsync(VersionedFile f, int maxCommits, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<FileCommit>>(commits.AsEnumerable().Reverse().Take(maxCommits).Select(c => c.Commit).ToList());

        public Task<IReadOnlyDictionary<string, string>> GetFileContentsAsync(VersionedFile f, IReadOnlyList<FileCommit> wanted, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(commits.Where(c => wanted.Any(w => w.Hash == c.Commit.Hash)).ToDictionary(c => c.Commit.Hash, c => c.Content));

        public Task<CommitDetail> GetCommitAsync(VersionedFile f, string hash, CancellationToken cancellationToken) =>
            Task.FromResult(new CommitDetail { Hash = hash, Message = commits.First(c => c.Commit.Hash == hash).Commit.Subject, Files = new[] { new CommitFile { Status = "M", Path = "M/AxTable/T.xml" } } });

        public Task<string> GetCommitUrlAsync(VersionedFile f, string hash, CancellationToken cancellationToken) => Task.FromResult("https://dev.azure.com/o/p/_git/r/commit/" + hash);
    }

    /// <summary>Real local Git history of the I4C model (read-only); Inconclusive when the repository is not on this machine.</summary>
    [TestClass]
    [TestCategory("Integration")]
    public class HistoryIntegrationTests
    {
        private const string Repo = @"C:\AOSService\PackagesLocalDirectory\I4C";
        private const string Table = Repo + @"\I4C\AxTable\CsInvLenTrns.xml";

        public TestContext TestContext { get; set; }

        [TestMethod]
        public async Task I4CTable_HasCommitsPartsAndPerPartHistory()
        {
            var git = new GitVersionControl();
            if (!git.Available || !System.IO.File.Exists(Table))
            {
                Assert.Inconclusive("Git or the I4C repository is not available on this machine.");
            }

            var service = new HistoryService(git, p => p.Value == "/Tables/CsInvLenTrns" ? Table : null, ElementPartReader.Read);
            var watch = Stopwatch.StartNew();
            var history = await service.GetHistoryAsync("/Tables/CsInvLenTrns", HistoryService.DefaultMaxCommits, CancellationToken.None);
            TestContext.WriteLine($"CsInvLenTrns: {history.Commits.Count} commits, {history.Parts.Count} parts in {watch.ElapsedMilliseconds} ms (git: {git.GitPath})");
            foreach (var part in history.Parts.OrderByDescending(p => p.Changes).Take(8))
            {
                TestContext.WriteLine($"  {part.Category,-12} {part.Name,-40} changed in {part.Changes} commits{(part.Exists ? string.Empty : " (removed)")}");
            }

            Assert.IsTrue(history.IsVersioned);
            Assert.IsTrue(history.Commits.Count > 50, "CsInvLenTrns has a long history");
            Assert.IsTrue(history.Parts.Any(p => p.Category == "Fields") && history.Parts.Any(p => p.Category == "Methods"));
            Assert.IsTrue(history.Commits.Count(c => c.Changes.Count > 0) > history.Commits.Count / 2, "most commits change at least one part");

            var busiest = history.Parts.Where(p => p.Category == "Methods").OrderByDescending(p => p.Changes).First();
            var change = history.Commits.First(c => c.Changes.Any(x => x.Key == busiest.Key && x.Kind == "modified"));
            watch.Restart();
            var diff = await service.GetDiffAsync("/Tables/CsInvLenTrns", busiest.Key, change.Hash, HistoryService.DefaultMaxCommits, CancellationToken.None);
            TestContext.WriteLine($"diff {busiest.Name} @ {change.Hash.Substring(0, 9)} ({change.Author}, {change.Subject}): {diff.Rows.Count} rows in {watch.ElapsedMilliseconds} ms (cached)");
            Assert.AreEqual("modified", diff.Kind);
            Assert.IsTrue(diff.Rows.Any(r => r.Type != "eq" && r.Type != "skip"));

            var commit = await service.GetCommitAsync("/Tables/CsInvLenTrns", change.Hash, CancellationToken.None);
            TestContext.WriteLine($"commit files: {commit.Files.Count}; url: {await service.GetCommitUrlAsync("/Tables/CsInvLenTrns", change.Hash, CancellationToken.None)}");
            Assert.IsTrue(commit.Files.Any(f => f.Path.EndsWith("CsInvLenTrns.xml", StringComparison.OrdinalIgnoreCase)));
        }
    }
}
