using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using pyRevitLabs.Json.Linq;

namespace PyRevitLabs.PyRevit.Runtime.Agent {
    internal sealed class ChangeParamValue {
        public string Name { get; set; }
        public string Value { get; set; }
        public bool IsReadOnly { get; set; }
    }

    internal sealed class ChangeElementSnapshot {
        public long Id { get; set; }
        public string Level { get; set; }
        public double[] LocationFt { get; set; }
        public Dictionary<string, ChangeParamValue> Params { get; } =
            new Dictionary<string, ChangeParamValue>(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed class ChangeParameterDelta {
        public string Name { get; set; }
        public string Before { get; set; }
        public string After { get; set; }

        public JObject ToJson() => new JObject {
            ["name"] = Name ?? "",
            ["before"] = Before ?? "",
            ["after"] = After ?? "",
        };
    }

    /// <summary>
    /// Deterministically computes user-facing before/after parameter deltas for dry-run modified
    /// elements, filters Revit regeneration noise, and ranks directly edited elements first.
    /// </summary>
    internal static class AgentChangeDeltaPlan {
        public const int DefaultMaxDeltas = 3;
        private const double MinMoveDistanceFt = 0.05;

        private static readonly HashSet<string> NoiseParams = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "Area", "Volume", "Edited by", "Workset", "Design Option",
            "Category", "Family", "Family and Type", "Type Id", "Enable Analytical Model",
            "Export to IFC", "Export to IFC As", "IFC Predefined Type",
        };

        private static readonly Dictionary<string, int> PriorityOrder = BuildPriorityOrder();

        private static Dictionary<string, int> BuildPriorityOrder() {
            var ordered = new[] {
                "Mark", "Type", "Level", "Base Constraint", "Fire Rating",
                "Comments", "Keynote", "Phase Created", "Phase Demolished",
                "Number", "Name", "Sheet Number", "Sheet Name", "Text",
                "Length", "Width", "Height", "Unconnected Height",
                "Sill Height", "Head Height", "Base Offset", "Top Offset",
                "Offset from Host", "Elevation from Level",
            };
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < ordered.Length; i++)
                map[ordered[i]] = i;
            return map;
        }

        public static List<ChangeParameterDelta> ComputeDeltas(
            ChangeElementSnapshot before,
            ChangeElementSnapshot after,
            int maxDeltas = DefaultMaxDeltas) {
            if (before == null || after == null || maxDeltas <= 0)
                return new List<ChangeParameterDelta>();

            var editable = new List<ChangeParameterDelta>();
            var readOnly = new List<ChangeParameterDelta>();
            CollectChangedParams(before, after, editable, readOnly);

            var chosen = SortByPriority(editable).Take(maxDeltas).ToList();
            var moved = FormatLocationMove(before.LocationFt, after.LocationFt);
            if (moved != null && chosen.Count < maxDeltas)
                chosen.Add(new ChangeParameterDelta { Name = "Location", Before = "", After = moved });
            if (chosen.Count == 0)
                chosen.AddRange(SortByPriority(readOnly).Take(maxDeltas));
            return chosen;
        }

        public static void ApplyLevels(JObject changes, IDictionary<long, string> levels) {
            if (changes == null || levels == null || levels.Count == 0)
                return;
            AttachLevelsToArray(changes["added"] as JArray, levels);
            AttachLevelsToArray(changes["modified"] as JArray, levels);
        }

        public static void ApplyDeltas(
            JObject changes,
            IDictionary<long, List<ChangeParameterDelta>> deltasById) {
            var modified = changes?["modified"] as JArray;
            if (modified == null || deltasById == null || deltasById.Count == 0)
                return;

            var withDeltas = new List<JToken>();
            var withoutDeltas = new List<JToken>();
            foreach (var token in modified) {
                var obj = token as JObject;
                var id = obj?["id"]?.Value<long>() ?? 0;
                if (obj != null && deltasById.TryGetValue(id, out var deltas) && deltas != null && deltas.Count > 0) {
                    obj["deltas"] = new JArray(deltas.Select(d => d.ToJson()));
                    withDeltas.Add(obj);
                }
                else {
                    withoutDeltas.Add(token);
                }
            }
            if (withDeltas.Count == 0)
                return;
            var reordered = new JArray();
            foreach (var item in withDeltas)
                reordered.Add(item);
            foreach (var item in withoutDeltas)
                reordered.Add(item);
            changes["modified"] = reordered;
        }

        private static void CollectChangedParams(
            ChangeElementSnapshot before,
            ChangeElementSnapshot after,
            List<ChangeParameterDelta> editable,
            List<ChangeParameterDelta> readOnly) {
            var keys = new HashSet<string>(before.Params.Keys, StringComparer.OrdinalIgnoreCase);
            keys.UnionWith(after.Params.Keys);
            foreach (var key in keys) {
                if (NoiseParams.Contains(key))
                    continue;
                before.Params.TryGetValue(key, out var b);
                after.Params.TryGetValue(key, out var a);
                var bVal = NormalizeValue(b?.Value);
                var aVal = NormalizeValue(a?.Value);
                if (string.Equals(bVal, aVal, StringComparison.Ordinal))
                    continue;
                var delta = new ChangeParameterDelta { Name = a?.Name ?? b?.Name ?? key, Before = bVal, After = aVal };
                if ((a?.IsReadOnly ?? false) && (b?.IsReadOnly ?? false))
                    readOnly.Add(delta);
                else
                    editable.Add(delta);
            }
        }

        private static IEnumerable<ChangeParameterDelta> SortByPriority(List<ChangeParameterDelta> deltas) {
            return deltas
                .OrderBy(d => PriorityOrder.TryGetValue(d.Name, out var rank) ? rank : int.MaxValue)
                .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase);
        }

        private static string FormatLocationMove(double[] beforeFt, double[] afterFt) {
            if (beforeFt == null || afterFt == null || beforeFt.Length < 3 || afterFt.Length < 3)
                return null;
            var dx = afterFt[0] - beforeFt[0];
            var dy = afterFt[1] - beforeFt[1];
            var dz = afterFt[2] - beforeFt[2];
            var dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (dist < MinMoveDistanceFt)
                return null;
            return string.Format(CultureInfo.InvariantCulture, "Moved {0:0.#} ft", dist);
        }

        private static string NormalizeValue(string raw) {
            if (string.IsNullOrWhiteSpace(raw))
                return "—";
            return raw.Trim();
        }

        private static void AttachLevelsToArray(JArray items, IDictionary<long, string> levels) {
            if (items == null)
                return;
            foreach (var token in items) {
                var obj = token as JObject;
                var id = obj?["id"]?.Value<long>() ?? 0;
                if (obj != null && levels.TryGetValue(id, out var level) && !string.IsNullOrWhiteSpace(level))
                    obj["level"] = level;
            }
        }
    }
}
