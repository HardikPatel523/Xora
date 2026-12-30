using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Xora.Analysis.Trace
{
    /// <summary>What one <c>?</c> placeholder (or literal) of a statement compares or assigns.</summary>
    public sealed class SqlSlot
    {
        /// <summary>1-based placeholder position (matches the bind's <c>sqlColumnId</c>); 0 for a literal in the text.</summary>
        public int Position { get; set; }

        /// <summary>Table of the column (physical name as in the statement), when it can be told from the text.</summary>
        public string Table { get; set; }

        /// <summary>Column name (upper case as in the statement); null when the placeholder is not next to a column.</summary>
        public string Column { get; set; }

        /// <summary><c>=</c>, <c>&lt;&gt;</c>, <c>LIKE</c>, <c>IN</c>, <c>SET</c> (update assignment), <c>VALUES</c> (insert) …</summary>
        public string Operator { get; set; }

        /// <summary>For literals: the value as written in the statement (quotes removed).</summary>
        public string Literal { get; set; }

        /// <summary>Kernel-managed columns (partition, company, record version, created/modified stamps).</summary>
        public bool IsSystem { get; set; }
    }

    /// <summary>
    /// The shape of a traced SQL statement: operation, main table and what each placeholder stands for. Parsed from the
    /// statement text only (D365 generates regular, aliased SQL: <c>FROM CUSTTABLE T1 … WHERE T1.ACCOUNTNUM=?</c>).
    /// Placeholders whose column cannot be told are left without a column rather than guessed.
    /// </summary>
    public sealed class SqlShape
    {
        private static readonly HashSet<string> SystemColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "PARTITION", "DATAAREAID", "RECVERSION", "RECID", "MODIFIEDBY", "CREATEDBY", "MODIFIEDDATETIME", "CREATEDDATETIME",
            "MODIFIEDTRANSACTIONID", "CREATEDTRANSACTIONID", "SYSROWVERSION", "TABLEID",
        };

        private static readonly Regex TableRef = new Regex(
            @"\b(?:FROM|JOIN|UPDATE|INTO|APPLY)\s+(?!SELECT\b)\[?(?<table>[A-Za-z_#][\w#]*)\]?(?:\s+(?:AS\s+)?(?<alias>(?!WHERE\b|SET\b|ON\b|WITH\b|INNER\b|LEFT\b|RIGHT\b|CROSS\b|OUTER\b|JOIN\b|ORDER\b|GROUP\b|OPTION\b|VALUES\b|SELECT\b)[A-Za-z_]\w*))?",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex Comparison = new Regex(
            @"(?:(?<alias>[A-Za-z_]\w*)\.)?\[?(?<column>[A-Za-z_]\w*)\]?\s*\)*\s*(?<op>=|<>|!=|>=|<=|>|<|\bLIKE\b|\bIN\s*\((?:\s*\?\s*,)*)\s*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.RightToLeft);

        private static readonly Regex LiteralComparison = new Regex(
            @"(?:(?<alias>[A-Za-z_]\w*)\.)?(?<column>[A-Za-z_]\w*)\s*(?<op>=|<>|!=|>=|<=|>|<|\bLIKE\b)\s*(?:N?'(?<text>(?:[^']|'')*)'|(?<number>-?\d+(?:\.\d+)?)\b)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Regex InsertColumns = new Regex(
            @"^\s*INSERT\s+INTO\s+\[?(?<table>\w+)\]?\s*\((?<columns>[^)]*)\)\s*VALUES\s*\((?<values>.*)\)\s*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);

        public string Operation { get; private set; } = "OTHER";

        /// <summary>The table the statement reads or writes first (null for procedure calls and other statements).</summary>
        public string Table { get; private set; }

        public List<string> Tables { get; } = new List<string>();

        /// <summary>Placeholders by position (index 0 = position 1).</summary>
        public List<SqlSlot> Placeholders { get; } = new List<SqlSlot>();

        /// <summary>Values written into the statement text (e.g. <c>DATAAREAID=N'usmf'</c>): captured, not inferred.</summary>
        public List<SqlSlot> Literals { get; } = new List<SqlSlot>();

        public static SqlShape Parse(string sql)
        {
            var shape = new SqlShape();
            if (string.IsNullOrWhiteSpace(sql))
            {
                return shape;
            }

            var trimmed = sql.TrimStart(' ', '\t', '\r', '\n', '(');
            var first = new string(trimmed.TakeWhile(c => char.IsLetter(c) || c == '{').ToArray()).ToUpperInvariant();
            shape.Operation = first == "SELECT" || first == "WITH" ? "SELECT"
                : first == "INSERT" ? "INSERT"
                : first == "UPDATE" ? "UPDATE"
                : first == "DELETE" ? "DELETE"
                : first == "MERGE" ? "MERGE"
                : first.StartsWith("{", StringComparison.Ordinal) || first == "EXEC" || first == "EXECUTE" ? "CALL"
                : first == "DECLARE" || first == "SET" ? "BATCH" : "OTHER";

            // Blank out string literals so that '?' or keywords inside them are not taken for syntax.
            var masked = MaskLiterals(sql);
            var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in TableRef.Matches(masked))
            {
                var table = m.Groups["table"].Value;
                if (table.StartsWith("#", StringComparison.Ordinal) && shape.Table != null)
                {
                    continue;
                }

                if (!shape.Tables.Contains(table, StringComparer.OrdinalIgnoreCase))
                {
                    shape.Tables.Add(table);
                }

                shape.Table = shape.Table ?? table;
                if (m.Groups["alias"].Success)
                {
                    aliases[m.Groups["alias"].Value] = table;
                }
            }

            string TableOf(string alias) =>
                string.IsNullOrEmpty(alias) ? shape.Table : aliases.TryGetValue(alias, out var t) ? t : null;

            var insert = shape.Operation == "INSERT" ? InsertColumns.Match(masked) : Match.Empty;
            List<string> insertColumns = null;
            List<string> insertValues = null;
            if (insert.Success)
            {
                insertColumns = insert.Groups["columns"].Value.Split(',').Select(c => c.Trim().Trim('[', ']')).ToList();
                insertValues = SplitTopLevel(insert.Groups["values"].Value);
            }

            var position = 0;
            var setStart = shape.Operation == "UPDATE" ? IndexOfWord(masked, "SET") : -1;
            var whereStart = IndexOfWord(masked, "WHERE");
            for (var i = 0; i < masked.Length; i++)
            {
                if (masked[i] != '?')
                {
                    continue;
                }

                position++;
                var slot = new SqlSlot { Position = position };
                if (insertColumns != null && insertValues != null && insertValues.Count == insertColumns.Count)
                {
                    var valueIndex = PlaceholderValueIndex(insertValues, position);
                    if (valueIndex >= 0)
                    {
                        slot.Column = insertColumns[valueIndex].ToUpperInvariant();
                        slot.Table = shape.Table;
                        slot.Operator = "VALUES";
                    }
                }
                else
                {
                    var before = masked.Substring(Math.Max(0, i - 200), Math.Min(i, 200));
                    var m = Comparison.Match(before);
                    if (m.Success)
                    {
                        slot.Column = m.Groups["column"].Value.ToUpperInvariant();
                        slot.Table = TableOf(m.Groups["alias"].Value);
                        var op = m.Groups["op"].Value.Trim().ToUpperInvariant();
                        slot.Operator = op.StartsWith("IN", StringComparison.Ordinal) ? "IN" : op;
                        if (setStart >= 0 && i > setStart && (whereStart < 0 || i < whereStart) && slot.Operator == "=")
                        {
                            slot.Operator = "SET";
                        }
                    }
                }

                slot.IsSystem = slot.Column != null && SystemColumns.Contains(slot.Column);
                shape.Placeholders.Add(slot);
            }

            foreach (Match m in LiteralComparison.Matches(sql))
            {
                if (m.Index > 0 && (char.IsLetterOrDigit(sql[m.Index - 1]) || sql[m.Index - 1] == '_'))
                {
                    continue;
                }

                var column = m.Groups["column"].Value.ToUpperInvariant();
                if (column == "TOP" || char.IsDigit(column[0]))
                {
                    continue;
                }

                shape.Literals.Add(new SqlSlot
                {
                    Position = 0,
                    Column = column,
                    Table = TableOf(m.Groups["alias"].Value),
                    Operator = m.Groups["op"].Value.ToUpperInvariant(),
                    Literal = m.Groups["text"].Success ? m.Groups["text"].Value.Replace("''", "'") : m.Groups["number"].Value,
                    IsSystem = SystemColumns.Contains(column),
                });
            }

            return shape;
        }

        /// <summary>Replaces the contents of string literals with spaces (same length), keeping the quotes.</summary>
        public static string MaskLiterals(string sql)
        {
            var chars = sql.ToCharArray();
            var inString = false;
            for (var i = 0; i < chars.Length; i++)
            {
                if (chars[i] == '\'')
                {
                    if (inString && i + 1 < chars.Length && chars[i + 1] == '\'')
                    {
                        chars[i] = ' ';
                        chars[++i] = ' ';
                        continue;
                    }

                    inString = !inString;
                    continue;
                }

                if (inString)
                {
                    chars[i] = ' ';
                }
            }

            return new string(chars);
        }

        private static int IndexOfWord(string text, string word)
        {
            var m = Regex.Match(text, @"\b" + word + @"\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return m.Success ? m.Index : -1;
        }

        private static List<string> SplitTopLevel(string text)
        {
            var parts = new List<string>();
            var depth = 0;
            var current = new StringBuilder();
            foreach (var c in text)
            {
                if (c == '(')
                {
                    depth++;
                }
                else if (c == ')')
                {
                    depth--;
                }

                if (c == ',' && depth == 0)
                {
                    parts.Add(current.ToString().Trim());
                    current.Clear();
                    continue;
                }

                current.Append(c);
            }

            parts.Add(current.ToString().Trim());
            return parts;
        }

        /// <summary>Which VALUES item holds the n-th placeholder (counting placeholders across the items).</summary>
        private static int PlaceholderValueIndex(List<string> values, int position)
        {
            var seen = 0;
            for (var i = 0; i < values.Count; i++)
            {
                var count = values[i].Count(c => c == '?');
                if (position <= seen + count)
                {
                    return count == 1 && values[i].Trim() == "?" ? i : -1;
                }

                seen += count;
            }

            return -1;
        }
    }
}
