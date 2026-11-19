using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Xora.Metadata
{
    public enum XppTokenKind
    {
        Identifier,
        Number,
        String,
        Symbol,
    }

    public sealed class XppToken
    {
        public XppTokenKind Kind { get; set; }

        public string Text { get; set; }

        public int Offset { get; set; }

        public int Line { get; set; }

        public bool Is(string text) => string.Equals(Text, text, StringComparison.OrdinalIgnoreCase);

        public override string ToString() => Text;
    }

    /// <summary>How a predicate constrains a field, as far as an index seek is concerned.</summary>
    public enum PredicateKind
    {
        /// <summary><c>==</c>, a bare boolean field, or a join condition: usable as an equality key.</summary>
        Equal,

        /// <summary><c>in</c> a container: several equality seeks.</summary>
        In,

        /// <summary><c>&lt;</c>, <c>&lt;=</c>, <c>&gt;</c>, <c>&gt;=</c>, or <c>like</c> without a leading wildcard: a range on the key.</summary>
        Range,

        /// <summary><c>!=</c>, <c>like</c> with a leading wildcard: does not narrow an index seek.</summary>
        NotSargable,
    }

    public sealed class XppPredicate
    {
        public string Variable { get; set; }

        public string Field { get; set; }

        public PredicateKind Kind { get; set; }

        public string Operator { get; set; }

        public string ValueText { get; set; }

        /// <summary>For a join condition: the other buffer (its value comes from the joined row).</summary>
        public string JoinVariable { get; set; }

        public override string ToString() => Variable + "." + Field + " " + Operator + " " + ValueText;
    }

    /// <summary>One buffer of a select statement: the root (<c>select x</c>) or a joined one (<c>join y</c>).</summary>
    public sealed class XppSelectTable
    {
        public string Variable { get; set; }

        /// <summary>Empty for the root; <c>join</c>, <c>outer join</c>, <c>exists join</c> or <c>notexists join</c>.</summary>
        public string Join { get; set; } = string.Empty;

        /// <summary>Selected fields; null when the statement selects all fields.</summary>
        public List<string> FieldList { get; set; }

        public List<string> OrderBy { get; } = new List<string>();

        public List<string> GroupBy { get; } = new List<string>();

        public string IndexHint { get; set; }

        public bool HasWhere { get; set; }
    }

    public sealed class XppSelectStatement
    {
        /// <summary>0-based line within the scanned source.</summary>
        public int Line { get; set; }

        public int Offset { get; set; }

        public int EndOffset { get; set; }

        public bool IsWhileSelect { get; set; }

        /// <summary>The field list uses an aggregate (<c>count</c>, <c>sum</c>, <c>avg</c>, <c>minof</c>, <c>maxof</c>): one row by definition.</summary>
        public bool HasAggregate { get; set; }

        public HashSet<string> Options { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public List<XppSelectTable> Tables { get; } = new List<XppSelectTable>();

        /// <summary>Every predicate of every where clause (field of a buffer of this statement vs a value or another buffer).</summary>
        public List<XppPredicate> Predicates { get; } = new List<XppPredicate>();

        /// <summary>Why the where clauses could not be understood completely (<c>||</c>, a function on a field, …).</summary>
        public List<string> Unsupported { get; } = new List<string>();

        /// <summary>Parenthesized OR groups AND-ed with the rest: they only filter further and are left out of index matching.</summary>
        public List<string> IgnoredConditions { get; } = new List<string>();

        /// <summary>Compact one-line text of the statement (for evidence).</summary>
        public string Text { get; set; }

        public XppLoop Loop { get; set; }

        public XppSelectTable Root => Tables.Count > 0 ? Tables[0] : null;

        public bool IsUnderstood => Unsupported.Count == 0 && Tables.Count > 0 && Tables.All(t => t.Variable != null);

        public IEnumerable<XppPredicate> PredicatesOn(string variable) =>
            Predicates.Where(p => string.Equals(p.Variable, variable, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A loop body: a <c>while select</c>, <c>while</c>, <c>for</c> or <c>do</c> block.</summary>
    public sealed class XppLoop
    {
        public string Kind { get; set; }

        public int Line { get; set; }

        public int BodyStart { get; set; }

        public int BodyEnd { get; set; }

        /// <summary>For <c>while select</c>: the buffers it iterates.</summary>
        public List<string> Variables { get; } = new List<string>();

        public XppLoop Parent { get; set; }
    }

    /// <summary>A static call such as <c>CustTable::find(accountNum)</c>.</summary>
    public sealed class XppStaticCall
    {
        public string Type { get; set; }

        public string Method { get; set; }

        public string Arguments { get; set; }

        public int Line { get; set; }

        public int Offset { get; set; }

        public XppLoop Loop { get; set; }
    }

    /// <summary>How a table buffer variable is used outside the select statements that fill it.</summary>
    public sealed class XppBufferUsage
    {
        public HashSet<string> FieldsRead { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> MethodsCalled { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The buffer is passed, returned, assigned or otherwise leaves the method: its field use is unknown.</summary>
        public bool Escapes { get; set; }

        public int SelectCount { get; set; }
    }

    /// <summary>Result of scanning one method (or a block of X++ source).</summary>
    public sealed class XppSourceAnalysis
    {
        public List<XppToken> Tokens { get; } = new List<XppToken>();

        public List<XppSelectStatement> Selects { get; } = new List<XppSelectStatement>();

        public List<XppLoop> Loops { get; } = new List<XppLoop>();

        public List<XppStaticCall> StaticCalls { get; } = new List<XppStaticCall>();

        /// <summary>Declared variables and parameters → type name (as written).</summary>
        public Dictionary<string, string> VariableTypes { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Dynamic query construction found in the source (Query/QueryBuildDataSource API).</summary>
        public List<(int Line, string What)> DynamicQueries { get; } = new List<(int, string)>();

        public int LineCount { get; set; }

        public XppLoop LoopAt(int offset)
        {
            XppLoop innermost = null;
            foreach (var loop in Loops)
            {
                if (offset >= loop.BodyStart && offset < loop.BodyEnd && (innermost == null || loop.BodyStart >= innermost.BodyStart))
                {
                    innermost = loop;
                }
            }

            return innermost;
        }

        /// <summary>Usage of a buffer outside select statements.</summary>
        public XppBufferUsage UsageOf(string variable)
        {
            var usage = new XppBufferUsage();
            var tokens = Tokens;
            for (var i = 0; i < tokens.Count; i++)
            {
                var token = tokens[i];
                if (token.Kind != XppTokenKind.Identifier || !token.Is(variable))
                {
                    continue;
                }

                var previous = i > 0 ? tokens[i - 1] : null;
                if (previous != null && (previous.Is(".") || previous.Is("::")))
                {
                    continue; // a member of something else, e.g. this.variable
                }

                var select = Selects.FirstOrDefault(s => token.Offset >= s.Offset && token.Offset < s.EndOffset);
                if (select != null)
                {
                    if (select.Tables.Any(t => string.Equals(t.Variable, variable, StringComparison.OrdinalIgnoreCase)) &&
                        (previous == null || !previous.Is(".")) && i + 1 < tokens.Count && !tokens[i + 1].Is("."))
                    {
                        usage.SelectCount++;
                    }

                    continue; // use inside its own select (where, join) is part of the statement
                }

                if (VariableTypes.ContainsKey(variable) && previous != null && previous.Kind == XppTokenKind.Identifier &&
                    string.Equals(VariableTypes[variable], previous.Text, StringComparison.OrdinalIgnoreCase))
                {
                    continue; // the declaration
                }

                if (previous != null && (previous.Is("next") || (previous.Is(",") && IsDeclarationList(i))))
                {
                    continue; // next buffer; further names in a declaration list
                }

                if (i + 2 < tokens.Count && tokens[i + 1].Is(".") && tokens[i + 2].Kind == XppTokenKind.Identifier)
                {
                    var member = tokens[i + 2].Text;
                    if (i + 3 < tokens.Count && tokens[i + 3].Is("("))
                    {
                        usage.MethodsCalled.Add(member);
                    }
                    else if (i + 3 < tokens.Count && tokens[i + 3].Is("=") && !(i + 4 < tokens.Count && tokens[i + 4].Is("=")))
                    {
                        usage.Escapes = true; // field assignment: the record is being written
                    }
                    else
                    {
                        usage.FieldsRead.Add(member);
                    }

                    continue;
                }

                // A bare buffer in a condition (if (buffer), !buffer) tests RecId; anything else lets it escape.
                var next = i + 1 < tokens.Count ? tokens[i + 1] : null;
                var beforeParen = i > 1 ? tokens[i - 2] : null;
                var conditionParen = previous != null && previous.Is("(") &&
                                     (beforeParen == null || beforeParen.Is("if") || beforeParen.Is("while") || beforeParen.Is("!") || beforeParen.Is("(") ||
                                      beforeParen.Is("&&") || beforeParen.Is("||")); // "if (buffer)", not "method(buffer)"
                var conditionLeft = previous != null && (conditionParen || previous.Is("!") || previous.Is("&&") || previous.Is("||"));
                var conditionRight = next != null && (next.Is(")") || next.Is("&&") || next.Is("||"));
                if (conditionLeft && conditionRight)
                {
                    usage.FieldsRead.Add("RecId");
                }
                else
                {
                    usage.Escapes = true;
                }
            }

            return usage;
        }

        private bool IsDeclarationList(int index)
        {
            // "Type a, b;" — walk back over "name ," pairs to a type name at a statement start.
            var i = index - 1;
            while (i >= 2 && Tokens[i].Is(",") && Tokens[i - 1].Kind == XppTokenKind.Identifier)
            {
                i -= 2;
                if (Tokens[i].Kind == XppTokenKind.Identifier && VariableTypes.TryGetValue(Tokens[i + 1].Text, out var type) && Tokens[i].Is(type))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Static scanner for X++ data access: tokenizes method source (comments skipped, strings kept as tokens), finds
    /// <c>select</c>/<c>while select</c> statements and parses their options, field lists, buffers, joins, where
    /// predicates, order/group by and index hints, and the loop each one runs in. It is a deliberately small parser:
    /// whatever it does not understand is recorded in <see cref="XppSelectStatement.Unsupported"/> instead of guessed.
    /// </summary>
    public static class XppQueryScanner
    {
        private static readonly HashSet<string> SelectOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "firstonly", "firstonly1", "firstonly10", "firstonly100", "firstonly1000", "firstfast", "forupdate", "nofetch",
            "forcenestedloop", "forceselectorder", "forceplaceholders", "forceliterals", "crosscompany", "reverse",
            "optimisticlock", "pessimisticlock", "repeatableread", "generateonly", "validtimestate",
        };

        private static readonly HashSet<string> Aggregates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "sum", "avg", "count", "minof", "maxof",
        };

        private static readonly HashSet<string> Keywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "select", "while", "for", "do", "if", "else", "return", "where", "join", "exists", "notexists", "outer", "order", "group",
            "by", "index", "hint", "from", "next", "new", "case", "switch", "break", "continue", "throw", "try", "catch", "finally",
            "ttsbegin", "ttscommit", "ttsabort", "public", "private", "protected", "internal", "static", "final", "abstract",
            "display", "edit", "server", "client", "void", "var", "in", "like", "asc", "desc", "true", "false", "null", "this",
            "super", "delete_from", "update_recordset", "insert_recordset", "setting", "using", "is", "as", "default", "changecompany",
        };

        private static readonly string[] ClauseKeywords = { "where", "order", "group", "index", "join", "exists", "notexists", "outer" };

        /// <summary>Scans X++ source. <paramref name="extraDeclarations"/> (e.g. a class declaration) adds member variable types.</summary>
        public static XppSourceAnalysis Analyze(string source, string extraDeclarations = null)
        {
            var result = new XppSourceAnalysis();
            source = source ?? string.Empty;
            result.Tokens.AddRange(Tokenize(source));
            result.LineCount = source.Split('\n').Length;
            if (!string.IsNullOrEmpty(extraDeclarations))
            {
                CollectDeclarations(Tokenize(extraDeclarations), result.VariableTypes);
            }

            CollectDeclarations(result.Tokens, result.VariableTypes);
            FindLoopsAndSelects(result);
            FindStaticCalls(result);
            FindDynamicQueries(result);
            return result;
        }

        public static List<XppToken> Tokenize(string source)
        {
            var tokens = new List<XppToken>();
            var line = 0;
            var i = 0;
            while (i < source.Length)
            {
                var c = source[i];
                if (c == '\n')
                {
                    line++;
                    i++;
                    continue;
                }

                if (char.IsWhiteSpace(c))
                {
                    i++;
                    continue;
                }

                if (c == '/' && i + 1 < source.Length && source[i + 1] == '/')
                {
                    while (i < source.Length && source[i] != '\n')
                    {
                        i++;
                    }

                    continue;
                }

                if (c == '/' && i + 1 < source.Length && source[i + 1] == '*')
                {
                    i += 2;
                    while (i < source.Length && !(source[i] == '*' && i + 1 < source.Length && source[i + 1] == '/'))
                    {
                        if (source[i] == '\n')
                        {
                            line++;
                        }

                        i++;
                    }

                    i = Math.Min(source.Length, i + 2);
                    continue;
                }

                var start = i;
                var startLine = line;
                if (c == '"' || c == '\'' || (c == '@' && i + 1 < source.Length && (source[i + 1] == '"' || source[i + 1] == '\'')))
                {
                    var verbatim = c == '@';
                    var quote = verbatim ? source[i + 1] : c;
                    i += verbatim ? 2 : 1;
                    while (i < source.Length)
                    {
                        if (source[i] == '\n')
                        {
                            line++;
                        }

                        if (!verbatim && source[i] == '\\' && i + 1 < source.Length)
                        {
                            i += 2;
                            continue;
                        }

                        if (source[i] == quote)
                        {
                            if (verbatim && i + 1 < source.Length && source[i + 1] == quote)
                            {
                                i += 2;
                                continue;
                            }

                            i++;
                            break;
                        }

                        i++;
                    }

                    tokens.Add(new XppToken { Kind = XppTokenKind.String, Text = source.Substring(start, i - start), Offset = start, Line = startLine });
                    continue;
                }

                if (char.IsLetter(c) || c == '_')
                {
                    while (i < source.Length && (char.IsLetterOrDigit(source[i]) || source[i] == '_'))
                    {
                        i++;
                    }

                    tokens.Add(new XppToken { Kind = XppTokenKind.Identifier, Text = source.Substring(start, i - start), Offset = start, Line = startLine });
                    continue;
                }

                if (char.IsDigit(c))
                {
                    while (i < source.Length && (char.IsLetterOrDigit(source[i]) || source[i] == '.'))
                    {
                        i++;
                    }

                    tokens.Add(new XppToken { Kind = XppTokenKind.Number, Text = source.Substring(start, i - start), Offset = start, Line = startLine });
                    continue;
                }

                var two = i + 1 < source.Length ? source.Substring(i, 2) : null;
                if (two == "::" || two == "==" || two == "!=" || two == "<=" || two == ">=" || two == "&&" || two == "||" || two == "++" || two == "--" ||
                    two == "+=" || two == "-=")
                {
                    tokens.Add(new XppToken { Kind = XppTokenKind.Symbol, Text = two, Offset = start, Line = startLine });
                    i += 2;
                    continue;
                }

                tokens.Add(new XppToken { Kind = XppTokenKind.Symbol, Text = c.ToString(), Offset = start, Line = startLine });
                i++;
            }

            return tokens;
        }

        private static bool IsName(XppToken token) => token != null && token.Kind == XppTokenKind.Identifier && !Keywords.Contains(token.Text);

        /// <summary>"Type name;" / "Type name =" / "Type name," / "Type name)" — declarations and parameters.</summary>
        private static void CollectDeclarations(List<XppToken> tokens, Dictionary<string, string> types)
        {
            for (var i = 0; i + 2 < tokens.Count; i++)
            {
                var previous = i > 0 ? tokens[i - 1] : null;
                var startOfDeclaration = previous == null || previous.Is(";") || previous.Is("{") || previous.Is("}") || previous.Is("(") ||
                                         (previous.Is(",") && i > 1 && IsInParameterList(tokens, i));
                if (!startOfDeclaration || !IsName(tokens[i]) || !IsName(tokens[i + 1]))
                {
                    continue;
                }

                var after = tokens[i + 2];
                if (!(after.Is(";") || after.Is("=") || after.Is(",") || after.Is(")")))
                {
                    continue;
                }

                var type = tokens[i].Text;
                types[tokens[i + 1].Text] = type;

                // "Type a, b, c;" outside a parameter list
                if (after.Is(",") && !IsInParameterList(tokens, i + 2))
                {
                    for (var k = i + 3; k < tokens.Count && IsName(tokens[k]); k += 2)
                    {
                        types[tokens[k].Text] = type;
                        if (k + 1 >= tokens.Count || !tokens[k + 1].Is(","))
                        {
                            break;
                        }
                    }
                }
            }
        }

        private static bool IsInParameterList(List<XppToken> tokens, int index)
        {
            var depth = 0;
            for (var k = index - 1; k >= 0; k--)
            {
                if (tokens[k].Is(")"))
                {
                    depth++;
                }
                else if (tokens[k].Is("("))
                {
                    if (depth == 0)
                    {
                        return true;
                    }

                    depth--;
                }
                else if (tokens[k].Is(";") || tokens[k].Is("{") || tokens[k].Is("}"))
                {
                    return false;
                }
            }

            return false;
        }

        private static void FindLoopsAndSelects(XppSourceAnalysis result)
        {
            var tokens = result.Tokens;
            var blocks = new Stack<XppLoop>(); // null entries are plain blocks
            var pendingLoop = (XppLoop)null;
            var singleStatementLoops = new List<(XppLoop loop, int depth)>();
            var braceDepth = 0;
            for (var i = 0; i < tokens.Count; i++)
            {
                var token = tokens[i];
                if (token.Is("{"))
                {
                    braceDepth++;
                    if (pendingLoop != null)
                    {
                        pendingLoop.BodyStart = token.Offset;
                        blocks.Push(pendingLoop);
                        pendingLoop = null;
                    }
                    else
                    {
                        blocks.Push(null);
                    }

                    continue;
                }

                if (token.Is("}"))
                {
                    braceDepth--;
                    if (blocks.Count > 0)
                    {
                        var closed = blocks.Pop();
                        if (closed != null)
                        {
                            closed.BodyEnd = token.Offset + 1;
                        }
                    }

                    continue;
                }

                if (token.Is(";"))
                {
                    for (var k = singleStatementLoops.Count - 1; k >= 0; k--)
                    {
                        if (singleStatementLoops[k].depth == braceDepth)
                        {
                            singleStatementLoops[k].loop.BodyEnd = token.Offset + 1;
                            singleStatementLoops.RemoveAt(k);
                        }
                    }

                    continue;
                }

                var previous = i > 0 ? tokens[i - 1] : null;
                var memberAccess = previous != null && (previous.Is(".") || previous.Is("::"));
                if (memberAccess || token.Kind != XppTokenKind.Identifier)
                {
                    continue;
                }

                if (token.Is("while") && i + 1 < tokens.Count && tokens[i + 1].Is("select"))
                {
                    var select = ParseSelect(tokens, i + 1, result, out var end);
                    select.IsWhileSelect = true;
                    select.Offset = token.Offset;
                    select.Line = token.Line;
                    select.Loop = Enclosing(result, blocks, singleStatementLoops, token.Offset);
                    result.Selects.Add(select);
                    var loop = new XppLoop { Kind = "while select", Line = token.Line, Parent = select.Loop };
                    loop.Variables.AddRange(select.Tables.Select(t => t.Variable).Where(v => v != null));
                    result.Loops.Add(loop);
                    if (end < tokens.Count && tokens[end].Is("{"))
                    {
                        pendingLoop = loop;
                    }
                    else
                    {
                        loop.BodyStart = end < tokens.Count ? tokens[end].Offset : int.MaxValue;
                        singleStatementLoops.Add((loop, braceDepth));
                    }

                    i = end - 1;
                    continue;
                }

                if (token.Is("while") || token.Is("for"))
                {
                    var close = MatchParen(tokens, i + 1);
                    if (close < 0)
                    {
                        continue;
                    }

                    var loop = new XppLoop { Kind = token.Text.ToLowerInvariant(), Line = token.Line, Parent = Enclosing(result, blocks, singleStatementLoops, token.Offset) };
                    if (IsDoWhileTail(tokens, i, close))
                    {
                        i = close;
                        continue; // "} while (cond);" closes a do-loop
                    }

                    result.Loops.Add(loop);
                    if (close + 1 < tokens.Count && tokens[close + 1].Is("{"))
                    {
                        pendingLoop = loop;
                    }
                    else
                    {
                        loop.BodyStart = close + 1 < tokens.Count ? tokens[close + 1].Offset : int.MaxValue;
                        singleStatementLoops.Add((loop, braceDepth));
                    }

                    i = close;
                    continue;
                }

                if (token.Is("do") && i + 1 < tokens.Count && tokens[i + 1].Is("{"))
                {
                    var loop = new XppLoop { Kind = "do", Line = token.Line, Parent = Enclosing(result, blocks, singleStatementLoops, token.Offset) };
                    result.Loops.Add(loop);
                    pendingLoop = loop;
                    continue;
                }

                if (token.Is("select"))
                {
                    var select = ParseSelect(tokens, i, result, out var end);
                    select.Loop = Enclosing(result, blocks, singleStatementLoops, token.Offset);
                    result.Selects.Add(select);
                    i = end - 1;
                }
            }

            foreach (var loop in result.Loops.Where(l => l.BodyEnd == 0))
            {
                loop.BodyEnd = int.MaxValue; // unterminated (malformed source): to the end
            }
        }

        private static bool IsDoWhileTail(List<XppToken> tokens, int whileIndex, int close) =>
            whileIndex > 0 && tokens[whileIndex - 1].Is("}") && close + 1 < tokens.Count && tokens[close + 1].Is(";");

        private static XppLoop Enclosing(XppSourceAnalysis result, Stack<XppLoop> blocks, List<(XppLoop loop, int depth)> single, int offset)
        {
            foreach (var block in blocks)
            {
                if (block != null)
                {
                    return single.Count > 0 && single[single.Count - 1].loop.BodyStart >= block.BodyStart ? single[single.Count - 1].loop : block;
                }
            }

            return single.Count > 0 ? single[single.Count - 1].loop : null;
        }

        private static int MatchParen(List<XppToken> tokens, int open)
        {
            if (open >= tokens.Count || !tokens[open].Is("("))
            {
                return -1;
            }

            var depth = 0;
            for (var k = open; k < tokens.Count; k++)
            {
                if (tokens[k].Is("("))
                {
                    depth++;
                }
                else if (tokens[k].Is(")") && --depth == 0)
                {
                    return k;
                }
            }

            return -1;
        }

        /// <summary>Parses the select starting at <paramref name="start"/> (the <c>select</c> token); <paramref name="end"/> is the first token after it.</summary>
        private static XppSelectStatement ParseSelect(List<XppToken> tokens, int start, XppSourceAnalysis result, out int end)
        {
            var statement = new XppSelectStatement { Offset = tokens[start].Offset, Line = tokens[start].Line };

            // The statement ends at ";" or "{" at its own parenthesis depth, or at a ")" that closes "(select ...)".
            var depth = 0;
            end = start + 1;
            for (; end < tokens.Count; end++)
            {
                var t = tokens[end];
                if (t.Is("("))
                {
                    depth++;
                }
                else if (t.Is(")"))
                {
                    if (depth == 0)
                    {
                        break;
                    }

                    depth--;
                }
                else if (depth == 0 && (t.Is(";") || t.Is("{") || t.Is("}")))
                {
                    break;
                }
            }

            var body = tokens.GetRange(start + 1, end - start - 1);
            statement.EndOffset = end < tokens.Count ? tokens[end].Offset : int.MaxValue;
            statement.Text = Compact(tokens.GetRange(start, end - start));

            // Split at join keywords (depth 0): segment 0 is the root buffer.
            var segments = new List<(string join, List<XppToken> tokens)>();
            var current = new List<XppToken>();
            var currentJoin = string.Empty;
            depth = 0;
            for (var k = 0; k < body.Count; k++)
            {
                var t = body[k];
                if (t.Is("("))
                {
                    depth++;
                }
                else if (t.Is(")"))
                {
                    depth--;
                }

                if (depth == 0 && t.Kind == XppTokenKind.Identifier)
                {
                    string join = null;
                    var skip = 0;
                    if (t.Is("join"))
                    {
                        join = "join";
                    }
                    else if ((t.Is("exists") || t.Is("notexists") || t.Is("outer")) && k + 1 < body.Count && body[k + 1].Is("join"))
                    {
                        join = t.Text.ToLowerInvariant() + " join";
                        skip = 1;
                    }

                    if (join != null)
                    {
                        segments.Add((currentJoin, current));
                        current = new List<XppToken>();
                        currentJoin = join;
                        k += skip;
                        continue;
                    }
                }

                current.Add(t);
            }

            segments.Add((currentJoin, current));
            var whereClauses = new List<List<XppToken>>();
            foreach (var (join, segment) in segments)
            {
                var table = new XppSelectTable { Join = join };
                statement.Tables.Add(table);
                ParseSegment(segment, table, statement, whereClauses, isRoot: join.Length == 0);
            }

            var variables = new HashSet<string>(statement.Tables.Where(t => t.Variable != null).Select(t => t.Variable), StringComparer.OrdinalIgnoreCase);
            foreach (var where in whereClauses)
            {
                ParseWhere(where, variables, statement);
            }

            return statement;
        }

        private static void ParseSegment(List<XppToken> segment, XppSelectTable table, XppSelectStatement statement, List<List<XppToken>> whereClauses, bool isRoot)
        {
            var k = 0;
            while (k < segment.Count && segment[k].Kind == XppTokenKind.Identifier && SelectOptions.Contains(segment[k].Text))
            {
                statement.Options.Add(segment[k].Text.ToLowerInvariant());
                if (segment[k].Is("crosscompany") && k + 2 < segment.Count && segment[k + 1].Is(":"))
                {
                    k += 2; // crosscompany : companies
                }
                else if (segment[k].Is("validtimestate") && k + 1 < segment.Count && segment[k + 1].Is("("))
                {
                    k = Math.Max(k, MatchParen(segment, k + 1));
                }

                k++;
            }

            // Field list: everything before "from" at depth 0, if there is a "from" before the first clause keyword.
            var from = -1;
            var depth = 0;
            for (var m = k; m < segment.Count; m++)
            {
                if (segment[m].Is("("))
                {
                    depth++;
                }
                else if (segment[m].Is(")"))
                {
                    depth--;
                }
                else if (depth == 0 && segment[m].Is("from"))
                {
                    from = m;
                    break;
                }
                else if (depth == 0 && segment[m].Kind == XppTokenKind.Identifier && ClauseKeywords.Any(segment[m].Is))
                {
                    break;
                }
            }

            if (from >= 0)
            {
                var fieldTokens = segment.GetRange(k, from - k);
                if (fieldTokens.Where((t, n) => t.Kind == XppTokenKind.Identifier && Aggregates.Contains(t.Text) && n + 1 < fieldTokens.Count && fieldTokens[n + 1].Is("(")).Any())
                {
                    statement.HasAggregate = true;
                }

                table.FieldList = ParseFieldList(fieldTokens);
                k = from + 1;
            }

            if (k < segment.Count && IsName(segment[k]))
            {
                table.Variable = segment[k].Text;
                k++;
            }
            else
            {
                statement.Unsupported.Add("buffer not recognized" + (k < segment.Count ? " at '" + segment[k].Text + "'" : string.Empty));
                return;
            }

            // Clauses in any order: index [hint] X, order [by] ..., group [by] ..., where ...
            while (k < segment.Count)
            {
                var t = segment[k];
                if (t.Is("index"))
                {
                    k++;
                    if (k < segment.Count && segment[k].Is("hint"))
                    {
                        k++;
                    }

                    if (k < segment.Count)
                    {
                        table.IndexHint = segment[k].Text;
                        k++;
                    }
                }
                else if (t.Is("order") || t.Is("group"))
                {
                    var list = t.Is("order") ? table.OrderBy : table.GroupBy;
                    k++;
                    if (k < segment.Count && segment[k].Is("by"))
                    {
                        k++;
                    }

                    while (k < segment.Count && !ClauseKeywords.Any(segment[k].Is))
                    {
                        if (segment[k].Kind == XppTokenKind.Identifier && !segment[k].Is("asc") && !segment[k].Is("desc") &&
                            !(k + 1 < segment.Count && segment[k + 1].Is(".")))
                        {
                            list.Add(segment[k].Text);
                        }

                        k++;
                    }
                }
                else if (t.Is("where"))
                {
                    table.HasWhere = true;
                    var clause = new List<XppToken>();
                    k++;
                    depth = 0;
                    while (k < segment.Count)
                    {
                        if (segment[k].Is("("))
                        {
                            depth++;
                        }
                        else if (segment[k].Is(")"))
                        {
                            depth--;
                        }
                        else if (depth == 0 && (segment[k].Is("order") || segment[k].Is("group") || segment[k].Is("index")) &&
                                 k + 1 < segment.Count && (segment[k + 1].Is("by") || segment[k].Is("index")))
                        {
                            break;
                        }

                        clause.Add(segment[k]);
                        k++;
                    }

                    whereClauses.Add(clause);
                }
                else
                {
                    statement.Unsupported.Add("unexpected '" + t.Text + "' after " + table.Variable);
                    return;
                }
            }
        }

        private static List<string> ParseFieldList(List<XppToken> tokens)
        {
            if (tokens.Count == 0 || (tokens.Count == 1 && tokens[0].Is("*")))
            {
                return null; // all fields
            }

            var fields = new List<string>();
            for (var k = 0; k < tokens.Count; k++)
            {
                var t = tokens[k];
                if (t.Kind != XppTokenKind.Identifier)
                {
                    continue;
                }

                if (Aggregates.Contains(t.Text) && k + 1 < tokens.Count && tokens[k + 1].Is("("))
                {
                    continue; // the field inside the aggregate is added next
                }

                fields.Add(t.Text);
            }

            return fields;
        }

        private static void ParseWhere(List<XppToken> clause, HashSet<string> variables, XppSelectStatement statement)
        {
            foreach (var conjunct in SplitTopLevel(clause, statement))
            {
                ParseConjunct(Unwrap(conjunct), variables, statement);
            }
        }

        /// <summary>Splits at top-level <c>&amp;&amp;</c>; a top-level <c>||</c> makes the clause unsupported.</summary>
        private static List<List<XppToken>> SplitTopLevel(List<XppToken> tokens, XppSelectStatement statement)
        {
            var parts = new List<List<XppToken>>();
            var current = new List<XppToken>();
            var depth = 0;
            foreach (var t in tokens)
            {
                if (t.Is("("))
                {
                    depth++;
                }
                else if (t.Is(")"))
                {
                    depth--;
                }

                if (depth == 0 && t.Is("&&"))
                {
                    parts.Add(current);
                    current = new List<XppToken>();
                    continue;
                }

                if (depth == 0 && t.Is("||"))
                {
                    if (!statement.Unsupported.Contains("|| in where clause"))
                    {
                        statement.Unsupported.Add("|| in where clause");
                    }
                }

                current.Add(t);
            }

            parts.Add(current);
            return parts.Where(p => p.Count > 0).ToList();
        }

        private static List<XppToken> Unwrap(List<XppToken> tokens)
        {
            while (tokens.Count >= 2 && tokens[0].Is("(") && MatchParen(tokens, 0) == tokens.Count - 1)
            {
                tokens = tokens.GetRange(1, tokens.Count - 2);
            }

            return tokens;
        }

        private static List<List<XppToken>> SplitBy(List<XppToken> tokens, string separator)
        {
            var parts = new List<List<XppToken>>();
            var current = new List<XppToken>();
            var depth = 0;
            foreach (var t in tokens)
            {
                if (t.Is("("))
                {
                    depth++;
                }
                else if (t.Is(")"))
                {
                    depth--;
                }

                if (depth == 0 && t.Is(separator))
                {
                    parts.Add(current);
                    current = new List<XppToken>();
                    continue;
                }

                current.Add(t);
            }

            parts.Add(current);
            return parts;
        }

        private static void ParseConjunct(List<XppToken> tokens, HashSet<string> variables, XppSelectStatement statement)
        {
            var disjuncts = SplitBy(tokens, "||");
            if (disjuncts.Count > 1)
            {
                // A parenthesized OR group inside an AND: equality alternatives on one field are an "in"; anything else
                // only filters further, so it is left out of index matching (and said so) instead of guessed.
                var probe = new XppSelectStatement();
                foreach (var part in disjuncts)
                {
                    ParseConjunct(Unwrap(part), variables, probe);
                }

                var fields = probe.Predicates.Select(p => p.Variable + "." + p.Field).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (probe.Unsupported.Count == 0 && probe.Predicates.Count == disjuncts.Count && fields.Count == 1 &&
                    probe.Predicates.All(p => p.Kind == PredicateKind.Equal && p.JoinVariable == null))
                {
                    var first = probe.Predicates[0];
                    statement.Predicates.Add(new XppPredicate { Variable = first.Variable, Field = first.Field, Kind = PredicateKind.In, Operator = "== … ||", ValueText = Compact(tokens) });
                }
                else
                {
                    statement.IgnoredConditions.Add(Compact(tokens));
                }

                return;
            }

            if (tokens.Any(t => t.Is("&&")))
            {
                // A parenthesized AND group.
                var nested = SplitBy(tokens, "&&");
                if (nested.Count > 1)
                {
                    foreach (var part in nested)
                    {
                        ParseConjunct(Unwrap(part), variables, statement);
                    }

                    return;
                }
            }

            // "buffer.Field" or "!buffer.Field": a boolean field compared with true/false.
            var negated = tokens.Count == 4 && tokens[0].Is("!");
            var bare = negated ? tokens.Skip(1).ToList() : tokens;
            if (bare.Count == 3 && IsField(bare, 0, variables))
            {
                statement.Predicates.Add(new XppPredicate { Variable = bare[0].Text, Field = bare[2].Text, Kind = PredicateKind.Equal, Operator = "==", ValueText = negated ? "false" : "true" });
                return;
            }

            // Find the comparison operator at depth 0.
            var depth = 0;
            var op = -1;
            for (var k = 0; k < tokens.Count; k++)
            {
                if (tokens[k].Is("("))
                {
                    depth++;
                }
                else if (tokens[k].Is(")"))
                {
                    depth--;
                }
                else if (depth == 0 && (tokens[k].Is("==") || tokens[k].Is("!=") || tokens[k].Is("<") || tokens[k].Is(">") || tokens[k].Is("<=") ||
                                        tokens[k].Is(">=") || tokens[k].Is("like") || tokens[k].Is("in")))
                {
                    op = k;
                    break;
                }
            }

            if (op < 0)
            {
                statement.Unsupported.Add("condition not understood: " + Compact(tokens));
                return;
            }

            var left = tokens.GetRange(0, op);
            var right = tokens.GetRange(op + 1, tokens.Count - op - 1);
            var leftField = left.Count == 3 && IsField(left, 0, variables);
            var rightField = right.Count == 3 && IsField(right, 0, variables);
            var opText = tokens[op].Text.ToLowerInvariant();

            if (leftField && rightField)
            {
                if (opText == "==")
                {
                    // Join condition: each side is an equality key given the other buffer's row.
                    statement.Predicates.Add(new XppPredicate { Variable = left[0].Text, Field = left[2].Text, Kind = PredicateKind.Equal, Operator = "==", ValueText = Compact(right), JoinVariable = right[0].Text });
                    statement.Predicates.Add(new XppPredicate { Variable = right[0].Text, Field = right[2].Text, Kind = PredicateKind.Equal, Operator = "==", ValueText = Compact(left), JoinVariable = left[0].Text });
                }
                else
                {
                    statement.Predicates.Add(new XppPredicate { Variable = left[0].Text, Field = left[2].Text, Kind = PredicateKind.NotSargable, Operator = opText, ValueText = Compact(right), JoinVariable = right[0].Text });
                }

                return;
            }

            if (!leftField && !rightField)
            {
                statement.Unsupported.Add("condition not on a buffer field: " + Compact(tokens));
                return;
            }

            var field = leftField ? left : right;
            var value = leftField ? right : left;
            if (value.Any(t => t.Kind == XppTokenKind.Identifier && variables.Contains(t.Text) && value.IndexOf(t) + 1 < value.Count && value[value.IndexOf(t) + 1].Is(".")))
            {
                statement.Unsupported.Add("expression mixes buffer fields: " + Compact(tokens));
                return;
            }

            if (!leftField)
            {
                opText = Mirror(opText);
            }

            var kind = PredicateKind.Equal;
            switch (opText)
            {
                case "==": kind = PredicateKind.Equal; break;
                case "in": kind = PredicateKind.In; break;
                case "!=": kind = PredicateKind.NotSargable; break;
                case "like":
                    var literal = value.Count == 1 && value[0].Kind == XppTokenKind.String ? value[0].Text.Trim('@').Trim('"', '\'') : null;
                    kind = literal != null && literal.Length > 0 && literal[0] != '*' && literal[0] != '?' ? PredicateKind.Range : PredicateKind.NotSargable;
                    break;
                default: kind = PredicateKind.Range; break;
            }

            statement.Predicates.Add(new XppPredicate { Variable = field[0].Text, Field = field[2].Text, Kind = kind, Operator = opText, ValueText = Compact(value) });
        }

        private static string Mirror(string op)
        {
            switch (op)
            {
                case "<": return ">";
                case ">": return "<";
                case "<=": return ">=";
                case ">=": return "<=";
                default: return op;
            }
        }

        private static bool IsField(List<XppToken> tokens, int index, HashSet<string> variables) =>
            index + 2 < tokens.Count &&
            tokens[index].Kind == XppTokenKind.Identifier && variables.Contains(tokens[index].Text) &&
            tokens[index + 1].Is(".") && tokens[index + 2].Kind == XppTokenKind.Identifier;

        private static void FindStaticCalls(XppSourceAnalysis result)
        {
            var tokens = result.Tokens;
            for (var i = 0; i + 3 < tokens.Count; i++)
            {
                if (tokens[i].Kind == XppTokenKind.Identifier && tokens[i + 1].Is("::") && tokens[i + 2].Kind == XppTokenKind.Identifier && tokens[i + 3].Is("("))
                {
                    var close = MatchParen(tokens, i + 3);
                    if (close < 0)
                    {
                        continue;
                    }

                    result.StaticCalls.Add(new XppStaticCall
                    {
                        Type = tokens[i].Text,
                        Method = tokens[i + 2].Text,
                        Arguments = Compact(tokens.GetRange(i + 4, close - i - 4)),
                        Line = tokens[i].Line,
                        Offset = tokens[i].Offset,
                        Loop = result.LoopAt(tokens[i].Offset),
                    });
                }
            }
        }

        private static void FindDynamicQueries(XppSourceAnalysis result)
        {
            var tokens = result.Tokens;
            for (var i = 0; i + 1 < tokens.Count; i++)
            {
                var t = tokens[i];
                if (t.Is("new") && (tokens[i + 1].Is("Query") || tokens[i + 1].Is("QueryRun")))
                {
                    result.DynamicQueries.Add((t.Line, "new " + tokens[i + 1].Text + "()"));
                }
                else if (t.Is(".") && (tokens[i + 1].Is("addDataSource") || tokens[i + 1].Is("addRange") || tokens[i + 1].Is("addLink") || tokens[i + 1].Is("addDynalink")))
                {
                    result.DynamicQueries.Add((t.Line, tokens[i + 1].Text + "()"));
                }
            }
        }

        /// <summary>Tokens as compact single-line text (for evidence), at most 240 characters.</summary>
        public static string Compact(IEnumerable<XppToken> tokens)
        {
            var text = new StringBuilder();
            XppToken previous = null;
            foreach (var t in tokens)
            {
                if (previous != null && NeedsSpace(previous, t))
                {
                    text.Append(' ');
                }

                text.Append(t.Text);
                previous = t;
            }

            var s = text.ToString();
            return s.Length > 240 ? s.Substring(0, 239) + "…" : s;
        }

        private static bool NeedsSpace(XppToken a, XppToken b)
        {
            if (a.Is(".") || b.Is(".") || a.Is("::") || b.Is("::") || a.Is("(") || b.Is(")") || b.Is("(") && a.Kind == XppTokenKind.Identifier && !Keywords.Contains(a.Text) || b.Is(",") || b.Is(";") || a.Is("!"))
            {
                return false;
            }

            return true;
        }
    }
}
