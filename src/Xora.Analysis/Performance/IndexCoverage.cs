using System;
using System.Collections.Generic;
using System.Linq;
using Xora.Metadata;

namespace Xora.Analysis.Performance
{
    public enum CoverageStatus
    {
        /// <summary>A declared index starts with a constrained field: the lookup can seek.</summary>
        Covered,

        /// <summary>Indexes contain predicate fields, but none starts with one: the closest index's leading key is not constrained.</summary>
        LeadingKeyGap,

        /// <summary>No declared index contains any predicate field.</summary>
        NoIndex,

        /// <summary>No predicate that can narrow a seek (no where clause, only != or leading-wildcard like).</summary>
        NoSeekablePredicate,
    }

    public sealed class IndexMatch
    {
        public TableIndexInfo Index { get; set; }

        /// <summary>Leading index fields usable for the seek (equality/in, then at most one range).</summary>
        public int LeadingFields { get; set; }

        /// <summary>Predicate fields the index contains at any position.</summary>
        public int Overlap { get; set; }
    }

    public sealed class CoverageResult
    {
        public CoverageStatus Status { get; set; }

        /// <summary>The covering index with the longest usable prefix (Covered), or null.</summary>
        public IndexMatch Best { get; set; }

        /// <summary>Indexes ordered by how many predicate fields they contain (most first), at most three.</summary>
        public List<IndexMatch> Closest { get; } = new List<IndexMatch>();

        /// <summary>Equality/in predicate fields, in predicate order.</summary>
        public List<string> EqualityFields { get; } = new List<string>();

        /// <summary>Range predicate fields, in predicate order.</summary>
        public List<string> RangeFields { get; } = new List<string>();

        /// <summary>Equality fields first, then one range field: the key order the lookup itself justifies.</summary>
        public List<string> CandidateKey { get; } = new List<string>();
    }

    /// <summary>
    /// Compares a lookup's predicates with the ordered keys of the declared indexes. An index helps a seek only from its
    /// first field on: equality (or <c>in</c>) predicates extend the usable prefix, a range predicate ends it. This is
    /// declared-index coverage; whether the index exists physically and whether the optimizer uses it is not known here.
    /// </summary>
    public static class IndexCoverage
    {
        public static CoverageResult Evaluate(TableInfo table, IEnumerable<XppPredicate> predicates)
        {
            var result = new CoverageResult();
            var kinds = new Dictionary<string, PredicateKind>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in predicates)
            {
                if (p.Kind == PredicateKind.NotSargable)
                {
                    continue;
                }

                if (!kinds.TryGetValue(p.Field, out var existing) || Rank(p.Kind) < Rank(existing))
                {
                    kinds[p.Field] = p.Kind;
                }

                if ((p.Kind == PredicateKind.Equal || p.Kind == PredicateKind.In) && !result.EqualityFields.Contains(p.Field, StringComparer.OrdinalIgnoreCase))
                {
                    result.EqualityFields.Add(p.Field);
                }
            }

            foreach (var pair in kinds.Where(k => k.Value == PredicateKind.Range))
            {
                result.RangeFields.Add(pair.Key);
            }

            if (kinds.Count == 0)
            {
                result.Status = CoverageStatus.NoSeekablePredicate;
                return result;
            }

            result.CandidateKey.AddRange(result.EqualityFields);
            if (result.RangeFields.Count > 0)
            {
                result.CandidateKey.Add(result.RangeFields[0]);
            }

            var matches = new List<IndexMatch>();
            foreach (var index in table.Indexes.Where(i => i.Enabled && i.Fields.Count > 0))
            {
                var leading = 0;
                foreach (var field in index.Fields)
                {
                    if (!kinds.TryGetValue(field, out var kind))
                    {
                        break;
                    }

                    leading++;
                    if (kind == PredicateKind.Range)
                    {
                        break;
                    }
                }

                matches.Add(new IndexMatch { Index = index, LeadingFields = leading, Overlap = index.Fields.Count(kinds.ContainsKey) });
            }

            result.Best = matches.Where(m => m.LeadingFields > 0)
                .OrderByDescending(m => m.LeadingFields)
                .ThenBy(m => m.Index.IsImplicit ? 1 : 0)
                .ThenBy(m => m.Index.Fields.Count)
                .FirstOrDefault();
            result.Closest.AddRange(matches.Where(m => !m.Index.IsImplicit || m.Overlap > 0)
                .OrderByDescending(m => m.LeadingFields)
                .ThenByDescending(m => m.Overlap)
                .ThenBy(m => m.Index.Extension == null ? 0 : 1)
                .ThenBy(m => m.Index.Name, StringComparer.OrdinalIgnoreCase)
                .Take(3));

            if (result.Best != null)
            {
                result.Status = CoverageStatus.Covered;
            }
            else
            {
                result.Status = matches.Any(m => m.Overlap > 0) ? CoverageStatus.LeadingKeyGap : CoverageStatus.NoIndex;
            }

            return result;
        }

        private static int Rank(PredicateKind kind) => kind == PredicateKind.Equal ? 0 : kind == PredicateKind.In ? 1 : 2;
    }
}
