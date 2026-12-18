using System;
using System.Collections.Generic;
using System.Linq;

using Autodesk.Revit.DB;

using pyRevitLabs.Json.Linq;

namespace PyRevitLabs.PyRevit.Runtime.Agent {
    internal sealed class AfterChangeSnapshot {
        public Dictionary<long, string> Levels { get; } = new Dictionary<long, string>();
        public Dictionary<long, ChangeElementSnapshot> Modified { get; } =
            new Dictionary<long, ChangeElementSnapshot>();
    }

    /// <summary>
    /// Read-only Revit adapter that snapshots sampled element levels and parameter values right
    /// before dry-run rollback, then reads the rolled-back Before state to attach deterministic
    /// before/after deltas onto <c>changes</c>.
    /// </summary>
    internal static class AgentChangeDeltaCapture {
        private static readonly BuiltInParameter[] LevelParams = {
            BuiltInParameter.WALL_BASE_CONSTRAINT,
            BuiltInParameter.FAMILY_LEVEL_PARAM,
            BuiltInParameter.SCHEDULE_LEVEL_PARAM,
            BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM,
            BuiltInParameter.RBS_START_LEVEL_PARAM,
        };

        public static AfterChangeSnapshot SnapshotAfter(
            Document doc,
            IEnumerable<ElementId> addedIds,
            IEnumerable<ElementId> modifiedIds,
            int maxSamples) {
            var snapshot = new AfterChangeSnapshot();
            if (doc == null || !doc.IsValidObject)
                return snapshot;

            foreach (var id in addedIds.Take(maxSamples))
                RecordLevel(doc, id, snapshot.Levels);

            foreach (var id in modifiedIds.Take(maxSamples)) {
                var snap = ReadElement(doc, id);
                if (snap == null)
                    continue;
                if (!string.IsNullOrWhiteSpace(snap.Level))
                    snapshot.Levels[snap.Id] = snap.Level;
                snapshot.Modified[snap.Id] = snap;
            }
            return snapshot;
        }

        public static void CompleteBeforeAndAttach(
            Document doc,
            JObject changes,
            AfterChangeSnapshot after) {
            if (doc == null || !doc.IsValidObject || changes == null || after == null || after.Modified.Count == 0)
                return;

            var deltasById = new Dictionary<long, List<ChangeParameterDelta>>();
            foreach (var entry in after.Modified) {
                var before = ReadElement(doc, AgentIds.FromValue(entry.Key));
                if (before == null)
                    continue;
                var deltas = AgentChangeDeltaPlan.ComputeDeltas(before, entry.Value);
                if (deltas.Count > 0)
                    deltasById[entry.Key] = deltas;
            }
            AgentChangeDeltaPlan.ApplyDeltas(changes, deltasById);
        }

        private static void RecordLevel(Document doc, ElementId id, Dictionary<long, string> levels) {
            try {
                var el = doc.GetElement(id);
                var name = ResolveLevelName(doc, el);
                if (!string.IsNullOrWhiteSpace(name))
                    levels[AgentIds.ToValue(id)] = name;
            }
            catch (Exception) {
            }
        }

        private static ChangeElementSnapshot ReadElement(Document doc, ElementId id) {
            try {
                var element = doc.GetElement(id);
                if (element == null)
                    return null;
                var snap = new ChangeElementSnapshot {
                    Id = AgentIds.ToValue(id),
                    Level = ResolveLevelName(doc, element),
                    LocationFt = ReadLocationFt(element.Location),
                };
                ReadParameters(element, snap.Params);
                return snap;
            }
            catch (Exception) {
                return null;
            }
        }

        private static void ReadParameters(Element element, Dictionary<string, ChangeParamValue> target) {
            foreach (Parameter param in element.Parameters) {
                try {
                    var name = param?.Definition?.Name;
                    if (string.IsNullOrWhiteSpace(name) || target.ContainsKey(name))
                        continue;
                    var value = ReadDisplayValue(param);
                    target[name] = new ChangeParamValue {
                        Name = name,
                        Value = value,
                        IsReadOnly = param.IsReadOnly,
                    };
                }
                catch (Exception) {
                }
            }
        }

        private static string ReadDisplayValue(Parameter param) {
            if (!param.HasValue)
                return "";
            var display = param.AsValueString();
            if (!string.IsNullOrWhiteSpace(display))
                return display;
            return param.StorageType == StorageType.String ? (param.AsString() ?? "") : "";
        }

        private static double[] ReadLocationFt(Location location) {
            if (location is LocationPoint lp && lp.Point != null)
                return new[] { lp.Point.X, lp.Point.Y, lp.Point.Z };
            if (location is LocationCurve lc && lc.Curve != null) {
                var mid = lc.Curve.Evaluate(0.5, true);
                return new[] { mid.X, mid.Y, mid.Z };
            }
            return null;
        }

        private static string ResolveLevelName(Document doc, Element element) {
            if (element == null)
                return null;
            var direct = NameOfLevel(doc, element.LevelId);
            if (!string.IsNullOrWhiteSpace(direct))
                return direct;
            foreach (var bip in LevelParams) {
                var p = element.get_Parameter(bip);
                if (p != null && p.StorageType == StorageType.ElementId && p.HasValue) {
                    var name = NameOfLevel(doc, p.AsElementId());
                    if (!string.IsNullOrWhiteSpace(name))
                        return name;
                }
            }
            return null;
        }

        private static string NameOfLevel(Document doc, ElementId levelId) {
            if (levelId == null || levelId == ElementId.InvalidElementId)
                return null;
            return doc.GetElement(levelId)?.Name;
        }
    }
}
