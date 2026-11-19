using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xora.Core;

namespace Xora.XRef
{
    /// <summary>
    /// <see cref="IXRefSource"/> over DYNAMICSXREFDB. Read-only: it only executes the SELECT statements in
    /// <see cref="XRefSql"/>, with Windows authentication, parameterized values, timeouts and cancellation.
    /// The schema is undocumented Microsoft storage; <see cref="GetStatusAsync"/> reports unknown versions.
    /// </summary>
    public sealed class SqlXRefSource : IXRefSource
    {
        public const string ExtensionOfPath = "/Classes/ExtensionOf";

        private readonly string connectionString;
        private readonly int commandTimeoutSeconds;
        private readonly ConcurrentDictionary<string, int> idCache = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private IReadOnlyList<XRefModule> modules;
        private volatile Tuple<string, IReadOnlyList<XRefCoLocatedAttribute>> handlerIndex;

        public SqlXRefSource(string server, string database, int commandTimeoutSeconds = 30)
        {
            Server = server;
            Database = database;
            this.commandTimeoutSeconds = commandTimeoutSeconds;
            connectionString = new SqlConnectionStringBuilder
            {
                DataSource = server,
                InitialCatalog = database,
                IntegratedSecurity = true,
                ApplicationName = "Xora",
                ApplicationIntent = ApplicationIntent.ReadOnly,
                ConnectTimeout = 8,
                Pooling = true,
            }.ConnectionString;
        }

        public string Server { get; }

        public string Database { get; }

        public string Description => Database + " @ " + Server;

        public async Task<XRefStatus> GetStatusAsync(CancellationToken cancellationToken)
        {
            var status = new XRefStatus { Server = Server, Database = Database };
            try
            {
                await QueryAsync(XRefSql.Status, null, r =>
                {
                    var tables = r.GetInt32(0);
                    status.SchemaVersion = r.IsDBNull(1) ? null : r.GetString(1);
                    status.Available = tables == 4;
                    if (!status.Available)
                    {
                        status.Error = "The database does not contain the expected cross-reference tables.";
                    }
                }, cancellationToken).ConfigureAwait(false);
                status.SchemaVersionKnown = status.SchemaVersion != null && XRefSql.KnownSchemaVersions.Contains(status.SchemaVersion);
            }
            catch (SqlException ex)
            {
                status.Available = false;
                status.Error = ex.Message;
            }

            return status;
        }

        public async Task<IReadOnlyList<XRefModule>> GetModulesAsync(CancellationToken cancellationToken)
        {
            if (modules != null)
            {
                return modules;
            }

            var list = new List<XRefModule>();
            await QueryAsync(XRefSql.Modules, null, r => list.Add(new XRefModule { Id = r.GetInt16(0), Name = r.GetString(1) }), cancellationToken).ConfigureAwait(false);
            modules = list;
            return list;
        }

        public async Task<IReadOnlyDictionary<string, XRefName>> ResolveAsync(IReadOnlyCollection<string> paths, CancellationToken cancellationToken)
        {
            var result = new Dictionary<string, XRefName>(StringComparer.OrdinalIgnoreCase);
            var distinct = paths.Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var moduleNames = (await GetModulesAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(m => m.Id, m => m.Name);

            foreach (var batch in Batch(distinct, 200))
            {
                await QueryAsync(XRefSql.Resolve(batch.Count), cmd => AddValues(cmd, "p", batch, SqlDbType.NVarChar, 450), r =>
                {
                    var path = r.GetString(1);
                    if (!result.ContainsKey(path))
                    {
                        var moduleId = r.GetInt16(2);
                        result[path] = new XRefName { Id = r.GetInt32(0), Path = path, ModuleId = moduleId, Module = moduleNames.TryGetValue(moduleId, out var m) ? m : null };
                        idCache[path] = r.GetInt32(0);
                    }
                }, cancellationToken).ConfigureAwait(false);
            }

            return result;
        }

        public async Task<IReadOnlyList<XRefLink>> GetLinksAsync(LinkQuery query, CancellationToken cancellationToken)
        {
            var links = new List<XRefLink>();
            if (query.AnchorIds == null || query.AnchorIds.Count == 0)
            {
                return links;
            }

            var anchors = query.AnchorIds.Distinct().ToList();
            var preferred = (query.PreferredModuleIds ?? new short[0]).Distinct().ToList();
            var excluded = (query.ExcludedModuleIds ?? new short[0]).Distinct().ToList();
            var upstream = query.Direction == Direction.Upstream;

            foreach (var batch in Batch(anchors, 100))
            {
                var sql = XRefSql.Links(upstream, batch.Count, upstream ? preferred.Count : 0, excluded.Count, query.MethodsOnly);
                await QueryAsync(sql, cmd =>
                {
                    AddValues(cmd, "a", batch, SqlDbType.Int);
                    if (upstream)
                    {
                        AddValues(cmd, "m", preferred, SqlDbType.SmallInt);
                    }

                    AddValues(cmd, "x", excluded, SqlDbType.SmallInt);
                    cmd.Parameters.Add("@kind", SqlDbType.TinyInt).Value = (byte)query.Kind;
                    cmd.Parameters.Add("@offset", SqlDbType.Int).Value = Math.Max(0, query.Offset);
                    cmd.Parameters.Add("@limit", SqlDbType.Int).Value = Math.Max(1, query.Limit);
                }, r => links.Add(new XRefLink
                {
                    AnchorId = r.GetInt32(0),
                    OtherId = r.GetInt32(1),
                    References = r.GetInt32(2),
                    FirstLine = Convert.ToInt32(r.GetValue(3)),
                    OtherPath = r.GetString(4),
                    OtherModuleId = r.GetInt16(5),
                    Total = r.GetInt32(6),
                }), cancellationToken).ConfigureAwait(false);
            }

            return links;
        }

        public async Task<IReadOnlyList<XRefCoLocatedAttribute>> GetCoLocatedAttributesAsync(
            IReadOnlyCollection<int> ids, Direction direction, IReadOnlyCollection<string> attributePaths, CancellationToken cancellationToken)
        {
            var result = new List<XRefCoLocatedAttribute>();
            if (ids == null || ids.Count == 0 || attributePaths == null || attributePaths.Count == 0)
            {
                return result;
            }

            var attributeIds = (await ResolveIdsAsync(attributePaths, cancellationToken).ConfigureAwait(false)).ToList();
            if (attributeIds.Count == 0)
            {
                return result;
            }

            foreach (var batch in Batch(ids.Distinct().ToList(), 200))
            {
                await QueryAsync(XRefSql.CoLocatedAttributes(direction == Direction.Upstream, batch.Count, attributeIds.Count), cmd =>
                {
                    AddValues(cmd, "t", attributeIds, SqlDbType.Int);
                    AddValues(cmd, "i", batch, SqlDbType.Int);
                }, r => result.Add(new XRefCoLocatedAttribute
                {
                    SourceId = r.GetInt32(0),
                    TargetId = r.GetInt32(1),
                    AttributePath = r.GetString(2),
                    SourcePath = r.GetString(3),
                    TargetPath = r.GetString(4),
                    SourceModuleId = r.GetInt16(5),
                    TargetModuleId = r.GetInt16(6),
                    Line = Convert.ToInt32(r.GetValue(7)),
                }),
                cancellationToken).ConfigureAwait(false);
            }

            return result;
        }

        public async Task<IReadOnlyList<XRefExtension>> GetExtensionsAsync(
            IReadOnlyCollection<string> extendedElementPaths, IReadOnlyCollection<string> extensionClassPaths, CancellationToken cancellationToken)
        {
            var result = new List<XRefExtension>();
            var elements = (extendedElementPaths ?? new string[0]).Distinct(StringComparer.OrdinalIgnoreCase).Take(200).ToList();
            var classes = (extensionClassPaths ?? new string[0]).Distinct(StringComparer.OrdinalIgnoreCase).Take(200).ToList();
            if (elements.Count == 0 && classes.Count == 0)
            {
                return result;
            }

            var extensionOf = (await ResolveIdsAsync(new[] { ExtensionOfPath }, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
            if (extensionOf == 0)
            {
                return result;
            }

            await QueryAsync(XRefSql.Extensions(elements.Count, classes.Count), cmd =>
            {
                cmd.Parameters.Add("@extensionOf", SqlDbType.Int).Value = extensionOf;
                AddValues(cmd, "e", elements, SqlDbType.NVarChar, 450);
                AddValues(cmd, "c", classes, SqlDbType.NVarChar, 450);
            }, r => result.Add(new XRefExtension { ExtensionClassPath = r.GetString(0), ExtendedElementPath = r.GetString(1) }),
            cancellationToken).ConfigureAwait(false);
            return result;
        }

        public async Task<IReadOnlyList<string>> GetMethodPathsAsync(string ownerPath, CancellationToken cancellationToken)
        {
            var result = new List<string>();
            var prefix = XRefSql.EscapeLike(ownerPath + "/Methods/");
            await QueryAsync(XRefSql.MethodPaths, cmd =>
            {
                cmd.Parameters.Add("@prefix", SqlDbType.NVarChar, 500).Value = prefix + "%";
                cmd.Parameters.Add("@deeper", SqlDbType.NVarChar, 500).Value = prefix + "%/%";
            }, r => result.Add(r.GetString(0)), cancellationToken).ConfigureAwait(false);
            return result;
        }

        public async Task<IReadOnlyList<XRefName>> SearchMethodsAsync(string query, int maxResults, CancellationToken cancellationToken)
        {
            var result = new List<XRefName>();
            var parsed = MethodSearchQuery.Parse(query);
            if (parsed == null)
            {
                return result;
            }

            var moduleNames = (await GetModulesAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(m => m.Id, m => m.Name);
            Action<IDataRecord> read = r =>
            {
                var moduleId = r.GetInt16(2);
                result.Add(new XRefName { Id = r.GetInt32(0), Path = r.GetString(1), ModuleId = moduleId, Module = moduleNames.TryGetValue(moduleId, out var m) ? m : null });
            };

            if (parsed.ElementPrefix != null)
            {
                var element = XRefSql.EscapeLike(parsed.ElementPrefix);
                var method = XRefSql.EscapeLike(parsed.MethodPrefix ?? string.Empty);
                await QueryAsync(XRefSql.SearchByElementPrefix, cmd =>
                {
                    cmd.Parameters.Add("@max", SqlDbType.Int).Value = maxResults;
                    cmd.Parameters.Add("@classPrefix", SqlDbType.NVarChar, 500).Value = "/Classes/" + element + "%";
                    cmd.Parameters.Add("@tablePrefix", SqlDbType.NVarChar, 500).Value = "/Tables/" + element + "%";
                    cmd.Parameters.Add("@exactClass", SqlDbType.NVarChar, 500).Value = "/Classes/" + element + "/%";
                    cmd.Parameters.Add("@exactTable", SqlDbType.NVarChar, 500).Value = "/Tables/" + element + "/%";
                    cmd.Parameters.Add("@methodPattern", SqlDbType.NVarChar, 500).Value = "%/Methods/" + method + "%";
                    cmd.Parameters.Add("@deeper", SqlDbType.NVarChar, 500).Value = "%/Methods/%/%";
                }, read, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await QueryAsync(XRefSql.SearchByMethodName, cmd =>
                {
                    cmd.Parameters.Add("@max", SqlDbType.Int).Value = maxResults;
                    cmd.Parameters.Add("@methodPattern", SqlDbType.NVarChar, 500).Value = "%/Methods/%" + XRefSql.EscapeLike(parsed.MethodPrefix) + "%";
                }, read, cancellationToken).ConfigureAwait(false);
            }

            return result;
        }

        /// <summary>Roots searched by <see cref="SearchElementsAsync"/>: X++ roots for code elements, metadata roots for the rest.</summary>
        public static readonly IReadOnlyList<string> ElementSearchRoots = new[]
        {
            "/Classes/", "/Tables/", "/Forms/", "/Views/", "/Maps/", "/DataEntityViews/", "/Queries/",
            "DataEntityView/", "View/", "QuerySimple/", "Map/", "Report/", "Enum/", "EdtString/", "EdtEnum/", "EdtInt/", "EdtInt64/",
            "EdtReal/", "EdtDate/", "EdtUtcDateTime/", "TableExtension/", "FormExtension/", "MenuItemDisplay/", "MenuItemAction/",
            "MenuItemOutput/", "Menu/", "SecurityPrivilege/", "SecurityDuty/", "SecurityRole/",
        };

        public async Task<IReadOnlyList<XRefElementLink>> GetElementLinksAsync(IReadOnlyCollection<string> elementNames, Direction direction, CancellationToken cancellationToken)
        {
            var names = elementNames.Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList();
            var result = new List<XRefElementLink>();
            if (names.Count == 0)
            {
                return result;
            }

            var upstream = direction == Direction.Upstream;
            await QueryAsync(XRefSql.ElementLinks(upstream, names.Count), cmd =>
            {
                AddValues(cmd, "n", names, SqlDbType.NVarChar, 450);
                if (!upstream)
                {
                    AddValues(cmd, "p", names.Select(n => XRefSql.EscapeLike(n) + "/%").ToList(), SqlDbType.NVarChar, 500);
                }
            }, r => result.Add(new XRefElementLink
            {
                Category = r.GetString(0),
                OwnerPath = r.GetString(1),
                ModuleId = r.GetInt16(2),
                References = r.GetInt32(3),
            }), cancellationToken).ConfigureAwait(false);
            return result;
        }

        public async Task<IReadOnlyList<XRefReference>> GetReferencesBetweenAsync(IReadOnlyCollection<string> sourceNames, IReadOnlyCollection<string> targetNames,
            int maxResults, CancellationToken cancellationToken)
        {
            var sources = sourceNames.Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToList();
            var targets = targetNames.Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToList();
            var result = new List<XRefReference>();
            if (sources.Count == 0 || targets.Count == 0)
            {
                return result;
            }

            await QueryAsync(XRefSql.ReferencesBetween(sources.Count, targets.Count), cmd =>
            {
                AddValues(cmd, "s", sources, SqlDbType.NVarChar, 450);
                AddValues(cmd, "sp", sources.Select(n => XRefSql.EscapeLike(n) + "/%").ToList(), SqlDbType.NVarChar, 500);
                AddValues(cmd, "t", targets, SqlDbType.NVarChar, 450);
                AddValues(cmd, "tp", targets.Select(n => XRefSql.EscapeLike(n) + "/%").ToList(), SqlDbType.NVarChar, 500);
                cmd.Parameters.Add("@max", SqlDbType.Int).Value = Math.Max(1, Math.Min(1000, maxResults));
            }, r => result.Add(new XRefReference
            {
                SourcePath = r.GetString(0),
                TargetPath = r.GetString(1),
                Kind = (ReferenceKind)Convert.ToByte(r.GetValue(2)),
                Line = r.IsDBNull(3) ? 0 : Convert.ToInt32(r.GetValue(3)),
                References = Convert.ToInt32(r.GetValue(4)),
            }), cancellationToken).ConfigureAwait(false);
            return result;
        }

        public async Task<IReadOnlyList<XRefReferencing>> GetReferencingAsync(IReadOnlyCollection<int> targetIds, int maxRows, CancellationToken cancellationToken)
        {
            var result = new List<XRefReferencing>();
            var ids = (targetIds ?? new int[0]).Where(id => id > 0).Distinct().ToList();
            foreach (var batch in Batch(ids, 200))
            {
                var remaining = maxRows - result.Count;
                if (remaining <= 0)
                {
                    break;
                }

                await QueryAsync(XRefSql.Referencing(batch.Count), cmd =>
                {
                    AddValues(cmd, "t", batch, SqlDbType.Int);
                    cmd.Parameters.Add("@max", SqlDbType.Int).Value = remaining;
                }, r => result.Add(new XRefReferencing
                {
                    TargetId = r.GetInt32(0),
                    SourceId = r.GetInt32(1),
                    Kind = (ReferenceKind)Convert.ToByte(r.GetValue(2)),
                    References = Convert.ToInt32(r.GetValue(3)),
                    FirstLine = r.IsDBNull(4) ? 0 : Convert.ToInt32(r.GetValue(4)),
                    SourcePath = r.GetString(5),
                    SourceModuleId = r.GetInt16(6),
                }), cancellationToken).ConfigureAwait(false);
            }

            return result;
        }

        public async Task<XRefUsage> GetUsageAsync(IReadOnlyCollection<int> ids, int maxSourcesPerTarget, CancellationToken cancellationToken)
        {
            var usage = new XRefUsage();
            var distinct = (ids ?? new int[0]).Where(id => id > 0).Distinct().ToList();
            var moduleNames = (await GetModulesAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(m => m.Id, m => m.Name);
            foreach (var batch in Batch(distinct, 200))
            {
                await QueryAsync(XRefSql.InboundSample(batch.Count), cmd =>
                {
                    AddValues(cmd, "t", batch, SqlDbType.Int);
                    cmd.Parameters.Add("@perTarget", SqlDbType.Int).Value = Math.Max(1, maxSourcesPerTarget);
                }, r =>
                {
                    var target = r.GetInt32(0);
                    if (!usage.Sources.TryGetValue(target, out var list))
                    {
                        usage.Sources[target] = list = new List<XRefName>();
                    }

                    var moduleId = r.GetInt16(3);
                    list.Add(new XRefName { Id = r.GetInt32(1), Path = r.GetString(2), ModuleId = moduleId, Module = moduleNames.TryGetValue(moduleId, out var m) ? m : null });
                }, cancellationToken).ConfigureAwait(false);

                await QueryAsync(XRefSql.OverrideAndAttributeSources(batch.Count), cmd => AddValues(cmd, "s", batch, SqlDbType.Int), r =>
                {
                    var kind = (ReferenceKind)Convert.ToByte(r.GetValue(1));
                    (kind == ReferenceKind.MethodOverride ? usage.Overriding : usage.Attributed).Add(r.GetInt32(0));
                }, cancellationToken).ConfigureAwait(false);
            }

            return usage;
        }

        public async Task<IReadOnlyList<XRefName>> FindNamesEndingWithAsync(IReadOnlyCollection<string> elementNames, string lastSegment, int maxResults, CancellationToken cancellationToken)
        {
            var result = new List<XRefName>();
            var prefixes = (elementNames ?? new string[0]).Where(n => !string.IsNullOrEmpty(n)).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToList();
            if (prefixes.Count == 0 || string.IsNullOrEmpty(lastSegment))
            {
                return result;
            }

            var moduleNames = (await GetModulesAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(m => m.Id, m => m.Name);
            await QueryAsync(XRefSql.NamesEndingWith(prefixes.Count), cmd =>
            {
                AddValues(cmd, "p", prefixes.Select(p => XRefSql.EscapeLike(p) + "/%").ToList(), SqlDbType.NVarChar, 500);
                cmd.Parameters.Add("@suffix", SqlDbType.NVarChar, 500).Value = "%/" + XRefSql.EscapeLike(lastSegment);
                cmd.Parameters.Add("@max", SqlDbType.Int).Value = Math.Max(1, Math.Min(2000, maxResults));
            }, r => result.Add(ReadName(r, moduleNames)), cancellationToken).ConfigureAwait(false);
            return result;
        }

        public async Task<IReadOnlyList<XRefCoLocatedAttribute>> GetElementHandlersAsync(string elementCodePath, IReadOnlyCollection<string> attributePaths, CancellationToken cancellationToken)
        {
            var index = await GetHandlerIndexAsync(attributePaths, cancellationToken).ConfigureAwait(false);
            var prefix = elementCodePath + "/";
            return index.Where(h => string.Equals(h.TargetPath, elementCodePath, StringComparison.OrdinalIgnoreCase) ||
                                    h.TargetPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        private async Task<IReadOnlyList<XRefCoLocatedAttribute>> GetHandlerIndexAsync(IReadOnlyCollection<string> attributePaths, CancellationToken cancellationToken)
        {
            var key = string.Join("|", attributePaths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
            var cached = handlerIndex;
            if (cached != null && cached.Item1 == key)
            {
                return cached.Item2;
            }

            var result = new List<XRefCoLocatedAttribute>();
            var attributeIds = (await ResolveIdsAsync(attributePaths, cancellationToken).ConfigureAwait(false)).ToList();
            if (attributeIds.Count == 0)
            {
                return result;
            }

            await QueryAsync(XRefSql.HandlerIndex(attributeIds.Count), cmd =>
            {
                AddValues(cmd, "t", attributeIds, SqlDbType.Int);
            }, r => result.Add(new XRefCoLocatedAttribute
            {
                SourceId = r.GetInt32(0),
                TargetId = r.GetInt32(1),
                AttributePath = r.GetString(2),
                SourcePath = r.GetString(3),
                TargetPath = r.GetString(4),
                SourceModuleId = r.GetInt16(5),
                TargetModuleId = r.GetInt16(6),
                Line = Convert.ToInt32(r.GetValue(7)),
            }), cancellationToken).ConfigureAwait(false);
            handlerIndex = Tuple.Create(key, (IReadOnlyList<XRefCoLocatedAttribute>)result);
            return result;
        }

        public async Task<IReadOnlyList<XRefName>> GetNamesByPrefixAsync(string prefix, int maxResults, CancellationToken cancellationToken)
        {
            var result = new List<XRefName>();
            var escaped = XRefSql.EscapeLike(prefix);
            var moduleNames = (await GetModulesAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(m => m.Id, m => m.Name);
            await QueryAsync(XRefSql.NamesByPrefix, cmd =>
            {
                cmd.Parameters.Add("@max", SqlDbType.Int).Value = maxResults;
                cmd.Parameters.Add("@prefix", SqlDbType.NVarChar, 500).Value = escaped + "%";
                cmd.Parameters.Add("@deeper", SqlDbType.NVarChar, 500).Value = escaped + "%/%";
            }, r => result.Add(ReadName(r, moduleNames)), cancellationToken).ConfigureAwait(false);
            return result;
        }

        public async Task<IReadOnlyList<XRefName>> SearchElementsAsync(string prefix, int maxResults, CancellationToken cancellationToken)
        {
            var result = new List<XRefName>();
            prefix = (prefix ?? string.Empty).Trim();
            if (prefix.Length < 2 || prefix.Any(c => !(char.IsLetterOrDigit(c) || c == '_')))
            {
                return result;
            }

            var moduleNames = (await GetModulesAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(m => m.Id, m => m.Name);
            var escaped = XRefSql.EscapeLike(prefix);
            var roots = ElementSearchRoots;
            await QueryAsync(XRefSql.SearchElements(roots.Count), cmd =>
            {
                cmd.Parameters.Add("@max", SqlDbType.Int).Value = maxResults;
                for (var i = 0; i < roots.Count; i++)
                {
                    cmd.Parameters.Add("@r" + i, SqlDbType.NVarChar, 500).Value = XRefSql.EscapeLike(roots[i]) + escaped + "%";
                    cmd.Parameters.Add("@d" + i, SqlDbType.NVarChar, 500).Value = XRefSql.EscapeLike(roots[i]) + "%/%";
                }
            }, r => result.Add(ReadName(r, moduleNames)), cancellationToken).ConfigureAwait(false);
            return result;
        }

        private static XRefName ReadName(IDataRecord r, Dictionary<short, string> moduleNames)
        {
            var moduleId = r.GetInt16(2);
            return new XRefName { Id = r.GetInt32(0), Path = r.GetString(1), ModuleId = moduleId, Module = moduleNames.TryGetValue(moduleId, out var m) ? m : null };
        }

        private async Task<IEnumerable<int>> ResolveIdsAsync(IEnumerable<string> paths, CancellationToken cancellationToken)
        {
            var list = paths.ToList();
            var missing = list.Where(p => !idCache.ContainsKey(p)).ToList();
            if (missing.Count > 0)
            {
                await ResolveAsync(missing, cancellationToken).ConfigureAwait(false);
            }

            return list.Select(p => idCache.TryGetValue(p, out var id) ? id : 0).Where(id => id != 0);
        }

        private async Task QueryAsync(string sql, Action<SqlCommand> addParameters, Action<IDataRecord> read, CancellationToken cancellationToken)
        {
            try
            {
                await RunQueryAsync(sql, addParameters, read, cancellationToken).ConfigureAwait(false);
            }
            catch (SqlException ex) when (cancellationToken.IsCancellationRequested)
            {
                // A cancelled command surfaces as "A severe error occurred… Operation cancelled by user": report it as the
                // cancellation it is, so a superseded request is dropped quietly instead of logged as a failure.
                throw new OperationCanceledException("The query was cancelled.", ex, cancellationToken);
            }
        }

        private async Task RunQueryAsync(string sql, Action<SqlCommand> addParameters, Action<IDataRecord> read, CancellationToken cancellationToken)
        {
            using (var connection = new SqlConnection(connectionString))
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                using (var command = new SqlCommand(sql, connection) { CommandType = CommandType.Text, CommandTimeout = commandTimeoutSeconds })
                {
                    addParameters?.Invoke(command);
                    using (cancellationToken.Register(() => SafeCancel(command)))
                    using (var reader = await command.ExecuteReaderAsync(CommandBehavior.Default, cancellationToken).ConfigureAwait(false))
                    {
                        do
                        {
                            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                            {
                                read(reader);
                            }
                        }
                        while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));
                    }
                }
            }
        }

        private static void SafeCancel(SqlCommand command)
        {
            try
            {
                command.Cancel();
            }
            catch (Exception)
            {
                // Cancellation is best effort.
            }
        }

        private static void AddValues<T>(SqlCommand command, string prefix, IList<T> values, SqlDbType type, int size = 0)
        {
            for (var i = 0; i < values.Count; i++)
            {
                var parameter = size > 0 ? command.Parameters.Add("@" + prefix + i, type, size) : command.Parameters.Add("@" + prefix + i, type);
                parameter.Value = values[i];
            }
        }

        private static IEnumerable<List<T>> Batch<T>(IList<T> items, int size)
        {
            for (var i = 0; i < items.Count; i += size)
            {
                yield return items.Skip(i).Take(size).ToList();
            }
        }
    }

    /// <summary>Parses the method finder input: <c>Class.method</c>, <c>Class::method</c>, <c>Class</c> or <c>.method</c>.</summary>
    public sealed class MethodSearchQuery
    {
        public string ElementPrefix { get; private set; }

        public string MethodPrefix { get; private set; }

        public static MethodSearchQuery Parse(string text)
        {
            text = (text ?? string.Empty).Trim().Replace("::", ".").Replace("()", string.Empty);
            if (text.Length == 0 || text.Length > 200 || text.Any(c => !(char.IsLetterOrDigit(c) || c == '_' || c == '.')))
            {
                return null;
            }

            var dot = text.IndexOf('.');
            if (dot < 0)
            {
                return new MethodSearchQuery { ElementPrefix = text };
            }

            var element = text.Substring(0, dot);
            var method = text.Substring(dot + 1);
            if (element.Length == 0)
            {
                return method.Length >= 3 ? new MethodSearchQuery { MethodPrefix = method } : null;
            }

            return new MethodSearchQuery { ElementPrefix = element, MethodPrefix = method };
        }
    }
}
