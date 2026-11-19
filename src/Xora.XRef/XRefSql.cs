using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Xora.XRef
{
    /// <summary>
    /// All SQL issued by Xora. Every statement is a read-only SELECT preceded by a session preamble that
    /// avoids blocking behind builds that write cross-references. Values are always passed as parameters;
    /// only generated parameter names and fixed column names are concatenated.
    /// Schema verified against DYNAMICSXREFDB DBVersion 1.0.0.10 (PU73).
    /// </summary>
    public static class XRefSql
    {
        public const string Preamble = "SET NOCOUNT ON; SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;\n";

        public static readonly IReadOnlyCollection<string> KnownSchemaVersions = new[] { "1.0.0.10" };

        public const string Status =
            Preamble +
            "SELECT (SELECT COUNT(*) FROM sys.tables WHERE name IN (N'Names', N'References', N'Modules', N'DBVersion')) AS TableCount, " +
            "(SELECT TOP (1) Version FROM dbo.DBVersion) AS Version;";

        public const string Modules = Preamble + "SELECT Id, Module FROM dbo.Modules;";

        public const string MethodPaths =
            Preamble +
            "SELECT TOP (2000) n.Path FROM dbo.Names n " +
            "WHERE n.Path LIKE @prefix ESCAPE N'\\' AND n.Path NOT LIKE @deeper ESCAPE N'\\' ORDER BY n.Path;";

        /// <summary>Method search by element-name prefix (index seek on Names_Path).</summary>
        public const string SearchByElementPrefix =
            Preamble +
            "SELECT TOP (@max) n.Id, n.Path, n.ModuleId FROM dbo.Names n " +
            "WHERE (n.Path LIKE @classPrefix ESCAPE N'\\' OR n.Path LIKE @tablePrefix ESCAPE N'\\') " +
            "AND n.Path LIKE @methodPattern ESCAPE N'\\' AND n.Path NOT LIKE @deeper ESCAPE N'\\' " +
            "ORDER BY CASE WHEN n.Path LIKE @exactClass ESCAPE N'\\' OR n.Path LIKE @exactTable ESCAPE N'\\' THEN 0 ELSE 1 END, LEN(n.Path), n.Path;";

        /// <summary>Method search by method-name substring (table scan; seconds — used as a fallback only).</summary>
        public const string SearchByMethodName =
            Preamble +
            "SELECT TOP (@max) n.Id, n.Path, n.ModuleId FROM dbo.Names n " +
            "WHERE (n.Path LIKE N'/Classes/%' OR n.Path LIKE N'/Tables/%') " +
            "AND n.Path LIKE @methodPattern ESCAPE N'\\' AND n.Path NOT LIKE N'/%/%/Methods/%/%' " +
            "ORDER BY LEN(n.Path), n.Path;";

        public static string Resolve(int count) =>
            Preamble +
            "SELECT n.Id, n.Path, n.ModuleId FROM dbo.Names n WHERE n.Path IN (" + Params("p", count) + ") ORDER BY n.Id;";

        /// <summary>
        /// Aggregated references for many anchors with per-anchor paging (ROW_NUMBER) and total counts.
        /// Upstream: anchor = TargetId, other = SourceId. Downstream: anchor = SourceId, other = TargetId.
        /// </summary>
        public static string Links(bool upstream, int anchors, int preferred, int excluded, bool methodsOnly)
        {
            var anchorColumn = upstream ? "TargetId" : "SourceId";
            var otherColumn = upstream ? "SourceId" : "TargetId";
            var order = upstream
                ? (preferred > 0 ? "CASE WHEN n.ModuleId IN (" + Params("m", preferred) + ") THEN 0 ELSE 1 END, n.Path" : "n.Path")
                : "a.FirstLine, n.Path";

            var sql = new StringBuilder(Preamble);
            sql.Append("WITH agg AS (")
                .Append("SELECT r.").Append(anchorColumn).Append(" AS AnchorId, r.").Append(otherColumn).Append(" AS OtherId, ")
                .Append("COUNT(*) AS Refs, MIN(r.Line) AS FirstLine FROM dbo.[References] r ")
                .Append("WHERE r.").Append(anchorColumn).Append(" IN (").Append(Params("a", anchors)).Append(") AND r.Kind = @kind ")
                .Append("GROUP BY r.").Append(anchorColumn).Append(", r.").Append(otherColumn).Append("), ")
                .Append("ranked AS (SELECT a.AnchorId, a.OtherId, a.Refs, a.FirstLine, n.Path, n.ModuleId, ")
                .Append("ROW_NUMBER() OVER (PARTITION BY a.AnchorId ORDER BY ").Append(order).Append(") AS Rn, ")
                .Append("COUNT(*) OVER (PARTITION BY a.AnchorId) AS Total ")
                .Append("FROM agg a JOIN dbo.Names n ON n.Id = a.OtherId WHERE 1 = 1");
            if (excluded > 0)
            {
                sql.Append(" AND n.ModuleId NOT IN (").Append(Params("x", excluded)).Append(")");
            }

            if (methodsOnly)
            {
                sql.Append(" AND n.Path LIKE N'%/Methods/%'");
            }

            sql.Append(") SELECT AnchorId, OtherId, Refs, FirstLine, Path, ModuleId, Total FROM ranked ")
                .Append("WHERE Rn > @offset AND Rn <= @offset + @limit ORDER BY AnchorId, Rn;");
            return sql.ToString();
        }

        /// <summary>
        /// MethodCall references (between the given ids and any other element) that share a source line with an
        /// attribute reference — how <c>[PreHandlerFor(classStr(X), methodStr(X, m))]</c> is recorded.
        /// </summary>
        public static string CoLocatedAttributes(bool upstream, int ids, int attributes) =>
            Preamble +
            "SELECT DISTINCT r1.SourceId, r1.TargetId, a.Path AS AttributePath, s.Path AS SourcePath, tn.Path AS TargetPath, " +
            "s.ModuleId AS SourceModuleId, tn.ModuleId AS TargetModuleId, r1.Line " +
            "FROM dbo.[References] r7 " +
            "JOIN dbo.[References] r1 ON r1.SourceId = r7.SourceId AND r1.Line = r7.Line AND r1.Kind = 1 " +
            "JOIN dbo.Names a ON a.Id = r7.TargetId " +
            "JOIN dbo.Names s ON s.Id = r1.SourceId " +
            "JOIN dbo.Names tn ON tn.Id = r1.TargetId " +
            "WHERE r7.Kind = 7 AND r7.TargetId IN (" + Params("t", attributes) + ") " +
            "AND r1." + (upstream ? "TargetId" : "SourceId") + " IN (" + Params("i", ids) + ");";

        /// <summary>
        /// <c>[ExtensionOf(...)]</c> classes: attribute reference to /Classes/ExtensionOf plus a type reference on the
        /// same line to the extended element.
        /// </summary>
        public static string Extensions(int elements, int classes)
        {
            var filters = new List<string>();
            if (elements > 0)
            {
                filters.Add("tgt.Path IN (" + Params("e", elements) + ")");
            }

            if (classes > 0)
            {
                filters.Add("cls.Path IN (" + Params("c", classes) + ")");
            }

            return Preamble +
                "SELECT DISTINCT cls.Path AS ClassPath, tgt.Path AS ElementPath " +
                "FROM dbo.[References] e " +
                "JOIN dbo.[References] t ON t.SourceId = e.SourceId AND t.Line = e.Line AND t.Kind = 2 " +
                "JOIN dbo.Names tgt ON tgt.Id = t.TargetId " +
                "JOIN dbo.Names cls ON cls.Id = e.SourceId " +
                "WHERE e.Kind = 7 AND e.TargetId = @extensionOf AND (" + string.Join(" OR ", filters) + ");";
        }

        // Owning element of a path: first two segments of an X++ path (/Root/Name/...) or of a metadata path (Root/Name/...),
        // with metadata property suffixes (?Table) removed.
        private const string OwnerOf =
            "CASE WHEN LEFT({0},1) = '/' " +
            "THEN CASE WHEN CHARINDEX('/', {0}, CHARINDEX('/', {0}, 2) + 1) > 0 THEN LEFT({0}, CHARINDEX('/', {0}, CHARINDEX('/', {0}, 2) + 1) - 1) ELSE {0} END " +
            "ELSE CASE WHEN CHARINDEX('/', {0}, CHARINDEX('/', {0}) + 1) > 0 THEN LEFT({0}, CHARINDEX('/', {0}, CHARINDEX('/', {0}) + 1) - 1) ELSE {0} END END";

        private const string StripQuestion = "CASE WHEN CHARINDEX('?', RawOwner) > 0 THEN LEFT(RawOwner, CHARINDEX('?', RawOwner) - 1) ELSE RawOwner END";

        /// <summary>
        /// Element-level references, aggregated per owning element and category. Upstream categories come from the
        /// referencing path (forms, relations, entities…); downstream from the referenced element.
        /// Parameters: @n0..@n{count-1} (element names); downstream also @p0.. (escaped "name/%" prefixes).
        /// </summary>
        public static string ElementLinks(bool upstream, int names)
        {
            var nameList = Params("n", names);
            var sql = new StringBuilder(Preamble);
            if (upstream)
            {
                sql.Append("WITH refs AS (SELECT r.Kind, s.Path AS OtherPath, s.Path AS SourcePath, s.ModuleId FROM dbo.[References] r ")
                   .Append("JOIN dbo.Names s ON s.Id = r.SourceId WHERE r.TargetId IN (SELECT Id FROM dbo.Names WHERE Path IN (").Append(nameList).Append("))), ");
            }
            else
            {
                sql.Append("WITH srcNames AS (");
                for (var i = 0; i < names; i++)
                {
                    if (i > 0)
                    {
                        sql.Append(" UNION ALL ");
                    }

                    sql.Append("SELECT Id, Path FROM dbo.Names WHERE Path = @n").Append(i)
                       .Append(" UNION ALL SELECT Id, Path FROM dbo.Names WHERE Path LIKE @p").Append(i).Append(" ESCAPE N'\\'");
                }

                sql.Append("), refs AS (SELECT r.Kind, t.Path AS OtherPath, s.Path AS SourcePath, t.ModuleId FROM srcNames s ")
                   .Append("JOIN dbo.[References] r ON r.SourceId = s.Id JOIN dbo.Names t ON t.Id = r.TargetId), ");
            }

            sql.Append("shaped AS (SELECT Kind, OtherPath, SourcePath, ModuleId, ").Append(string.Format(OwnerOf, "OtherPath")).Append(" AS RawOwner FROM refs), ")
               .Append("owned AS (SELECT Kind, OtherPath, SourcePath, ModuleId, ").Append(StripQuestion).Append(" AS Owner FROM shaped), ")
               .Append("cats AS (SELECT Owner, ModuleId, CASE ");
            if (upstream)
            {
                sql.Append("WHEN Kind = 4 THEN 'derived' ")
                   .Append("WHEN Kind = 3 THEN 'implementers' ")
                   .Append("WHEN OtherPath LIKE N'Table/%/TableRelation%' THEN 'relationsFrom' ")
                   .Append("WHEN LEFT(OtherPath,1) <> '/' AND OtherPath LIKE N'%Extension/%' THEN 'extensions' ")
                   .Append("WHEN OtherPath LIKE N'Form/%' THEN 'forms' ")
                   .Append("WHEN OtherPath LIKE N'DataEntityView/%' OR OtherPath LIKE N'CompositeDataEntityView/%' OR OtherPath LIKE N'AggregateDataEntity/%' THEN 'entities' ")
                   .Append("WHEN OtherPath LIKE N'View/%' OR OtherPath LIKE N'Query%' THEN 'queries' ")
                   .Append("WHEN OtherPath LIKE N'MenuItem%' OR OtherPath LIKE N'Menu/%' THEN 'menuItems' ")
                   .Append("WHEN OtherPath LIKE N'Security%' THEN 'security' ")
                   .Append("WHEN LEFT(OtherPath,1) = '/' THEN 'code' ")
                   .Append("ELSE 'metadata' END AS Cat FROM owned ");
            }
            else
            {
                sql.Append("WHEN Kind = 4 THEN 'base' ")
                   .Append("WHEN Kind = 3 THEN 'interfaces' ")
                   .Append("WHEN Kind = 7 THEN 'skip' ")
                   .Append("WHEN SourcePath LIKE N'%/TableRelation%' AND Owner LIKE N'Table/%' THEN 'relationsTo' ")
                   .Append("WHEN Owner LIKE N'/Labels/%' OR Owner LIKE N'/Tags/%' OR Owner LIKE N'/ClrType/%' THEN 'skip' ")
                   .Append("WHEN Owner LIKE N'/Edts/%' OR Owner LIKE N'/Enums/%' OR Owner LIKE N'Edt%/%' OR Owner LIKE N'Enum/%' THEN 'types' ")
                   .Append("WHEN Owner LIKE N'ConfigurationKey%' OR Owner LIKE N'LicenseCode%' OR Owner LIKE N'Security%' OR Owner LIKE N'/ConfigurationKeys/%' THEN 'metadataOut' ")
                   .Append("ELSE 'uses' END AS Cat FROM owned ");
            }

            sql.Append("WHERE Owner NOT IN (").Append(nameList).Append(")) ")
               .Append("SELECT TOP (20000) Cat, Owner, MIN(ModuleId) AS ModuleId, COUNT(*) AS Refs FROM cats ")
               .Append("WHERE Cat <> 'skip' GROUP BY Cat, Owner ORDER BY Cat, Refs DESC;");
            return sql.ToString();
        }

        /// <summary>
        /// Every reference that shares a source line with a handler attribute (the "handler index", ~24k rows on PU73,
        /// ~1 s). Loaded once per session and filtered in memory per element.
        /// </summary>
        public static string HandlerIndex(int attributes) =>
            // Starts from the (few thousand) handler-attribute rows; FORCE ORDER keeps that plan.
            Preamble +
            "WITH h AS (SELECT r7.SourceId, r7.Line, r7.TargetId AS AttrId FROM dbo.[References] r7 " +
            "WHERE r7.Kind = 7 AND r7.TargetId IN (" + Params("t", attributes) + ")), " +
            "c AS (SELECT h.SourceId, h.AttrId, r1.TargetId, r1.Line FROM h " +
            "JOIN dbo.[References] r1 ON r1.SourceId = h.SourceId AND r1.Line = h.Line AND r1.Kind IN (1, 2)) " +
            "SELECT DISTINCT c.SourceId, c.TargetId, a.Path AS AttributePath, s.Path AS SourcePath, t.Path AS TargetPath, " +
            "s.ModuleId AS SourceModuleId, t.ModuleId AS TargetModuleId, c.Line " +
            "FROM c JOIN dbo.Names t ON t.Id = c.TargetId JOIN dbo.Names s ON s.Id = c.SourceId JOIN dbo.Names a ON a.Id = c.AttrId " +
            "WHERE t.Path NOT LIKE N'/Classes/%Attribute' OPTION (FORCE ORDER);";

        /// <summary>
        /// References from one element (or its members) to another (or its members), for the Relations view's details.
        /// Parameters: @s0.. / @sp0.. (source names and escaped "name/%" prefixes), @t0.. / @tp0.. (target), @max.
        /// </summary>
        public static string ReferencesBetween(int sources, int targets)
        {
            string Side(string exact, string prefix, int count) => string.Join(" UNION ", Enumerable.Range(0, count).Select(i =>
                "SELECT Id, Path FROM dbo.Names WHERE Path = @" + exact + i +
                " UNION SELECT Id, Path FROM dbo.Names WHERE Path LIKE @" + prefix + i + " ESCAPE N'\\'"));

            return Preamble +
                "WITH s AS (" + Side("s", "sp", sources) + "), t AS (" + Side("t", "tp", targets) + ") " +
                "SELECT TOP (@max) s.Path AS SourcePath, t.Path AS TargetPath, r.Kind, MIN(r.Line) AS Line, COUNT(*) AS Refs " +
                "FROM s JOIN dbo.[References] r ON r.SourceId = s.Id JOIN t ON t.Id = r.TargetId " +
                "GROUP BY s.Path, t.Path, r.Kind ORDER BY s.Path, MIN(r.Line);";
        }

        /// <summary>
        /// Everything that references any of the given names (all reference kinds except tags), aggregated per target,
        /// source and kind — one level of Impact Analysis. Uses the References_TargetId index.
        /// Parameters: @t0.. (target name ids), @max (row cap).
        /// </summary>
        public static string Referencing(int targets) =>
            Preamble +
            "SELECT TOP (@max) r.TargetId, r.SourceId, r.Kind, COUNT(*) AS Refs, MIN(r.Line) AS FirstLine, s.Path, s.ModuleId " +
            "FROM dbo.[References] r JOIN dbo.Names s ON s.Id = r.SourceId " +
            "WHERE r.TargetId IN (" + Params("t", targets) + ") AND r.Kind <> 9 " +
            "GROUP BY r.TargetId, r.SourceId, r.Kind, s.Path, s.ModuleId ORDER BY r.TargetId, s.Path;";

        /// <summary>
        /// Names under an element (any of the @p0.. "Root/Name/%" prefixes) whose last segment is @suffix ("%/PartName"),
        /// without metadata property suffixes — how a field group, index, control or data source is spelled in X++ and in metadata.
        /// </summary>
        public static string NamesEndingWith(int prefixes) =>
            Preamble +
            "SELECT TOP (@max) n.Id, n.Path, n.ModuleId FROM dbo.Names n WHERE (" +
            string.Join(" OR ", Enumerable.Range(0, prefixes).Select(i => "n.Path LIKE @p" + i + " ESCAPE N'\\'")) +
            ") AND n.Path NOT LIKE N'%?%' AND n.Path LIKE @suffix ESCAPE N'\\' ORDER BY n.Path;";

        /// <summary>
        /// Distinct referencing names per target, at most @perTarget each (ROW_NUMBER per target, so a heavily used target
        /// cannot crowd out the others in the batch). Self-references and tags are left out. Uses the References_TargetId index.
        /// Parameters: @t0.. (target name ids), @perTarget.
        /// </summary>
        public static string InboundSample(int targets) =>
            Preamble +
            "WITH x AS (SELECT DISTINCT r.TargetId, r.SourceId FROM dbo.[References] r " +
            "WHERE r.TargetId IN (" + Params("t", targets) + ") AND r.SourceId <> r.TargetId AND r.Kind <> 9), " +
            "y AS (SELECT x.TargetId, x.SourceId, s.Path, s.ModuleId, ROW_NUMBER() OVER (PARTITION BY x.TargetId ORDER BY x.SourceId) AS Rn " +
            "FROM x JOIN dbo.Names s ON s.Id = x.SourceId) " +
            "SELECT TargetId, SourceId, Path, ModuleId FROM y WHERE Rn <= @perTarget;";

        /// <summary>Which of the given names are the source of a MethodOverride (10) or Attribute (7) reference. Parameters: @s0...</summary>
        public static string OverrideAndAttributeSources(int sources) =>
            Preamble +
            "SELECT DISTINCT r.SourceId, r.Kind FROM dbo.[References] r WHERE r.SourceId IN (" + Params("s", sources) + ") AND r.Kind IN (7, 10);";

        public const string NamesByPrefix =
            Preamble +
            "SELECT TOP (@max) n.Id, n.Path, n.ModuleId FROM dbo.Names n " +
            "WHERE n.Path LIKE @prefix ESCAPE N'\\' AND n.Path NOT LIKE @deeper ESCAPE N'\\' ORDER BY n.Path;";

        /// <summary>Element-name prefix search over several roots (@r0.. patterns, @d0.. "deeper" exclusions).</summary>
        public static string SearchElements(int roots)
        {
            var parts = Enumerable.Range(0, roots).Select(i =>
                "SELECT * FROM (SELECT TOP (@max) n.Id, n.Path, n.ModuleId FROM dbo.Names n WHERE n.Path LIKE @r" + i +
                " ESCAPE N'\\' AND n.Path NOT LIKE @d" + i + " ESCAPE N'\\' AND n.Path NOT LIKE N'%?%' ORDER BY LEN(n.Path)) x" + i);
            return Preamble + string.Join(" UNION ALL ", parts) + ";";
        }

        public static string Params(string prefix, int count) =>
            string.Join(", ", Enumerable.Range(0, count).Select(i => "@" + prefix + i));

        /// <summary>Escapes a literal for use inside a LIKE pattern with <c>ESCAPE '\'</c>.</summary>
        public static string EscapeLike(string value) =>
            (value ?? string.Empty).Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_").Replace("[", "\\[");
    }
}
