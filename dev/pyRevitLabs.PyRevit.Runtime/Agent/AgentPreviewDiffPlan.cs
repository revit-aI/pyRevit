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

    internal sealed class PreviewDiff3DFrame {
        public double MinX { get; set; }
        public double MinY { get; set; }
        public double MinZ { get; set; }
        public double MaxX { get; set; }
        public double MaxY { get; set; }
        public double MaxZ { get; set; }
        public string Direction { get; set; }
        public int Width { get; set; }
        public string DetailLevel { get; set; }
        public string DisplayStyle { get; set; }
        public bool IsVectorStyle =>
            string.Equals(DisplayStyle, "hidden_line", StringComparison.OrdinalIgnoreCase)
            || string.Equals(DisplayStyle, "wireframe", StringComparison.OrdinalIgnoreCase);
    }

    internal sealed class PreviewDiffTarget {
        public string Key { get; set; }
        public long? ViewId { get; set; }
        public string ViewSelector { get; set; }
        public string Label { get; set; }
        public string Kind { get; set; }
        public string Reason { get; set; }
        public PreviewDiffFrame Frame { get; set; }
        public PreviewDiff3DFrame Frame3D { get; set; }
        public string BeforePdf { get; set; }
        public string AfterPdf { get; set; }
        public string BeforeImage { get; set; }
        public string AfterImage { get; set; }
        public bool IsShaded3D => Frame3D != null;
        public List<PreviewDiffChange> Changes { get; } = new List<PreviewDiffChange>();
    }

    internal sealed class PreRunViewMeta {
        public long ViewId { get; set; }
        public string Name { get; set; }
        public string SheetNumber { get; set; }
        public string SheetCollectionName { get; set; }
        public string Kind { get; set; }
        public bool Printable { get; set; }
        public bool IsSheet { get; set; }
        public bool IsSchedule { get; set; }
        public long? ScheduleCategoryId { get; set; }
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

    internal sealed class PreRunBox {
        public double MinX { get; set; }
        public double MinY { get; set; }
        public double MinZ { get; set; }
        public double MaxX { get; set; }
        public double MaxY { get; set; }
        public double MaxZ { get; set; }
        public double CenterX => (MinX + MaxX) * 0.5;
        public double CenterY => (MinY + MaxY) * 0.5;
    }

    internal sealed class PreRunViewIndex {
        public Dictionary<long, List<long>> ViewToSheets { get; } = new Dictionary<long, List<long>>();
        public Dictionary<long, long> ElementToOwnerView { get; } = new Dictionary<long, long>();
        public Dictionary<long, long> ElementToLevel { get; } = new Dictionary<long, long>();
        public Dictionary<long, long> ElementToCategoryId { get; } = new Dictionary<long, long>();
        public Dictionary<long, PreRunBox> ElementToWorldBox { get; } = new Dictionary<long, PreRunBox>();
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
        private const double MoveToleranceFt = 0.01;

        private static readonly HashSet<long> CascadeNoiseCategories = new HashSet<long> {
            -2000833,
            -2000834,
            -2000160,
            -2003600,
            -2000095,
            -2000096,
        };

        public static List<PreviewDiffTarget> RankTargets(DiffRankInput input) {
            var max = Math.Max(1, Math.Min(AgentPreviewCaptureOptions.MaxAllowedViews, input.MaxViews));
            if (HasUnresolvedExplicitSelector(input))
                return new List<PreviewDiffTarget>();
            var tally = CollectViewHits(input);
            var ordered = new List<PreviewDiffTarget>();
            var addedIds = new HashSet<long>();

            if (input.ExplicitViewId.HasValue)
                TryAddTarget(ordered, addedIds, input.ExplicitViewId.Value, "Requested view", input);
            AddRankedSheets(ordered, addedIds, tally, input, max);
            AddRankedViews(ordered, addedIds, tally, input, max);
            if (ordered.Count == 0 && !HasModel3DChanges(input) && input.ActiveViewId.HasValue && input.ActiveViewPrintable)
                TryAddTarget(ordered, addedIds, input.ActiveViewId.Value, "Active view", input);
            if (ordered.Count > max)
                ordered.RemoveRange(max, ordered.Count - max);
            DisambiguateDuplicateLabels(ordered, input);
            return ordered;
        }

        public static bool HasGeometryMoved(PreviewElementInfo el, PreRunViewIndex preIndex) {
            if (el == null || !el.IsModel3D)
                return false;
            if (el.IsAdded)
                return true;
            if (preIndex == null || preIndex.ElementToWorldBox.Count == 0)
                return true;
            if (!preIndex.ElementToWorldBox.TryGetValue(el.Id, out var pre))
                return true;
            return BoundsDiffer(el, pre);
        }

        public static bool HasPrimaryModelChange(
            IReadOnlyList<PreviewElementInfo> afterChanged,
            IReadOnlyList<long> deletedIds,
            PreRunViewIndex preIndex) {
            if (afterChanged != null && afterChanged.Any(el => el.IsModel3D && (el.IsAdded || HasGeometryMoved(el, preIndex))))
                return true;
            return deletedIds != null && preIndex != null
                && deletedIds.Any(id => preIndex.ElementToWorldBox.ContainsKey(id));
        }

        private static bool BoundsDiffer(PreviewElementInfo el, PreRunBox pre) {
            if (!el.MinX.HasValue || !el.MinY.HasValue || !el.MaxX.HasValue || !el.MaxY.HasValue)
                return false;
            if (Math.Abs(el.MinX.Value - pre.MinX) > MoveToleranceFt
                || Math.Abs(el.MinY.Value - pre.MinY) > MoveToleranceFt
                || Math.Abs(el.MaxX.Value - pre.MaxX) > MoveToleranceFt
                || Math.Abs(el.MaxY.Value - pre.MaxY) > MoveToleranceFt)
                return true;
            if (el.MinZ.HasValue && Math.Abs(el.MinZ.Value - pre.MinZ) > MoveToleranceFt)
                return true;
            return el.MaxZ.HasValue && Math.Abs(el.MaxZ.Value - pre.MaxZ) > MoveToleranceFt;
        }

        public static void AppendShaded3DTarget(List<PreviewDiffTarget> targets, PreviewDiff3DFrame frame, int maxViews) {
            if (targets == null || frame == null)
                return;
            var max = Math.Max(1, Math.Min(AgentPreviewCaptureOptions.MaxAllowedViews, maxViews));
            var target3D = AgentPreviewDiffMath.BuildShaded3DTarget(frame);
            if (targets.Count == 0) {
                targets.Add(target3D);
                return;
            }
            if (max < 2)
                return;
            if (targets.Count >= max)
                targets.RemoveAt(max - 1);
            targets.Insert(1, target3D);
        }

        private static bool HasUnresolvedExplicitSelector(DiffRankInput input) =>
            !string.IsNullOrEmpty(input.ExplicitViewSelector) && !input.ExplicitViewId.HasValue;

        private static bool HasModel3DChanges(DiffRankInput input) =>
            (input.AfterChanged != null && input.AfterChanged.Any(el => el.IsModel3D))
            || (input.DeletedIds != null && input.PreIndex != null
                && input.DeletedIds.Any(id => input.PreIndex.ElementToWorldBox.ContainsKey(id)));

        private sealed class ViewHitTally {
            public Dictionary<long, int> Scores { get; } = new Dictionary<long, int>();
            public Dictionary<long, HashSet<long>> Elements { get; } = new Dictionary<long, HashSet<long>>();

            public void Record(long viewId, long elementId, int weight) {
                Scores.TryGetValue(viewId, out var cur);
                Scores[viewId] = cur + weight;
                if (!Elements.TryGetValue(viewId, out var set)) {
                    set = new HashSet<long>();
                    Elements[viewId] = set;
                }
                set.Add(elementId);
            }

            public int CountFor(long viewId) => Elements.TryGetValue(viewId, out var set) ? set.Count : 0;
        }

        private static ViewHitTally CollectViewHits(DiffRankInput input) {
            var tally = new ViewHitTally();
            var hasPrimaryModel = HasPrimaryModelChange(input.AfterChanged, input.DeletedIds, input.PreIndex);
            if (input.AfterChanged != null) {
                foreach (var el in input.AfterChanged)
                    RecordElementHits(tally, el, input, hasPrimaryModel);
            }
            if (input.DeletedIds != null && input.PreIndex != null) {
                foreach (var id in input.DeletedIds)
                    RecordDeletedHit(tally, id, input, hasPrimaryModel);
            }
            return tally;
        }

        public static bool IsCascadeNoise(PreviewElementInfo el, PreRunViewIndex preIndex, bool hasPrimaryModel) {
            if (!hasPrimaryModel || el.IsAdded)
                return false;
            if (el.CategoryId.HasValue && CascadeNoiseCategories.Contains(el.CategoryId.Value))
                return true;
            return el.IsModel3D && !HasGeometryMoved(el, preIndex);
        }

        private static void RecordElementHits(
            ViewHitTally tally, PreviewElementInfo el, DiffRankInput input, bool hasPrimaryModel) {
            if (IsCascadeNoise(el, input.PreIndex, hasPrimaryModel))
                return;
            if (el.IsSheet) tally.Record(el.Id, el.Id, 10);
            else if (el.IsPrintableView) tally.Record(el.Id, el.Id, 5);
            if (el.PrintableOwnerViewId.HasValue) {
                tally.Record(el.PrintableOwnerViewId.Value, el.Id, 1);
                return;
            }
            if (el.CategoryId.HasValue)
                ScoreMatchingSchedules(tally, el.Id, el.CategoryId.Value, hasPrimaryModel ? 2 : 12, input);
            if (el.IsModel3D && el.LevelId.HasValue) {
                var minX = el.MinX ?? el.CenterX;
                var minY = el.MinY ?? el.CenterY;
                var maxX = el.MaxX ?? el.CenterX;
                var maxY = el.MaxY ?? el.CenterY;
                ScoreMatchingPlans(tally, el.Id, el.LevelId.Value, minX, minY, maxX, maxY, el.IsAdded ? 3 : 1, input);
            }
        }

        private static void RecordDeletedHit(
            ViewHitTally tally, long id, DiffRankInput input, bool hasPrimaryModel) {
            if (input.PreIndex.ElementToOwnerView.TryGetValue(id, out var owner))
                tally.Record(owner, id, 1);
            else if (input.PreIndex.Views.ContainsKey(id))
                tally.Record(id, id, 5);
            else {
                if (input.PreIndex.ElementToCategoryId.TryGetValue(id, out var categoryId))
                    ScoreMatchingSchedules(tally, id, categoryId, hasPrimaryModel ? 2 : 12, input);
                if (input.PreIndex.ElementToLevel.TryGetValue(id, out var levelId)) {
                    input.PreIndex.ElementToWorldBox.TryGetValue(id, out var box);
                    ScoreMatchingPlans(tally, id, levelId, box?.MinX, box?.MinY, box?.MaxX, box?.MaxY, 3, input);
                }
            }
        }

        private static void ScoreMatchingSchedules(
            ViewHitTally tally, long elementId, long categoryId, int weight, DiffRankInput input) {
            var views = input.AfterViews ?? input.PreIndex?.Views;
            if (views == null) return;
            foreach (var meta in views.Values) {
                if (meta.Printable && meta.IsSchedule && meta.ScheduleCategoryId == categoryId)
                    tally.Record(meta.ViewId, elementId, weight);
            }
        }

        private static void ScoreMatchingPlans(
            ViewHitTally tally, long elementId, long levelId,
            double? minX, double? minY, double? maxX, double? maxY, int baseWeight, DiffRankInput input) {
            var views = input.AfterViews ?? input.PreIndex?.Views;
            if (views == null) return;
            foreach (var meta in views.Values) {
                if (!meta.Printable || meta.IsSheet || meta.IsSchedule || meta.LevelId != levelId)
                    continue;
                if (!OverlapsCrop(meta, minX, minY, maxX, maxY))
                    continue;
                tally.Record(meta.ViewId, elementId, baseWeight * (meta.IsFloorPlan ? 2 : 1));
            }
        }

        private static bool OverlapsCrop(PreRunViewMeta meta, double? minX, double? minY, double? maxX, double? maxY) {
            if (!meta.CropActive || !meta.HasWorldBounds || !minX.HasValue || !minY.HasValue || !maxX.HasValue || !maxY.HasValue)
                return true;
            return maxX.Value >= meta.WorldMinX && minX.Value <= meta.WorldMaxX
                && maxY.Value >= meta.WorldMinY && minY.Value <= meta.WorldMaxY;
        }

        private static void AddRankedSheets(
            List<PreviewDiffTarget> ordered, HashSet<long> addedIds, ViewHitTally tally, DiffRankInput input, int max) {
            var sheetScores = new Dictionary<long, int>();
            var sheetElements = new Dictionary<long, HashSet<long>>();
            foreach (var kv in tally.Scores) {
                var meta = LookupView(kv.Key, input);
                var ids = tally.Elements[kv.Key];
                if (meta != null && meta.IsSheet)
                    AccumulateSheetHit(sheetScores, sheetElements, kv.Key, kv.Value, ids);
                foreach (var sheetId in SheetsHosting(kv.Key, input))
                    AccumulateSheetHit(sheetScores, sheetElements, sheetId, kv.Value, ids);
            }
            var ranked = sheetScores
                .OrderByDescending(k => k.Value)
                .ThenBy(k => SheetCollectionRank(k.Key, input))
                .ThenBy(k => SortKey(k.Key, input));
            foreach (var kv in ranked) {
                if (ordered.Count >= max) break;
                var count = sheetElements.TryGetValue(kv.Key, out var set) ? set.Count : 0;
                TryAddTarget(ordered, addedIds, kv.Key, FormatChangeCount(count), input);
            }
        }

        private static int SheetCollectionRank(long viewId, DiffRankInput input) {
            var meta = LookupView(viewId, input);
            return string.IsNullOrWhiteSpace(meta?.SheetCollectionName) ? 0 : 1;
        }

        private static void DisambiguateDuplicateLabels(List<PreviewDiffTarget> ordered, DiffRankInput input) {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var t in ordered) {
                if (string.IsNullOrEmpty(t.Label)) continue;
                counts.TryGetValue(t.Label, out var c);
                counts[t.Label] = c + 1;
            }
            foreach (var t in ordered) {
                if (!t.ViewId.HasValue || string.IsNullOrEmpty(t.Label) || counts[t.Label] <= 1) continue;
                var coll = LookupView(t.ViewId.Value, input)?.SheetCollectionName;
                if (!string.IsNullOrWhiteSpace(coll))
                    t.Label = $"{t.Label} ({coll})";
            }
        }

        private static void AccumulateSheetHit(
            Dictionary<long, int> scores, Dictionary<long, HashSet<long>> elements, long sheetId, int weight, HashSet<long> ids) {
            Increment(scores, sheetId, weight);
            if (!elements.TryGetValue(sheetId, out var set)) {
                set = new HashSet<long>();
                elements[sheetId] = set;
            }
            foreach (var id in ids) set.Add(id);
        }

        private static void AddRankedViews(
            List<PreviewDiffTarget> ordered, HashSet<long> addedIds, ViewHitTally tally, DiffRankInput input, int max) {
            var hostedOnSelected = new HashSet<long>();
            foreach (var kv in tally.Scores) {
                if (SheetsHosting(kv.Key, input).Any(s => addedIds.Contains(s)))
                    hostedOnSelected.Add(kv.Key);
            }
            foreach (var kv in tally.Scores.OrderByDescending(k => k.Value).ThenBy(k => SortKey(k.Key, input))) {
                if (ordered.Count >= max) break;
                if (hostedOnSelected.Contains(kv.Key) && ordered.Count > 0) continue;
                TryAddTarget(ordered, addedIds, kv.Key, FormatChangeCount(tally.CountFor(kv.Key)), input);
            }
        }

        private static string FormatChangeCount(int count) => count == 1 ? "1 change" : $"{count} changes";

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

        public static PreviewDiff3DFrame ComputePadded3DFrame(
            double minX, double minY, double minZ, double maxX, double maxY, double maxZ,
            string direction, int width, string detailLevel = null, string displayStyle = null) {
            var padX = Clamp((maxX - minX) * 0.25, 4.0, 12.0);
            var padY = Clamp((maxY - minY) * 0.25, 4.0, 12.0);
            var padZ = Clamp((maxZ - minZ) * 0.25, 2.0, 6.0);
            var safeWidth = Math.Max(640, Math.Min(1600, width > 0 ? width : 1280));
            return new PreviewDiff3DFrame {
                MinX = minX - padX,
                MinY = minY - padY,
                MinZ = minZ - padZ,
                MaxX = maxX + padX,
                MaxY = maxY + padY,
                MaxZ = maxZ + padZ,
                Direction = string.IsNullOrWhiteSpace(direction) ? "southeast" : direction.Trim().ToLowerInvariant(),
                Width = safeWidth,
                DetailLevel = string.IsNullOrWhiteSpace(detailLevel) ? null : detailLevel.Trim().ToLowerInvariant(),
                DisplayStyle = string.IsNullOrWhiteSpace(displayStyle) ? null : displayStyle.Trim().ToLowerInvariant(),
            };
        }

        public static PreviewDiffTarget BuildShaded3DTarget(PreviewDiff3DFrame frame) => new PreviewDiffTarget {
            Key = "v-3d",
            ViewSelector = "3d",
            Label = "3D · Model preview",
            Kind = "3d",
            Reason = Describe3DReason(frame?.DisplayStyle),
            Frame3D = frame,
        };

        private static string Describe3DReason(string displayStyle) {
            if (string.Equals(displayStyle, "wireframe", StringComparison.OrdinalIgnoreCase))
                return "Wireframe 3D view";
            if (string.Equals(displayStyle, "hidden_line", StringComparison.OrdinalIgnoreCase))
                return "Hidden-line 3D view";
            return "Shaded 3D view";
        }

        public static JObject BuildSidecarJson(int primaryIndex, IReadOnlyList<PreviewDiffTarget> targets) {
            var views = new JArray();
            foreach (var t in targets) {
                if (!HasTargetMedia(t)) continue;
                views.Add(SerializeTarget(t));
            }
            return new JObject {
                ["version"] = AgentPreviewDiffPlanner.SidecarVersion,
                ["primaryIndex"] = Math.Max(0, Math.Min(primaryIndex, Math.Max(0, views.Count - 1))),
                ["views"] = views,
            };
        }

        private static bool HasTargetMedia(PreviewDiffTarget t) =>
            !string.IsNullOrEmpty(t.AfterPdf) || !string.IsNullOrEmpty(t.BeforePdf)
            || !string.IsNullOrEmpty(t.AfterImage) || !string.IsNullOrEmpty(t.BeforeImage);

        private static JObject SerializeTarget(PreviewDiffTarget t) {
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
            if (!string.IsNullOrEmpty(t.BeforeImage)) item["beforeImage"] = t.BeforeImage;
            if (!string.IsNullOrEmpty(t.AfterImage)) item["afterImage"] = t.AfterImage;
            return item;
        }

        private static double Clamp01(double v) => Clamp(v, 0, 1);

        private static double Clamp(double v, double min, double max) => v < min ? min : (v > max ? max : v);
    }
}
