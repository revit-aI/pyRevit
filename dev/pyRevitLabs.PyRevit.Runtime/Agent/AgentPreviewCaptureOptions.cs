using System;
using System.Collections.Generic;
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
        private static readonly string[] PassthroughKeys = {
            "direction", "width", "detail_level", "display_style", "view_type", "eye", "target", "section",
        };

        public JObject Raw { get; private set; }
        public string View { get; private set; }
        public string Mode { get; private set; }
        public bool UseChangedElements { get; private set; }
        public JArray ExplicitElements { get; private set; }

        public bool IsAuto => string.Equals(View, "auto", StringComparison.OrdinalIgnoreCase);

        public static AgentPreviewCaptureOptions Parse(JToken token) {
            if (token == null || token.Type == JTokenType.Null)
                return null;
            var obj = token as JObject
                ?? throw new AgentException("invalid_params", "'preview_capture' must be an object.");
            var mode = ParseMode(obj);
            var view = ParseView(obj);
            ParseElements(obj["elements"], view, out var useChanged, out var explicitIds);
            return new AgentPreviewCaptureOptions {
                Raw = (JObject)obj.DeepClone(),
                View = view,
                Mode = mode,
                UseChangedElements = useChanged,
                ExplicitElements = explicitIds,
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
                var ids = resolvedElementIds.Distinct().ToList();
                if (ids.Count > 0)
                    capture["elements"] = new JArray(ids);
            }
            return capture;
        }

        /// <summary>
        /// Picks the best capture target from changed elements: changed sheet, then changed view
        /// or schedule, then added 2D annotations' owner view, then 3D around changed model
        /// elements (focusing on added ones when present), then modified 2D annotations' owner
        /// view, then active view for delete-only edits, else skipped.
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
            var sheet = changed.FirstOrDefault(e => e.IsSheet);
            if (sheet != null)
                return PreviewAutoTarget.ForView(sheet.Id);
            var view = changed.FirstOrDefault(e => e.IsPrintableView);
            if (view != null)
                return PreviewAutoTarget.ForView(view.Id);
            var addedOwner = MostFrequentOwnerView(changed.Where(e => e.IsAdded));
            if (addedOwner.HasValue)
                return PreviewAutoTarget.ForView(addedOwner.Value);
            var modelIds = ModelIdsToFrame(changed);
            if (modelIds.Count > 0)
                return PreviewAutoTarget.ForThreeD(modelIds);
            var modifiedOwner = MostFrequentOwnerView(changed);
            return modifiedOwner.HasValue ? PreviewAutoTarget.ForView(modifiedOwner.Value) : null;
        }

        private static List<long> ModelIdsToFrame(IReadOnlyList<PreviewElementInfo> changed) {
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
            var mode = (AgentParams.Get<string>(obj, "mode") ?? "export").ToLowerInvariant();
            if (mode != "export" && mode != "viewport")
                throw new AgentException("invalid_params", "'preview_capture.mode' must be 'export' or 'viewport'.");
            return mode;
        }

        private static string ParseView(JObject obj) {
            var raw = AgentParams.Get<string>(obj, "view");
            return string.IsNullOrWhiteSpace(raw) ? "auto" : raw.Trim();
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
                AgentParams.ElementIds(array, "preview_capture.elements");
                explicitIds = (JArray)array.DeepClone();
                return;
            }
            throw new AgentException("invalid_params", "'preview_capture.elements' must be 'changed' or an array of element ids.");
        }
    }
}
