using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using pyRevitLabs.Json.Linq;

namespace PyRevitLabs.PyRevit.Runtime.Agent {
    internal enum PreviewAutoKind {
        View,
        ThreeD,
        Active,
        Skipped,
    }

    internal sealed class PreviewElementInfo {
        public long Id { get; set; }
        public bool IsAdded { get; set; }
        public bool IsSheet { get; set; }
        public bool IsPrintableView { get; set; }
        public long? PrintableOwnerViewId { get; set; }
        public bool IsModel3D { get; set; }
        public long? CategoryId { get; set; }
        public long? LevelId { get; set; }
        public double? CenterX { get; set; }
        public double? CenterY { get; set; }
        public double? MinX { get; set; }
        public double? MinY { get; set; }
        public double? MinZ { get; set; }
        public double? MaxX { get; set; }
        public double? MaxY { get; set; }
        public double? MaxZ { get; set; }
    }

    internal sealed class PreviewAutoTarget {
        public PreviewAutoKind Kind { get; private set; }
        public string ViewSelector { get; private set; }
        public IReadOnlyList<long> ElementIds { get; private set; }
        public string SkipReason { get; private set; }

        public static PreviewAutoTarget ForView(long viewId) => new PreviewAutoTarget {
            Kind = PreviewAutoKind.View,
            ViewSelector = viewId.ToString(),
        };

        public static PreviewAutoTarget ForThreeD(IReadOnlyList<long> ids) => new PreviewAutoTarget {
            Kind = PreviewAutoKind.ThreeD,
            ViewSelector = "3d",
            ElementIds = ids,
        };

        public static PreviewAutoTarget ForActive() => new PreviewAutoTarget {
            Kind = PreviewAutoKind.Active,
            ViewSelector = "active",
        };

        public static PreviewAutoTarget Skipped(string reason) => new PreviewAutoTarget {
            Kind = PreviewAutoKind.Skipped,
            SkipReason = reason,
        };
    }

    /// <summary>
    /// Validated <c>preview_capture</c> options on a <c>run</c> request, plus pure auto-target
    /// selection from changed element descriptors.
    /// </summary>
    internal sealed class AgentPreviewCaptureOptions {
        public const int MaxElements = 20000;
        public const int DefaultMaxViews = 5;
        public const int MaxAllowedViews = 5;

        private static readonly string[] PassthroughKeys = {
            "direction", "width", "detail_level", "display_style", "eye", "target", "section",
        };

        private static readonly string[] AutoIncompatibleKeys = {
            "eye", "target", "section",
        };

        public JObject Raw { get; private set; }
        public string View { get; private set; }
        public string Mode { get; private set; }
        public bool UseChangedElements { get; private set; }
        public JArray ExplicitElements { get; private set; }
        public bool Diff { get; private set; }
        public int MaxViews { get; private set; }

        public bool IsAuto => string.Equals(View, "auto", StringComparison.OrdinalIgnoreCase);

        public static AgentPreviewCaptureOptions Parse(JToken token) {
            if (token == null || token.Type == JTokenType.Null)
                return null;
            var obj = token as JObject
                ?? throw new AgentException("invalid_params", "'preview_capture' must be an object.");
            var mode = ParseMode(obj);
            var view = ParseView(obj);
            ValidateCombination(obj, mode, view);
            ParseElements(obj["elements"], view, out var useChanged, out var explicitIds);
            var diff = ParseDiff(obj["diff"]);
            var maxViews = ParseMaxViews(obj["max_views"]);
            return new AgentPreviewCaptureOptions {
                Raw = (JObject)obj.DeepClone(),
                View = view,
                Mode = mode,
                UseChangedElements = useChanged,
                ExplicitElements = explicitIds,
                Diff = diff,
                MaxViews = maxViews,
            };
        }

        public JObject ToCaptureParams(string resolvedView, IEnumerable<long> resolvedElementIds) {
            var capture = new JObject {
                ["view"] = resolvedView,
                ["mode"] = Mode,
            };
            foreach (var key in PassthroughKeys)
                if (Raw[key] != null && Raw[key].Type != JTokenType.Null)
                    capture[key] = Raw[key].DeepClone();
            if (ExplicitElements != null)
                capture["elements"] = ExplicitElements.DeepClone();
            else if (resolvedElementIds != null) {
                var ids = resolvedElementIds.Distinct().Take(MaxElements).ToList();
                if (ids.Count > 0)
                    capture["elements"] = new JArray(ids);
            }
            return capture;
        }

        /// <summary>
        /// Picks the best capture target from changed elements: added sheet, added view or
        /// schedule, added 2D annotations' owner view, 3D around changed model elements (focusing
        /// on added ones when present), modified sheet, modified view or schedule, modified 2D
        /// annotations' owner view, active view for delete-only edits, else skipped.
        /// </summary>
        public static PreviewAutoTarget SelectAutoTarget(
            IReadOnlyList<PreviewElementInfo> changed, bool hasDeletes, bool activeViewPrintable) {
            if (changed != null) {
                var direct = SelectDirectTarget(changed);
                if (direct != null)
                    return direct;
            }
            if (hasDeletes && activeViewPrintable)
                return PreviewAutoTarget.ForActive();
            return PreviewAutoTarget.Skipped("no_visual_changes");
        }

        private static PreviewAutoTarget SelectDirectTarget(IReadOnlyList<PreviewElementInfo> changed) {
            var addedView = SelectViewTarget(changed.Where(e => e.IsAdded));
            if (addedView != null)
                return addedView;
            var modelIds = ModelIdsToFrame(changed);
            if (modelIds.Count > 0)
                return PreviewAutoTarget.ForThreeD(modelIds);
            return SelectViewTarget(changed);
        }

        private static PreviewAutoTarget SelectViewTarget(IEnumerable<PreviewElementInfo> items) {
            var list = items as IList<PreviewElementInfo> ?? items.ToList();
            var sheet = list.FirstOrDefault(e => e.IsSheet);
            if (sheet != null)
                return PreviewAutoTarget.ForView(sheet.Id);
            var view = list.FirstOrDefault(e => e.IsPrintableView);
            if (view != null)
                return PreviewAutoTarget.ForView(view.Id);
            var owner = MostFrequentOwnerView(list);
            return owner.HasValue ? PreviewAutoTarget.ForView(owner.Value) : null;
        }

        public static List<long> ModelIdsToFrame(IReadOnlyList<PreviewElementInfo> changed) {
            var addedModel = changed.Where(e => e.IsAdded && e.IsModel3D).Select(e => e.Id).Distinct().ToList();
            if (addedModel.Count > 0)
                return addedModel;
            return changed.Where(e => e.IsModel3D).Select(e => e.Id).Distinct().ToList();
        }

        private static long? MostFrequentOwnerView(IEnumerable<PreviewElementInfo> changed) {
            var top = changed
                .Where(e => e.PrintableOwnerViewId.HasValue)
                .GroupBy(e => e.PrintableOwnerViewId.Value)
                .OrderByDescending(g => g.Count())
                .FirstOrDefault();
            return top == null ? (long?)null : top.Key;
        }

        private static string ParseMode(JObject obj) {
            var raw = OptionalString(obj, "mode");
            var mode = (string.IsNullOrWhiteSpace(raw) ? "export" : raw.Trim()).ToLowerInvariant();
            if (mode != "export" && mode != "viewport")
                throw new AgentException("invalid_params", "'preview_capture.mode' must be 'export' or 'viewport'.");
            return mode;
        }

        private static string ParseView(JObject obj) {
            var raw = OptionalString(obj, "view");
            return string.IsNullOrWhiteSpace(raw) ? "auto" : raw.Trim();
        }

        private static string OptionalString(JObject obj, string key) {
            var token = obj[key];
            if (token == null || token.Type == JTokenType.Null)
                return null;
            if (token.Type != JTokenType.String)
                throw new AgentException("invalid_params", $"'preview_capture.{key}' must be a string.");
            return token.Value<string>();
        }

        private static void ValidateCombination(JObject obj, string mode, string view) {
            if (obj["view_type"] != null && obj["view_type"].Type != JTokenType.Null)
                throw new AgentException(
                    "invalid_params",
                    "'preview_capture.view_type' is not supported on pyRevit 7.1; specify a view name, sheet number, or element id in 'view'.");
            var isAuto = string.Equals(view, "auto", StringComparison.OrdinalIgnoreCase);
            var is3d = string.Equals(view, "3d", StringComparison.OrdinalIgnoreCase);
            if (mode == "viewport" && (isAuto || is3d))
                throw new AgentException(
                    "invalid_params",
                    "'preview_capture.mode' 'viewport' needs an explicit view name, sheet number, id, or 'active', not 'auto' or '3d'.");
            if (isAuto && AutoIncompatibleKeys.Any(k => obj[k] != null && obj[k].Type != JTokenType.Null))
                throw new AgentException(
                    "invalid_params",
                    "'eye', 'target' and 'section' can't be combined with view 'auto'; set an explicit 'view'.");
        }

        private static void ParseElements(JToken token, string view, out bool useChanged, out JArray explicitIds) {
            useChanged = false;
            explicitIds = null;
            if (token == null || token.Type == JTokenType.Null) {
                useChanged = string.Equals(view, "3d", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(view, "auto", StringComparison.OrdinalIgnoreCase);
                return;
            }
            if (token.Type == JTokenType.String) {
                if (!string.Equals(token.Value<string>()?.Trim(), "changed", StringComparison.OrdinalIgnoreCase))
                    throw new AgentException("invalid_params", "'preview_capture.elements' must be 'changed' or an array of element ids.");
                useChanged = true;
                return;
            }
            if (token is JArray array) {
                if (array.Count == 0)
                    throw new AgentException("invalid_params", "'preview_capture.elements' must not be empty.");
                if (array.Count > MaxElements)
                    throw new AgentException("invalid_params", $"At most {MaxElements} 'preview_capture.elements' per call.");
                AgentParams.ElementIds(array, "preview_capture.elements");
                explicitIds = (JArray)array.DeepClone();
                return;
            }
            throw new AgentException("invalid_params", "'preview_capture.elements' must be 'changed' or an array of element ids.");
        }

        private static bool ParseDiff(JToken token) {
            if (token == null || token.Type == JTokenType.Null)
                return false;
            if (token.Type != JTokenType.Boolean)
                throw new AgentException("invalid_params", "'preview_capture.diff' must be a boolean.");
            return token.Value<bool>();
        }

        private static int ParseMaxViews(JToken token) {
            if (token == null || token.Type == JTokenType.Null)
                return DefaultMaxViews;
            if (token.Type != JTokenType.Integer)
                throw new AgentException("invalid_params", $"'preview_capture.max_views' must be an integer between 1 and {MaxAllowedViews}.");
            var val = token.Value<int>();
            if (val < 1 || val > MaxAllowedViews)
                throw new AgentException("invalid_params", $"'preview_capture.max_views' must be between 1 and {MaxAllowedViews}.");
            return val;
        }
    }

    internal static class AgentPreviewTrimMath {
        public const byte WhiteThreshold = 253;
        public const double SkipTrimCoverageRatio = 0.85;

        public static void ScanRow(
            byte[] rowBgr, int width, int y, ref int minX, ref int minY, ref int maxX, ref int maxY) {
            for (int x = 0; x < width; x++) {
                int i = x * 3;
                if (rowBgr[i] < WhiteThreshold || rowBgr[i + 1] < WhiteThreshold || rowBgr[i + 2] < WhiteThreshold) {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        public static bool TryComputeCrop(
            int minX, int minY, int maxX, int maxY, int width, int height,
            out int x, out int y, out int cropW, out int cropH, out bool isBlank) {
            x = y = cropW = cropH = 0;
            isBlank = maxX < minX || maxY < minY;
            if (isBlank)
                return false;
            PadBounds(minX, minY, maxX, maxY, width, height, out x, out y, out cropW, out cropH);
            return cropW < width * SkipTrimCoverageRatio || cropH < height * SkipTrimCoverageRatio;
        }

        public static void PadBounds(
            int minX, int minY, int maxX, int maxY, int width, int height,
            out int x, out int y, out int cropW, out int cropH) {
            int bw = maxX - minX + 1;
            int bh = maxY - minY + 1;
            int pad = Math.Max(16, (int)(Math.Max(bw, bh) * 0.04));
            x = Math.Max(0, minX - pad);
            y = Math.Max(0, minY - pad);
            int x1 = Math.Min(width, maxX + 1 + pad);
            int y1 = Math.Min(height, maxY + 1 + pad);
            cropW = x1 - x;
            cropH = y1 - y;
        }
    }

    internal static class AgentPreviewPdfPolicy {
        public static bool ShouldExportPdf(bool is3D, bool isVector3D) => !is3D || isVector3D;

        public static string FindExportedPdf(string directory, string baseName) {
            if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(baseName) || !Directory.Exists(directory))
                return null;
            var exact = Path.Combine(directory, baseName + ".pdf");
            if (File.Exists(exact))
                return exact;
            return Directory.GetFiles(directory, baseName + "*.pdf")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
    }
}
