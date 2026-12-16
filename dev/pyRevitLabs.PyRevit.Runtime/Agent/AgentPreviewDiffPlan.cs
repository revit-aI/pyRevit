using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using pyRevitLabs.Json.Linq;

namespace PyRevitLabs.PyRevit.Runtime.Agent {
    internal sealed class PreviewDiffRect {
        public double X { get; set; }
        public double Y { get; set; }
        public double W { get; set; }
        public double H { get; set; }

        public bool IsValid => W > 0 && H > 0 && X >= 0 && Y >= 0 && X + W <= 1.0001 && Y + H <= 1.0001;

        public JObject ToJson() => new JObject {
            ["x"] = Math.Round(X, 5),
            ["y"] = Math.Round(Y, 5),
            ["w"] = Math.Round(W, 5),
            ["h"] = Math.Round(H, 5),
        };
    }

    internal sealed class PreviewDiffChange {
        public long ElementId { get; set; }
        public string Operation { get; set; }
        public string Category { get; set; }
        public string Label { get; set; }
        public PreviewDiffRect BeforeRect { get; set; }
        public PreviewDiffRect AfterRect { get; set; }

        public JObject ToJson() {
            var obj = new JObject {
                ["elementId"] = ElementId,
                ["operation"] = Operation ?? "modified",
                ["category"] = Category ?? "",
                ["label"] = Label ?? "",
            };
            if (BeforeRect != null && BeforeRect.IsValid)
                obj["beforeRect"] = BeforeRect.ToJson();
            if (AfterRect != null && AfterRect.IsValid)
                obj["afterRect"] = AfterRect.ToJson();
            return obj;
        }
    }

    internal sealed class PreviewDiffFrame {
        public string PaperKind { get; set; }
        public bool Landscape { get; set; }
        public int ZoomPercent { get; set; }
        public bool HasCrop { get; set; }
        public double CropMinX { get; set; }
        public double CropMinY { get; set; }
        public double CropMaxX { get; set; }
        public double CropMaxY { get; set; }
        public bool HasWorldBounds { get; set; }
        public double WorldMinX { get; set; }
        public double WorldMinY { get; set; }
        public double WorldMaxX { get; set; }
        public double WorldMaxY { get; set; }
        public int Scale { get; set; }
        public double FrameLeft { get; set; }
        public double FrameBottom { get; set; }
        public double FrameWidth { get; set; }
        public double FrameHeight { get; set; }
    }

    internal sealed class PreviewDiffTarget {
        public string Key { get; set; }
        public long? ViewId { get; set; }
        public string ViewSelector { get; set; }
        public string Label { get; set; }
        public string Kind { get; set; }
        public string Reason { get; set; }
        public PreviewDiffFrame Frame { get; set; }
        public string BeforePdf { get; set; }
        public string AfterPdf { get; set; }
        public List<PreviewDiffChange> Changes { get; } = new List<PreviewDiffChange>();
    }

    internal sealed class PreRunViewMeta {
        public long ViewId { get; set; }
        public string Name { get; set; }
        public string SheetNumber { get; set; }
        public string Kind { get; set; }
        public bool Printable { get; set; }
        public bool IsSheet { get; set; }
        public bool IsSchedule { get; set; }
        public bool IsFloorPlan { get; set; }
        public long? LevelId { get; set; }
        public bool CropActive { get; set; }
        public bool CropSplit { get; set; }
        public int Scale { get; set; }
        public double CropMinX { get; set; }
        public double CropMinY { get; set; }
        public double CropMaxX { get; set; }
        public double CropMaxY { get; set; }
        public bool HasWorldBounds { get; set; }
        public double WorldMinX { get; set; }
        public double WorldMinY { get; set; }
        public double WorldMaxX { get; set; }
        public double WorldMaxY { get; set; }
    }

    internal sealed class PreRunViewIndex {
        public Dictionary<long, List<long>> ViewToSheets { get; } = new Dictionary<long, List<long>>();
        public Dictionary<long, long> ElementToOwnerView { get; } = new Dictionary<long, long>();
        public Dictionary<long, long> ElementToLevel { get; } = new Dictionary<long, long>();
        public Dictionary<long, PreRunViewMeta> Views { get; } = new Dictionary<long, PreRunViewMeta>();

        public void AddSheetHost(long viewId, long sheetId) {
            if (!ViewToSheets.TryGetValue(viewId, out var list)) {
                list = new List<long>();
                ViewToSheets[viewId] = list;
            }
            if (!list.Contains(sheetId))
                list.Add(sheetId);
        }
    }

    internal sealed class DiffRankInput {
        public string ExplicitViewSelector { get; set; }
        public long? ExplicitViewId { get; set; }
        public long? ActiveViewId { get; set; }
        public bool ActiveViewPrintable { get; set; }
        public IReadOnlyList<PreviewElementInfo> AfterChanged { get; set; }
        public IReadOnlyList<long> DeletedIds { get; set; }
        public PreRunViewIndex PreIndex { get; set; }
        public Dictionary<long, PreRunViewMeta> AfterViews { get; set; }
        public Dictionary<long, List<long>> AfterViewToSheets { get; set; }
        public int MaxViews { get; set; }
    }

    /// <summary>
    /// Pure deterministic planning, framing math, normalized projection, and sidecar serialization
    /// for paired Before/After vector PDF diff previews.
    /// </summary>
    internal static class AgentPreviewDiffPlanner {
        public const int MaxChangesPerView = 200;
        public const int SidecarVersion = 1;

        public static List<PreviewDiffTarget> RankTargets(DiffRankInput input) {
            var max = Math.Max(1, Math.Min(AgentPreviewCaptureOptions.MaxAllowedViews, input.MaxViews));
            if (HasUnresolvedExplicitSelector(input))
                return new List<PreviewDiffTarget>();
            var hits = CollectViewHits(input);
            var ordered = new List<PreviewDiffTarget>();
            var addedIds = new HashSet<long>();

            if (input.ExplicitViewId.HasValue)
                TryAddTarget(ordered, addedIds, input.ExplicitViewId.Value, "Requested view", input);
            AddRankedSheets(ordered, addedIds, hits, input, max);
            AddRankedViews(ordered, addedIds, hits, input, max);
            if (ordered.Count == 0 && !HasModel3DChanges(input) && input.ActiveViewId.HasValue && input.ActiveViewPrintable)
                TryAddTarget(ordered, addedIds, input.ActiveViewId.Value, "Active view", input);
            if (ordered.Count > max)
                ordered.RemoveRange(max, ordered.Count - max);
            return ordered;
        }

        private static bool HasUnresolvedExplicitSelector(DiffRankInput input) =>
            !string.IsNullOrEmpty(input.ExplicitViewSelector) && !input.ExplicitViewId.HasValue;

        private static bool HasModel3DChanges(DiffRankInput input) =>
            input.AfterChanged != null && input.AfterChanged.Any(el => el.IsModel3D);

        private static Dictionary<long, int> CollectViewHits(DiffRankInput input) {
            var hits = new Dictionary<long, int>();
            if (input.AfterChanged != null) {
                foreach (var el in input.AfterChanged)
                    RecordElementHits(hits, el, input);
            }
            if (input.DeletedIds != null && input.PreIndex != null) {
                foreach (var id in input.DeletedIds)
                    RecordDeletedHit(hits, id, input);
            }
            return hits;
        }

        private static void RecordElementHits(Dictionary<long, int> hits, PreviewElementInfo el, DiffRankInput input) {
            if (el.IsSheet) Increment(hits, el.Id, 10);
            else if (el.IsPrintableView) Increment(hits, el.Id, 5);
            if (el.PrintableOwnerViewId.HasValue) {
                Increment(hits, el.PrintableOwnerViewId.Value, 1);
                return;
            }
            if (el.IsModel3D && el.LevelId.HasValue)
                ScoreMatchingPlans(hits, el.LevelId.Value, el.CenterX, el.CenterY, el.IsAdded ? 3 : 1, input);
        }

        private static void RecordDeletedHit(Dictionary<long, int> hits, long id, DiffRankInput input) {
            if (input.PreIndex.ElementToOwnerView.TryGetValue(id, out var owner))
                Increment(hits, owner, 1);
            else if (input.PreIndex.Views.ContainsKey(id))
                Increment(hits, id, 5);
            else if (input.PreIndex.ElementToLevel.TryGetValue(id, out var levelId))
                ScoreMatchingPlans(hits, levelId, null, null, 3, input);
        }

        private static void ScoreMatchingPlans(
            Dictionary<long, int> hits, long levelId, double? cx, double? cy, int baseWeight, DiffRankInput input) {
            var views = input.AfterViews ?? input.PreIndex?.Views;
            if (views == null) return;
            foreach (var meta in views.Values) {
                if (!meta.Printable || meta.IsSheet || meta.IsSchedule || meta.LevelId != levelId)
                    continue;
                if (!ContainsPointInCrop(meta, cx, cy))
                    continue;
                Increment(hits, meta.ViewId, baseWeight * (meta.IsFloorPlan ? 2 : 1));
            }
        }

        private static bool ContainsPointInCrop(PreRunViewMeta meta, double? cx, double? cy) {
            if (!meta.CropActive || meta.CropSplit || !meta.HasWorldBounds || !cx.HasValue || !cy.HasValue)
                return true;
            return cx.Value >= meta.WorldMinX && cx.Value <= meta.WorldMaxX
                && cy.Value >= meta.WorldMinY && cy.Value <= meta.WorldMaxY;
        }

        private static void AddRankedSheets(
            List<PreviewDiffTarget> ordered, HashSet<long> addedIds, Dictionary<long, int> hits, DiffRankInput input, int max) {
            var sheetScores = new Dictionary<long, int>();
            foreach (var kv in hits) {
                var meta = LookupView(kv.Key, input);
                if (meta != null && meta.IsSheet)
                    Increment(sheetScores, kv.Key, kv.Value);
                foreach (var sheetId in SheetsHosting(kv.Key, input))
                    Increment(sheetScores, sheetId, kv.Value);
            }
            foreach (var kv in sheetScores.OrderByDescending(k => k.Value).ThenBy(k => SortKey(k.Key, input))) {
                if (ordered.Count >= max) break;
                TryAddTarget(ordered, addedIds, kv.Key, $"{kv.Value} change(s)", input);
            }
        }

        private static void AddRankedViews(
            List<PreviewDiffTarget> ordered, HashSet<long> addedIds, Dictionary<long, int> hits, DiffRankInput input, int max) {
            var hostedOnSelected = new HashSet<long>();
            foreach (var kv in hits) {
                if (SheetsHosting(kv.Key, input).Any(s => addedIds.Contains(s)))
                    hostedOnSelected.Add(kv.Key);
            }
            foreach (var kv in hits.OrderByDescending(k => k.Value).ThenBy(k => SortKey(k.Key, input))) {
                if (ordered.Count >= max) break;
                if (hostedOnSelected.Contains(kv.Key) && ordered.Count > 0) continue;
                TryAddTarget(ordered, addedIds, kv.Key, $"{kv.Value} change(s)", input);
            }
        }

        private static void TryAddTarget(
            List<PreviewDiffTarget> ordered, HashSet<long> addedIds, long viewId, string reason, DiffRankInput input) {
            if (!addedIds.Add(viewId)) return;
            var meta = LookupView(viewId, input);
            if (meta == null || !meta.Printable) return;
            ordered.Add(new PreviewDiffTarget {
                Key = $"v-{viewId}",
                ViewId = viewId,
                ViewSelector = viewId.ToString(),
                Label = FormatLabel(meta),
                Kind = meta.Kind ?? "view",
                Reason = reason,
            });
        }

        private static PreRunViewMeta LookupView(long viewId, DiffRankInput input) {
            if (input.AfterViews != null && input.AfterViews.TryGetValue(viewId, out var after))
                return after;
            if (input.PreIndex != null && input.PreIndex.Views.TryGetValue(viewId, out var pre))
                return pre;
            return null;
        }

        private static IEnumerable<long> SheetsHosting(long viewId, DiffRankInput input) {
            var seen = new HashSet<long>();
            if (input.AfterViewToSheets != null && input.AfterViewToSheets.TryGetValue(viewId, out var afterList))
                foreach (var s in afterList) if (seen.Add(s)) yield return s;
            if (input.PreIndex != null && input.PreIndex.ViewToSheets.TryGetValue(viewId, out var preList))
                foreach (var s in preList) if (seen.Add(s)) yield return s;
        }

        private static string FormatLabel(PreRunViewMeta meta) {
            if (meta.IsSheet && !string.IsNullOrEmpty(meta.SheetNumber))
                return string.IsNullOrEmpty(meta.Name) ? meta.SheetNumber : $"{meta.SheetNumber} · {meta.Name}";
            return string.IsNullOrEmpty(meta.Name) ? $"View {meta.ViewId}" : meta.Name;
        }

        private static string SortKey(long viewId, DiffRankInput input) => FormatLabel(LookupView(viewId, input) ?? new PreRunViewMeta { ViewId = viewId });

        private static void Increment(Dictionary<long, int> map, long key, int delta) {
            map.TryGetValue(key, out var cur);
            map[key] = cur + delta;
        }
    }

    internal static class AgentPreviewDiffMath {
        private const double ArchDLongIn = 36.0;
        private const double ArchDShortIn = 24.0;
        private const double MarginIn = 1.0;

        /// <summary>
        /// Computes deterministic ARCH_D landscape/portrait orientation, integer ZoomPercentage (5..100),
        /// and paper-space frame bounds (in feet) so Before and After exports align identically.
        /// </summary>
        public static PreviewDiffFrame ComputeStandaloneFrame(
            double cropMinX, double cropMinY, double cropMaxX, double cropMaxY, int scale, bool hasCrop) {
            var safeScale = Math.Max(1, scale);
            var wFt = Math.Max(0.01, cropMaxX - cropMinX);
            var hFt = Math.Max(0.01, cropMaxY - cropMinY);
            var landscape = wFt >= hFt;
            var paperWIn = landscape ? ArchDLongIn : ArchDShortIn;
            var paperHIn = landscape ? ArchDShortIn : ArchDLongIn;
            var viewWIn = (wFt * 12.0) / safeScale;
            var viewHIn = (hFt * 12.0) / safeScale;
            var rawPct = Math.Min((paperWIn - MarginIn * 2) / Math.Max(0.01, viewWIn), (paperHIn - MarginIn * 2) / Math.Max(0.01, viewHIn)) * 100.0;
            var zoomPct = Math.Max(5, Math.Min(100, (int)Math.Floor(rawPct)));
            var zoomFactor = zoomPct / 100.0;
            var printedWFt = (paperWIn / 12.0) / zoomFactor;
            var printedHFt = (paperHIn / 12.0) / zoomFactor;
            var centerX = (cropMinX + cropMaxX) * 0.5 / safeScale;
            var centerY = (cropMinY + cropMaxY) * 0.5 / safeScale;
            return new PreviewDiffFrame {
                PaperKind = "arch_d",
                Landscape = landscape,
                ZoomPercent = zoomPct,
                HasCrop = hasCrop,
                CropMinX = cropMinX,
                CropMinY = cropMinY,
                CropMaxX = cropMaxX,
                CropMaxY = cropMaxY,
                Scale = safeScale,
                FrameLeft = centerX - printedWFt * 0.5,
                FrameBottom = centerY - printedHFt * 0.5,
                FrameWidth = printedWFt,
                FrameHeight = printedHFt,
            };
        }

        public static PreviewDiffFrame ComputeSheetFrame(double minX, double minY, double maxX, double maxY) {
            var w = Math.Max(0.01, maxX - minX);
            var h = Math.Max(0.01, maxY - minY);
            return new PreviewDiffFrame {
                PaperKind = "sheet",
                Landscape = w >= h,
                ZoomPercent = 100,
                HasCrop = false,
                Scale = 1,
                FrameLeft = minX,
                FrameBottom = minY,
                FrameWidth = w,
                FrameHeight = h,
            };
        }

        /// <summary>Projects paper-space feet bounds onto normalized top-left [0..1] PDF coordinates.</summary>
        public static PreviewDiffRect ProjectToNormalized(
            double minX, double minY, double maxX, double maxY, PreviewDiffFrame frame) {
            if (frame == null || frame.FrameWidth <= 0 || frame.FrameHeight <= 0)
                return null;
            var u0 = Clamp01((minX - frame.FrameLeft) / frame.FrameWidth);
            var u1 = Clamp01((maxX - frame.FrameLeft) / frame.FrameWidth);
            var v0 = Clamp01(1.0 - (maxY - frame.FrameBottom) / frame.FrameHeight);
            var v1 = Clamp01(1.0 - (minY - frame.FrameBottom) / frame.FrameHeight);
            if (u1 <= u0 || v1 <= v0) return null;
            return new PreviewDiffRect { X = u0, Y = v0, W = u1 - u0, H = v1 - v0 };
        }

        public static string SidecarPathFor(string primaryPdfPath) {
            if (string.IsNullOrWhiteSpace(primaryPdfPath)) return null;
            var dir = Path.GetDirectoryName(primaryPdfPath);
            var stem = Path.GetFileNameWithoutExtension(primaryPdfPath);
            return string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(stem)
                ? null
                : Path.Combine(dir, stem + ".diff.json");
        }

        public static JObject BuildSidecarJson(int primaryIndex, IReadOnlyList<PreviewDiffTarget> targets) {
            var views = new JArray();
            foreach (var t in targets) {
                if (string.IsNullOrEmpty(t.AfterPdf) && string.IsNullOrEmpty(t.BeforePdf)) continue;
                var changes = new JArray(t.Changes.Take(AgentPreviewDiffPlanner.MaxChangesPerView).Select(c => c.ToJson()));
                var item = new JObject {
                    ["key"] = t.Key,
                    ["label"] = t.Label,
                    ["kind"] = t.Kind,
                    ["reason"] = t.Reason ?? "",
                    ["changes"] = changes,
                };
                if (!string.IsNullOrEmpty(t.BeforePdf)) item["beforePdf"] = t.BeforePdf;
                if (!string.IsNullOrEmpty(t.AfterPdf)) item["afterPdf"] = t.AfterPdf;
                views.Add(item);
            }
            return new JObject {
                ["version"] = AgentPreviewDiffPlanner.SidecarVersion,
                ["primaryIndex"] = Math.Max(0, Math.Min(primaryIndex, Math.Max(0, views.Count - 1))),
                ["views"] = views,
            };
        }

        private static double Clamp01(double v) => v < 0 ? 0 : (v > 1 ? 1 : v);
    }
}
