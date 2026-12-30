using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xora.Analysis.Trace;

namespace Xora.Visualization
{
    /// <summary>
    /// JSON shapes of the Trace Explorer (consumed by web/trace.js). Masked values never leave Visual Studio: the page
    /// receives <c>masked: true</c> without the text and asks for a value explicitly (<c>traceReveal</c>).
    /// </summary>
    public static class TracePayload
    {
        public static Dictionary<string, object> Index(TraceExplorer explorer, int matched)
        {
            var index = explorer.Index;
            var masker = explorer.Masker;
            return new Dictionary<string, object>
            {
                ["type"] = "traceIndex",
                ["file"] = Path.GetFileName(index.SourceFile ?? string.Empty),
                ["bytes"] = index.SourceBytes,
                ["start"] = index.StartUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                ["spanMs"] = index.Span / 10_000.0,
                ["events"] = index.Events,
                ["calls"] = index.MethodCalls,
                ["sql"] = index.SqlStatements,
                ["binds"] = index.BindCount,
                ["build"] = index.BuildVersion,
                ["elapsedMs"] = index.ElapsedMilliseconds,
                ["warnings"] = index.Warnings,
                ["matched"] = matched,
                ["masking"] = masker.Mode.ToString(),
                ["revealAll"] = masker.RevealAll,
                ["users"] = index.Users.Select(u => new Dictionary<string, object>
                {
                    ["index"] = u.Index,
                    ["label"] = masker.MasksUsers ? u.Alias : u.Id,
                    ["masked"] = masker.MasksUsers,
                    ["sessions"] = u.Sessions.Count,
                    ["calls"] = u.Sessions.Sum(s => index.Sessions[s].Calls),
                }).ToList(),
                ["sessions"] = index.Sessions.Where(s => s.Node > 0).OrderBy(s => s.Node).Select(s => new Dictionary<string, object>
                {
                    ["index"] = s.Index,
                    ["label"] = s.Label,
                    ["user"] = s.UserIndex,
                    ["calls"] = s.Calls,
                }).ToList(),
                ["models"] = index.Models.Where(m => m.Calls > 0).OrderByDescending(m => m.Calls).Select(m => new Dictionary<string, object>
                {
                    ["index"] = m.Index,
                    ["name"] = m.Name,
                    ["calls"] = m.Calls,
                }).ToList(),
            };
        }

        public static Dictionary<string, object> Children(TraceChildPage page, int requestId) => new Dictionary<string, object>
        {
            ["type"] = "traceChildren",
            ["requestId"] = requestId,
            ["parent"] = page.Parent,
            ["group"] = page.Group,
            ["offset"] = page.Offset,
            ["total"] = page.Total,
            ["rows"] = page.Rows.Select(Row).ToList(),
        };

        public static Dictionary<string, object> Row(TraceRow r)
        {
            var row = new Dictionary<string, object>
            {
                ["id"] = r.Id,
                ["k"] = Kind(r.Kind),
                ["dur"] = Math.Round(r.DurationMs, 4),
                ["start"] = Math.Round(r.StartMs, 3),
                ["kids"] = r.Children,
            };
            if (r.Count > 1)
            {
                row["n"] = r.Count;
                row["max"] = Math.Round(r.MaxMs, 4);
            }
            else
            {
                row["excl"] = Math.Round(r.ExclusiveMs, 4);
            }

            Set(row, "owner", r.Owner);
            Set(row, "member", r.Member);
            Set(row, "text", r.Text);
            Set(row, "model", r.Model);
            if (r.NoExit)
            {
                row["noExit"] = true;
            }

            if (r.Binds > 0)
            {
                row["binds"] = r.Binds;
            }

            if (r.Fetches > 0)
            {
                row["fetches"] = r.Fetches;
            }

            if (r.User != null)
            {
                row["user"] = r.User;
                row["userMasked"] = r.UserMasked;
                row["userIndex"] = r.UserIndex;
            }

            if (r.Values.Count > 0)
            {
                row["values"] = r.Values.Select(Value).ToList();
            }

            return row;
        }

        public static Dictionary<string, object> Value(TraceValue v)
        {
            var value = new Dictionary<string, object>
            {
                ["src"] = v.Source,
                ["name"] = v.Name,
                ["node"] = v.Node,
                ["slot"] = v.Slot,
            };
            Set(value, "text", v.Text);
            Set(value, "table", v.Table);
            Set(value, "op", v.Operator);
            Set(value, "sqlType", v.SqlType);
            Set(value, "evidence", v.Evidence);
            Set(value, "paramType", v.ParameterType);
            if (v.Masked)
            {
                value["masked"] = true;
            }

            if (v.System)
            {
                value["system"] = true;
            }

            if (v.Length > 0)
            {
                value["length"] = v.Length;
            }

            return value;
        }

        public static Dictionary<string, object> Detail(TraceNodeDetail d, TraceExplorer explorer, int requestId)
        {
            var payload = new Dictionary<string, object>
            {
                ["type"] = "traceDetail",
                ["requestId"] = requestId,
                ["row"] = Row(d.Row),
                ["fullText"] = d.FullText,
                ["sourceFile"] = d.SourceFile,
                ["sourceLine"] = d.SourceLine,
                ["methodPath"] = d.MethodPath,
                ["sourceNote"] = d.SourceNote,
                ["thread"] = d.Thread,
                ["session"] = d.Session,
                ["request"] = d.Request,
                ["prepareMs"] = d.PrepareMs,
                ["fetchMs"] = d.FetchMs,
                ["modelDb"] = d.ModelDatabase,
                ["captured"] = d.Captured.Select(Value).ToList(),
                ["inferred"] = d.Inferred.Select(Value).ToList(),
                ["inferenceNote"] = d.InferenceNote,
                ["path"] = d.Path.Select(p => new Dictionary<string, object> { ["id"] = p.Node, ["label"] = p.Label }).ToList(),
            };
            if (d.Totals != null)
            {
                payload["totals"] = new Dictionary<string, object>
                {
                    ["count"] = d.Totals.Count,
                    ["totalMs"] = d.Totals.Total / 10_000.0,
                    ["exclusiveMs"] = d.Totals.Exclusive / 10_000.0,
                    ["maxMs"] = d.Totals.Max / 10_000.0,
                };
            }

            return payload;
        }

        public static Dictionary<string, object> Code(TraceCodeView v, int requestId)
        {
            Dictionary<string, object> Annotation(TraceCodeAnnotation a)
            {
                var d = new Dictionary<string, object>
                {
                    ["line"] = a.Line,
                    ["start"] = a.StartLine,
                    ["kind"] = a.Kind,
                    ["label"] = a.Label,
                    ["count"] = a.Count,
                    ["totalMs"] = Math.Round(a.TotalMs, 4),
                    ["maxMs"] = Math.Round(a.MaxMs, 4),
                    ["node"] = a.FirstNode,
                };
                Set(d, "table", a.Table);
                if (a.Fetches > 0)
                {
                    d["fetches"] = a.Fetches;
                }

                if (a.Values.Count > 0)
                {
                    d["values"] = a.Values.Select(Value).ToList();
                }

                if (a.OtherValueSets > 0)
                {
                    d["otherValues"] = a.OtherValueSets;
                }

                return d;
            }

            return new Dictionary<string, object>
            {
                ["type"] = "traceCode",
                ["requestId"] = requestId,
                ["node"] = v.Node,
                ["available"] = v.Available,
                ["reason"] = v.Reason,
                ["path"] = v.Path,
                ["model"] = v.Model,
                ["note"] = v.Note,
                ["lines"] = v.Lines,
                ["params"] = v.Parameters.Select(p => new Dictionary<string, object>
                {
                    ["line"] = p.Line,
                    ["name"] = p.Name,
                    ["type"] = p.Type,
                    ["value"] = p.Value == null ? null : Value(p.Value),
                }).ToList(),
                ["annotations"] = v.Annotations.Select(Annotation).ToList(),
                ["unplaced"] = v.Unplaced.Take(200).Select(Annotation).ToList(),
                ["unplacedTotal"] = v.Unplaced.Count,
            };
        }

        public static Dictionary<string, object> Search(TraceSearchResult result, TraceExplorer explorer, int requestId) => new Dictionary<string, object>
        {
            ["type"] = "traceSearch",
            ["requestId"] = requestId,
            ["query"] = result.Query,
            ["total"] = result.Total,
            ["truncated"] = result.Truncated,
            ["matches"] = result.Matches.Select(m => new Dictionary<string, object>
            {
                ["id"] = m.Node,
                ["matched"] = m.Matched,
                ["label"] = explorer.Label(m.Node),
            }).ToList(),
        };

        public static Dictionary<string, object> Locate(int node, List<TraceLocateStep> steps) => new Dictionary<string, object>
        {
            ["type"] = "traceLocate",
            ["node"] = node,
            ["hidden"] = steps == null,
            ["steps"] = (steps ?? new List<TraceLocateStep>()).Select(s => new Dictionary<string, object>
            {
                ["parent"] = s.Parent,
                ["item"] = s.Item,
                ["group"] = s.Group,
                ["member"] = s.Member,
                ["node"] = s.Node,
            }).ToList(),
        };

        private static string Kind(TraceNodeKind kind)
        {
            switch (kind)
            {
                case TraceNodeKind.Session: return "s";
                case TraceNodeKind.Request: return "r";
                case TraceNodeKind.Sql: return "q";
                default: return "m";
            }
        }

        private static void Set(Dictionary<string, object> target, string key, object value)
        {
            if (value != null)
            {
                target[key] = value;
            }
        }
    }
}
