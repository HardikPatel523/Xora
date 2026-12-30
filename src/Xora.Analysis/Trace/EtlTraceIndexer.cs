using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace Xora.Analysis.Trace
{
    /// <summary>
    /// Builds the execution tree of a D365 F&amp;O trace (.etl) from its raw events:
    /// <list type="bullet">
    /// <item><c>XppMethodEnter</c>/<c>XppMethodExit</c> (Microsoft-Dynamics-AX-XppExecutionTraces) form a call stack per
    /// process and thread; each call becomes a node under its caller, in execution order.</item>
    /// <item><c>AosSqlStatementInputBind</c> events precede their statement on the same thread and are attached to the next
    /// <c>AosSqlStatementExecutionLatency</c>, which becomes a SQL node under the running method.
    /// <c>AosSqlRowFetchLatency</c> adds to the last statement of the thread.</item>
    /// <item><c>AosSessionManagementInfo</c> maps session ids to user ids.</item>
    /// </list>
    /// Top-level calls are grouped by session and request. Calls without an exit are closed at the trace end (or when
    /// the thread starts another request) and flagged; exits without an enter (calls already running when the trace
    /// started) are counted and skipped. Everything stays on the local disk.
    /// </summary>
    public sealed unsafe class EtlTraceIndexer
    {
        private const string XppProvider = "Microsoft-Dynamics-AX-XppExecutionTraces";
        private const string AosProvider = "Microsoft-Dynamics-AX-ExecutionTraces";
        private const string AppPrefix = "Dynamics.AX.Application.";
        private const int MaxDepth = 4096;
        private const int MaxBindsPerThread = 2048;

        private readonly EtwManifest manifest;
        private TraceIndex index;
        private Decoded enter, exit, bind, statement, fetch, sessionInfo;
        private readonly EtwFieldSpan[] spans = new EtwFieldSpan[64];
        private readonly Dictionary<long, ThreadState> threads = new Dictionary<long, ThreadState>();
        private readonly Dictionary<string, int> sessionByKey = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<(int Session, Guid Request), Parent> requests = new Dictionary<(int, Guid), Parent>();
        private readonly Dictionary<int, Parent> sessionParents = new Dictionary<int, Parent>();
        private readonly Dictionary<string, string> userBySession = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, ushort> modelByFile = new Dictionary<int, ushort>();
        private readonly Dictionary<string, ushort> modelByName = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, TraceAggregate> methodTotals = new Dictionary<int, TraceAggregate>();
        private readonly Dictionary<int, TraceAggregate> sqlTotals = new Dictionary<int, TraceAggregate>();
        private readonly Dictionary<string, int> methodNameCache = new Dictionary<string, int>(StringComparer.Ordinal);
        private Parent root;
        private long firstTimestamp = -1;
        private long lastTimestamp;
        private long requestSwitches;

        private sealed class Decoded
        {
            public Guid Provider;
            public ushort Id;
            public EtwEventLayout Layout;
            public int Last;
            public readonly Dictionary<string, int> Fields = new Dictionary<string, int>(StringComparer.Ordinal);

            public int this[string name] => Fields.TryGetValue(name, out var i) ? i : -1;
        }

        private struct Frame
        {
            public int Node;
            public int NameId;
            public long Start;
            public long ChildTime;
            public ulong ModelMask;
            public int LastChild;
            public TraceNodeFlags Flags;
        }

        private sealed class Parent
        {
            public int Node;
            public int LastChild;
            public long First = long.MaxValue;
            public long End;
            public ulong ModelMask;
        }

        private sealed class ThreadState
        {
            public Frame[] Stack = new Frame[64];
            public int Depth;
            public Guid Request;
            public int Session = -1;
            public Parent RequestParent;
            public readonly List<(short Column, short Type, int Length, string Value)> Binds = new List<(short, short, int, string)>();
            public int LastSql = -1;
        }

        public EtlTraceIndexer(EtwManifest manifest)
        {
            this.manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
        }

        /// <summary>Checks that the manifests describe the events the tree needs; returns a problem or null.</summary>
        public static string CheckManifest(EtwManifest manifest)
        {
            var missing = new[] { (XppProvider, "XppMethodEnter"), (XppProvider, "XppMethodExit"), (AosProvider, "AosSqlStatementExecutionLatency"), (AosProvider, "AosSqlStatementInputBind") }
                .Where(e => manifest.FindByName(e.Item1, e.Item2) == null).Select(e => e.Item2).ToList();
            return missing.Count == 0 ? null : "The instrumentation manifests do not describe " + string.Join(", ", missing) + ".";
        }

        /// <summary>Reads <paramref name="etlFile"/> and writes the index into a new folder under <paramref name="rootFolder"/>.</summary>
        public TraceIndex Build(string etlFile, string rootFolder, IProgress<double> progress, CancellationToken cancellationToken)
        {
            var problem = CheckManifest(manifest);
            if (problem != null)
            {
                throw new InvalidDataException(problem);
            }

            var watch = Stopwatch.StartNew();
            index = TraceIndex.Create(rootFolder);
            try
            {
                index.SourceFile = etlFile;
                index.SourceBytes = new FileInfo(etlFile).Length;
                Prepare();
                EtwFileReader.Read(etlFile, OnEvent, progress, cancellationToken);
                Finish();
                index.ElapsedMilliseconds = watch.ElapsedMilliseconds;
                return index;
            }
            catch
            {
                index.Dispose();
                throw;
            }
        }

        /// <summary>Feeds one event (tests drive the indexer with synthetic records through this).</summary>
        internal void Start(string rootFolder)
        {
            index = TraceIndex.Create(rootFolder);
            Prepare();
        }

        internal TraceIndex Complete()
        {
            Finish();
            return index;
        }

        private void Prepare()
        {
            enter = Resolve(XppProvider, "XppMethodEnter", "methodName", "fileName", "lineNumber", "sessionId", "requestId");
            exit = Resolve(XppProvider, "XppMethodExit", "methodName", "requestId");
            bind = Resolve(AosProvider, "AosSqlStatementInputBind", "sqlColumnId", "parameterLength", "parameterType", "parameterValue", "sessionId");
            statement = Resolve(AosProvider, "AosSqlStatementExecutionLatency", "sqlStatement", "preparationTimeSeconds", "executionTimeSeconds", "isModelDatabase", "buildVersion", "sessionId", "requestId");
            fetch = Resolve(AosProvider, "AosSqlRowFetchLatency", "executionTimeSeconds");
            sessionInfo = Resolve(AosProvider, "AosSessionManagementInfo", "sessionId", "userId");

            // Node 0 is the trace root; its children are the sessions. Link value 0 therefore means "none".
            var id = index.Nodes.Add();
            ref var node = ref index.Node(id);
            node.Kind = TraceNodeKind.Session;
            node.Name = index.Strings.Add("Trace", true);
            node.Session = -1;
            root = new Parent { Node = id };
        }

        private Decoded Resolve(string provider, string symbol, params string[] fields)
        {
            var found = manifest.FindByName(provider, symbol);
            if (found == null)
            {
                return null;
            }

            var d = new Decoded { Provider = found.Value.Provider, Id = found.Value.Id, Layout = found.Value.Layout, Last = -1 };
            foreach (var f in fields)
            {
                var i = d.Layout.IndexOf(f);
                if (i >= 0)
                {
                    d.Fields[f] = i;
                    d.Last = Math.Max(d.Last, i);
                }
            }

            return d;
        }

        private static bool Is(Decoded d, ref EtwRecord r) => d != null && r.Id == d.Id && r.Provider == d.Provider;

        internal void OnEvent(ref EtwRecord r)
        {
            if (firstTimestamp < 0)
            {
                firstTimestamp = r.Timestamp;
                index.StartUtc = DateTime.FromFileTimeUtc(r.Timestamp);
            }

            if (r.Timestamp > lastTimestamp)
            {
                lastTimestamp = r.Timestamp;
            }

            index.Events++;
            Decoded d;
            if (Is(enter, ref r))
            {
                d = enter;
            }
            else if (Is(exit, ref r))
            {
                d = exit;
            }
            else if (Is(bind, ref r))
            {
                d = bind;
            }
            else if (Is(statement, ref r))
            {
                d = statement;
            }
            else if (Is(fetch, ref r))
            {
                d = fetch;
            }
            else if (Is(sessionInfo, ref r))
            {
                d = sessionInfo;
            }
            else
            {
                return;
            }

            if (d.Last < 0 || !EtwManifest.Locate(d.Layout, r.UserData, r.UserDataLength, spans, d.Last))
            {
                index.Undecoded++;
                return;
            }

            var time = r.Timestamp - firstTimestamp;
            var key = ((long)r.ProcessId << 32) | (uint)r.ThreadId;
            if (!threads.TryGetValue(key, out var thread))
            {
                threads[key] = thread = new ThreadState();
            }

            if (d == enter)
            {
                OnEnter(thread, ref r, time);
            }
            else if (d == exit)
            {
                OnExit(thread, ref r, time);
            }
            else if (d == bind)
            {
                if (thread.Binds.Count < MaxBindsPerThread)
                {
                    thread.Binds.Add(((short)Number(d, "sqlColumnId", ref r), (short)Number(d, "parameterType", ref r), (int)Number(d, "parameterLength", ref r), Text(d, "parameterValue", ref r)));
                }
            }
            else if (d == statement)
            {
                OnStatement(thread, ref r, time);
            }
            else if (d == fetch)
            {
                if (thread.LastSql > 0)
                {
                    ref var sql = ref index.Node(thread.LastSql);
                    sql.FetchCount++;
                    sql.FetchTime += Ticks(Number(d, "executionTimeSeconds", ref r));
                }
            }
            else
            {
                var session = Text(d, "sessionId", ref r);
                var user = Text(d, "userId", ref r);
                if (!string.IsNullOrEmpty(session) && !string.IsNullOrEmpty(user))
                {
                    userBySession[session] = user;
                }
            }
        }

        private void OnEnter(ThreadState thread, ref EtwRecord r, long time)
        {
            var request = Guid(enter, "requestId", ref r);
            var sessionKey = Pooled(enter, "sessionId", ref r);
            if (thread.Depth > 0 && request != System.Guid.Empty && thread.Request != System.Guid.Empty && request != thread.Request)
            {
                // The thread serves another request although calls of the previous one are still open: their exits were lost.
                requestSwitches++;
                CloseAll(thread, time);
            }

            var rawName = Pooled(enter, "methodName", ref r);
            var nameId = MethodNameId(rawName);
            var file = index.Strings.Add(Pooled(enter, "fileName", ref r), true);
            var model = ModelOf(file);
            int parentNode;
            if (thread.Depth == 0)
            {
                var session = SessionIndex(sessionKey);
                thread.Request = request;
                thread.Session = session;
                thread.RequestParent = RequestParent(session, request, time);
                parentNode = thread.RequestParent.Node;
            }
            else
            {
                parentNode = thread.Stack[thread.Depth - 1].Node;
            }

            var id = index.Nodes.Add();
            ref var node = ref index.Node(id);
            node.Kind = TraceNodeKind.Method;
            node.Parent = parentNode;
            node.Name = nameId;
            node.File = file;
            node.Line = (int)Number(enter, "lineNumber", ref r);
            node.Session = thread.Session;
            node.Model = model;
            node.Thread = r.ThreadId;
            node.Start = time;
            Link(thread, id, parentNode);
            index.MethodCalls++;
            if (model > 0)
            {
                index.Models[model].Calls++;
            }

            if (thread.Session >= 0)
            {
                index.Sessions[thread.Session].Calls++;
            }

            if (thread.Depth >= MaxDepth)
            {
                // Runaway recursion or lost exits: keep the node but do not nest deeper.
                node.Flags |= TraceNodeFlags.NoExit;
                return;
            }

            if (thread.Depth == thread.Stack.Length)
            {
                Array.Resize(ref thread.Stack, thread.Stack.Length * 2);
            }

            thread.Stack[thread.Depth++] = new Frame { Node = id, NameId = nameId, Start = time, ModelMask = TraceIndex.ModelBit(model) };
        }

        private void OnExit(ThreadState thread, ref EtwRecord r, long time)
        {
            if (thread.Depth == 0)
            {
                index.UnmatchedExits++;
                return;
            }

            var nameId = MethodNameId(Pooled(exit, "methodName", ref r));
            var depth = thread.Depth - 1;
            var limit = Math.Max(0, thread.Depth - 64);
            while (depth >= limit && thread.Stack[depth].NameId != nameId)
            {
                depth--;
            }

            if (depth < limit)
            {
                index.UnmatchedExits++;
                return;
            }

            while (thread.Depth - 1 > depth)
            {
                Pop(thread, time, TraceNodeFlags.NoExit);
            }

            Pop(thread, time, TraceNodeFlags.None);
        }

        private void OnStatement(ThreadState thread, ref EtwRecord r, long time)
        {
            if (index.BuildVersion == null)
            {
                var build = Text(statement, "buildVersion", ref r);
                index.BuildVersion = string.IsNullOrEmpty(build) ? null : build;
            }

            var prepare = Ticks(Number(statement, "preparationTimeSeconds", ref r));
            var duration = prepare + Ticks(Number(statement, "executionTimeSeconds", ref r));
            int parentNode;
            if (thread.Depth == 0)
            {
                var session = SessionIndex(Pooled(statement, "sessionId", ref r));
                var request = Guid(statement, "requestId", ref r);
                thread.Request = request;
                thread.Session = session;
                thread.RequestParent = RequestParent(session, request, time);
                parentNode = thread.RequestParent.Node;
            }
            else
            {
                parentNode = thread.Stack[thread.Depth - 1].Node;
            }

            var text = Text(statement, "sqlStatement", ref r);
            var id = index.Nodes.Add();
            ref var node = ref index.Node(id);
            node.Kind = TraceNodeKind.Sql;
            node.Parent = parentNode;
            node.Name = index.Strings.Add(text, true);
            node.Session = thread.Session;
            node.Thread = r.ThreadId;
            node.Start = Math.Max(0, time - duration);
            node.Duration = duration;
            node.Prepare = (int)Math.Min(int.MaxValue, prepare);
            if (statement["isModelDatabase"] >= 0 && Number(statement, "isModelDatabase", ref r) != 0)
            {
                node.Flags |= TraceNodeFlags.ModelDatabase;
            }

            node.File = index.Binds.Count;
            foreach (var b in thread.Binds.OrderBy(b => b.Column))
            {
                var bindId = index.Binds.Add();
                ref var record = ref index.Bind(bindId);
                record.Value = index.Strings.Add(b.Value, false);
                record.Column = b.Column;
                record.Type = b.Type;
                record.Length = b.Length;
                record.Sql = id;
            }

            node.Line = thread.Binds.Count;
            thread.Binds.Clear();
            thread.LastSql = id;
            Link(thread, id, parentNode);
            index.SqlStatements++;

            if (thread.Depth > 0)
            {
                ref var frame = ref thread.Stack[thread.Depth - 1];
                frame.ChildTime += duration;
                frame.Flags |= TraceNodeFlags.HasSql;
                Total(sqlTotals, node.Name, duration, duration, frame.NameId);
            }
            else
            {
                thread.RequestParent.End = Math.Max(thread.RequestParent.End, time);
                Total(sqlTotals, node.Name, duration, duration, -1);
            }
        }

        private void Link(ThreadState thread, int id, int parentNode)
        {
            int last;
            Parent synthetic = null;
            if (thread.Depth > 0 && thread.Stack[thread.Depth - 1].Node == parentNode)
            {
                last = thread.Stack[thread.Depth - 1].LastChild;
                thread.Stack[thread.Depth - 1].LastChild = id;
            }
            else
            {
                synthetic = thread.RequestParent;
                last = synthetic.LastChild;
                synthetic.LastChild = id;
                synthetic.First = Math.Min(synthetic.First, index.Node(id).Start);
            }

            if (last > 0)
            {
                index.Node(last).NextSibling = id;
            }
            else
            {
                index.Node(parentNode).FirstChild = id;
            }

            index.Node(parentNode).ChildCount++;
        }

        private void Pop(ThreadState thread, long time, TraceNodeFlags flags)
        {
            var frame = thread.Stack[--thread.Depth];
            ref var node = ref index.Node(frame.Node);
            node.Duration = Math.Max(0, time - frame.Start);
            node.ChildTime = frame.ChildTime;
            node.ModelMask = frame.ModelMask;
            node.Flags |= flags | frame.Flags;
            var callerName = -1;
            if (thread.Depth > 0)
            {
                ref var parent = ref thread.Stack[thread.Depth - 1];
                parent.ChildTime += node.Duration;
                parent.ModelMask |= frame.ModelMask;
                callerName = parent.NameId;
            }
            else if (thread.RequestParent != null)
            {
                thread.RequestParent.End = Math.Max(thread.RequestParent.End, time);
                thread.RequestParent.ModelMask |= frame.ModelMask;
            }

            if (thread.LastSql > 0 && index.Node(thread.LastSql).Parent == frame.Node)
            {
                thread.LastSql = -1;
            }

            var aggregate = Total(methodTotals, frame.NameId, node.Duration, node.Exclusive, -1);
            if (aggregate.FirstCaller < 0)
            {
                aggregate.FirstCaller = callerName;
            }

            if (aggregate.File < 0)
            {
                aggregate.File = node.File;
            }
        }

        private void CloseAll(ThreadState thread, long time)
        {
            while (thread.Depth > 0)
            {
                Pop(thread, time, TraceNodeFlags.NoExit);
                index.OpenAtEnd++;
            }

            thread.Binds.Clear();
            thread.LastSql = -1;
        }

        private static TraceAggregate Total(Dictionary<int, TraceAggregate> totals, int name, long duration, long exclusive, int caller)
        {
            if (!totals.TryGetValue(name, out var a))
            {
                totals[name] = a = new TraceAggregate { Name = name, FirstCaller = caller };
            }

            a.Count++;
            a.Total += duration;
            a.Exclusive += exclusive;
            a.Max = Math.Max(a.Max, duration);
            return a;
        }

        private Parent RequestParent(int session, Guid request, long time)
        {
            if (requests.TryGetValue((session, request), out var parent))
            {
                return parent;
            }

            var sessionParent = SessionParent(session, time);
            var id = index.Nodes.Add();
            ref var node = ref index.Node(id);
            node.Kind = TraceNodeKind.Request;
            node.Parent = sessionParent.Node;
            node.Session = session;
            node.Start = time;
            node.Name = index.Strings.Add(request == System.Guid.Empty ? "(no request id)" : request.ToString("D"), true);
            LinkSynthetic(sessionParent, id);
            parent = new Parent { Node = id, First = time };
            requests[(session, request)] = parent;
            return parent;
        }

        private Parent SessionParent(int session, long time)
        {
            if (sessionParents.TryGetValue(session, out var parent))
            {
                return parent;
            }

            var id = index.Nodes.Add();
            ref var node = ref index.Node(id);
            node.Kind = TraceNodeKind.Session;
            node.Session = session;
            node.Start = time;
            node.Name = index.Strings.Add(index.Sessions[session].Key, true);
            LinkSynthetic(root, id);
            index.Sessions[session].Node = id;
            index.Roots.Add(id);
            parent = new Parent { Node = id, First = time };
            sessionParents[session] = parent;
            return parent;
        }

        private void LinkSynthetic(Parent parent, int id)
        {
            if (parent.LastChild > 0)
            {
                index.Node(parent.LastChild).NextSibling = id;
            }
            else
            {
                index.Node(parent.Node).FirstChild = id;
            }

            parent.LastChild = id;
            index.Node(parent.Node).ChildCount++;
        }

        private int SessionIndex(string key)
        {
            key = key ?? string.Empty;
            if (sessionByKey.TryGetValue(key, out var i))
            {
                return i;
            }

            i = index.Sessions.Count;
            index.Sessions.Add(new TraceSession { Index = i, Key = key, Label = SessionLabel(key) });
            sessionByKey[key] = i;
            return i;
        }

        /// <summary><c>5238@2784@@{GUID}</c> → <c>5238</c>; <c>initial@{GUID}</c> → <c>initial</c>; <c>@{GUID}</c> → <c>(unnumbered)</c>.</summary>
        public static string SessionLabel(string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return "(no session id)";
            }

            var at = key.IndexOf('@');
            var head = at < 0 ? key : key.Substring(0, at);
            return head.Length == 0 ? "(unnumbered)" : head;
        }

        /// <summary>The user GUID inside a session id (<c>…@{GUID}</c>), or null.</summary>
        public static string SessionUserGuid(string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return null;
            }

            var open = key.LastIndexOf('{');
            var close = key.LastIndexOf('}');
            return open >= 0 && close > open ? key.Substring(open + 1, close - open - 1).ToLowerInvariant() : null;
        }

        private int MethodNameId(string raw)
        {
            raw = raw ?? string.Empty;
            if (!methodNameCache.TryGetValue(raw, out var id))
            {
                var name = raw.StartsWith(AppPrefix, StringComparison.Ordinal) ? raw.Substring(AppPrefix.Length) : raw;
                methodNameCache[raw] = id = index.Strings.Add(name, true);
            }

            return id;
        }

        /// <summary>Model from <c>xppSource://Source/&lt;Model&gt;\AxClass_X.xpp</c>; 0 when the path has no model folder.</summary>
        private ushort ModelOf(int file)
        {
            if (modelByFile.TryGetValue(file, out var model))
            {
                return model;
            }

            var name = ModelFromSourcePath(index.Strings.Get(file));
            if (name == null)
            {
                model = 0;
            }
            else if (!modelByName.TryGetValue(name, out model))
            {
                if (index.Models.Count >= ushort.MaxValue)
                {
                    model = 0;
                }
                else
                {
                    model = (ushort)index.Models.Count;
                    index.Models.Add(new TraceModel { Index = model, Name = name });
                    modelByName[name] = model;
                }
            }

            modelByFile[file] = model;
            return model;
        }

        public static string ModelFromSourcePath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            var marker = path.IndexOf("Source/", StringComparison.OrdinalIgnoreCase);
            var rest = marker >= 0 ? path.Substring(marker + 7) : path;
            var slash = rest.IndexOfAny(new[] { '\\', '/' });
            return slash > 0 ? rest.Substring(0, slash) : null;
        }

        /// <summary>
        /// Element kind and name from the traced source path: <c>…\AxClass_SalesLine.xpp</c> → (<c>Class</c>, <c>SalesLine</c>).
        /// </summary>
        public static (string Kind, string Name)? ElementFromSourcePath(string path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            var file = path.Substring(path.LastIndexOfAny(new[] { '\\', '/' }) + 1);
            if (file.EndsWith(".xpp", StringComparison.OrdinalIgnoreCase))
            {
                file = file.Substring(0, file.Length - 4);
            }

            var underscore = file.IndexOf('_');
            if (!file.StartsWith("Ax", StringComparison.Ordinal) || underscore < 3 || underscore == file.Length - 1)
            {
                return null;
            }

            var kind = file.Substring(2, underscore - 2);
            switch (kind)
            {
                case "Class":
                case "Table":
                case "Form":
                case "View":
                case "Map":
                case "Query":
                    break;
                case "DataEntityView":
                    break;
                default:
                    return null;
            }

            return (kind, file.Substring(underscore + 1));
        }

        private void Finish()
        {
            var end = lastTimestamp - Math.Max(0, firstTimestamp);
            foreach (var thread in threads.Values)
            {
                CloseAll(thread, end);
            }

            foreach (var parent in requests.Values)
            {
                ref var node = ref index.Node(parent.Node);
                node.Start = parent.First == long.MaxValue ? node.Start : parent.First;
                node.Duration = Math.Max(0, parent.End - node.Start);
                node.ModelMask = parent.ModelMask;
                foreach (var c in index.Children(parent.Node))
                {
                    node.ChildTime += index.Node(c).Duration;
                }
                ref var sessionNode = ref index.Node(node.Parent);
                sessionNode.ModelMask |= node.ModelMask;
            }

            foreach (var parent in sessionParents.Values)
            {
                ref var node = ref index.Node(parent.Node);
                var last = index.Children(parent.Node).Select(c => index.Node(c).Start + index.Node(c).Duration).DefaultIfEmpty(node.Start).Max();
                node.Duration = Math.Max(0, last - node.Start);
                foreach (var c in index.Children(parent.Node))
                {
                    node.ChildTime += index.Node(c).Duration;
                }
            }

            // Users: the session's own user id, else another session of the same user GUID.
            var userByGuid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in userBySession)
            {
                var guid = SessionUserGuid(pair.Key);
                if (guid != null && !userByGuid.ContainsKey(guid))
                {
                    userByGuid[guid] = pair.Value;
                }
            }

            var userIndex = new Dictionary<string, TraceUser>(StringComparer.OrdinalIgnoreCase);
            foreach (var session in index.Sessions.OrderBy(s => s.Node < 0 ? int.MaxValue : s.Node))
            {
                var guid = SessionUserGuid(session.Key);
                session.User = userBySession.TryGetValue(session.Key, out var user) ? user
                    : guid != null && userByGuid.TryGetValue(guid, out user) ? user : null;
                var key = session.User ?? (guid == null ? null : "{" + guid + "}");
                if (key == null)
                {
                    continue;
                }

                if (!userIndex.TryGetValue(key, out var traceUser))
                {
                    traceUser = new TraceUser { Index = index.Users.Count, Id = session.User ?? "(user id not traced) {" + guid + "}", Alias = "User " + (index.Users.Count + 1) };
                    index.Users.Add(traceUser);
                    userIndex[key] = traceUser;
                }

                traceUser.Sessions.Add(session.Index);
                session.UserIndex = traceUser.Index;
            }

            index.Span = end;
            index.MethodTotals.AddRange(methodTotals.Values.OrderByDescending(a => a.Total));
            index.SqlTotals.AddRange(sqlTotals.Values.OrderByDescending(a => a.Total));
            if (index.UnmatchedExits > 0)
            {
                index.Warnings.Add($"{index.UnmatchedExits:N0} method exits had no matching entry (calls already running when the trace started); the calls they made are shown at the top level of their request.");
            }

            if (index.OpenAtEnd > 0)
            {
                index.Warnings.Add($"{index.OpenAtEnd:N0} calls have no exit (still running when the trace stopped, or the exit was not traced); their duration ends at the trace end or when the thread moved on, and they are marked “no exit”.");
            }

            if (requestSwitches > 0)
            {
                index.Warnings.Add($"{requestSwitches:N0} times a thread started another request while calls were open; those calls were closed at that point.");
            }

            if (index.Undecoded > 0)
            {
                index.Warnings.Add($"{index.Undecoded:N0} events did not match the local instrumentation manifests (another build?) and were skipped.");
            }

            if (index.MethodCalls == 0)
            {
                index.Warnings.Add("The trace has no X++ method events. Was the trace captured with X++ method tracing enabled?");
            }

            index.Strings.Seal();
        }

        private static long Ticks(double seconds) => double.IsNaN(seconds) || seconds <= 0 ? 0 : (long)Math.Min(long.MaxValue / 2, seconds * 10_000_000);

        private readonly Dictionary<ulong, string> pool = new Dictionary<ulong, string>();

        /// <summary>
        /// Reads a frequently repeated UTF-16 field (method, file, session) without allocating: the bytes are hashed
        /// (FNV-1a) and an earlier string with the same hash is reused after a character-by-character check.
        /// </summary>
        private string Pooled(Decoded d, string field, ref EtwRecord r)
        {
            var i = d[field];
            if (i < 0 || d.Layout.Fields[i].Type != EtwFieldType.UnicodeString)
            {
                return Text(d, field, ref r);
            }

            var span = spans[i];
            var chars = (char*)(r.UserData + span.Offset);
            var length = span.Length / 2;
            var hash = 14695981039346656037UL ^ (ulong)length;
            for (var c = 0; c < length; c++)
            {
                hash = (hash ^ chars[c]) * 1099511628211UL;
            }

            if (pool.TryGetValue(hash, out var known) && known.Length == length)
            {
                var same = true;
                for (var c = 0; c < length && same; c++)
                {
                    same = known[c] == chars[c];
                }

                if (same)
                {
                    return known;
                }
            }

            var text = new string(chars, 0, length);
            if (pool.Count < 500_000)
            {
                pool[hash] = text;
            }

            return text;
        }

        private string Text(Decoded d, string field, ref EtwRecord r)
        {
            var i = d[field];
            return i < 0 ? null : EtwManifest.ReadString(d.Layout, i, r.UserData, spans);
        }

        private double Number(Decoded d, string field, ref EtwRecord r)
        {
            var i = d[field];
            return i < 0 ? 0 : EtwManifest.ReadNumber(d.Layout, i, r.UserData, spans);
        }

        private Guid Guid(Decoded d, string field, ref EtwRecord r)
        {
            var i = d[field];
            return i < 0 ? System.Guid.Empty : EtwManifest.ReadGuid(d.Layout, i, r.UserData, spans);
        }
    }
}
