using System;
using System.Collections.Generic;
using System.Linq;

using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

using pyRevitLabs.Json.Linq;

namespace PyRevitLabs.PyRevit.Runtime.Agent {
    /// <summary>
    /// Captures a preview PNG during a <c>dry_run</c> while the run's transaction group is still
    /// open, before <see cref="AgentRunGuard.RollBack"/> reverts the model. Best-effort: capture
    /// failures are returned under <c>preview_capture.error</c> and never fail the dry run.
    /// </summary>
    internal static class AgentPreviewCapture {
        public static JObject Capture(
            UIApplication app, Document doc, AgentRunGuard guard, AgentPreviewCaptureOptions options) {
            if (doc == null || !guard.HasOpenGroup)
                return Skipped("no_active_document");
            try {
                var captureParams = BuildCaptureParams(app, doc, guard, options, out var skipReason);
                if (skipReason != null)
                    return Skipped(skipReason);
                var request = AgentCapture.Parse(captureParams);
                using (guard.SuspendForCapture())
                    return (JObject)AgentCapture.Capture(app, doc, request);
            }
            catch (AgentException ex) {
                return Error(ex.Code, ex.Message);
            }
            catch (Exception ex) {
                return Error("preview_capture_failed", ex.Message);
            }
        }

        private static JObject BuildCaptureParams(
            UIApplication app, Document doc, AgentRunGuard guard, AgentPreviewCaptureOptions options, out string skipReason) {
            skipReason = null;
            if (options.IsAuto)
                return BuildAutoParams(app, doc, guard, options, out skipReason);
            var changedIds = options.UseChangedElements ? ChangedModelIds(doc, guard.Changes) : null;
            if (options.UseChangedElements && string.Equals(options.View, "3d", StringComparison.OrdinalIgnoreCase)
                && (changedIds == null || changedIds.Count == 0)) {
                skipReason = "no_3d_elements";
                return null;
            }
            return options.ToCaptureParams(options.View, changedIds);
        }

        private static JObject BuildAutoParams(
            UIApplication app, Document doc, AgentRunGuard guard, AgentPreviewCaptureOptions options, out string skipReason) {
            skipReason = null;
            var uidoc = AgentDocuments.ActiveUIDocumentFor(app, doc);
            var activePrintable = IsPrintable(uidoc?.ActiveView);
            var described = DescribeChanged(doc, guard.Changes);
            var target = AgentPreviewCaptureOptions.SelectAutoTarget(
                described, guard.Changes.HasDeleted, activePrintable);
            if (target.Kind == PreviewAutoKind.Skipped) {
                skipReason = target.SkipReason;
                return null;
            }
            return options.ToCaptureParams(target.ViewSelector, target.ElementIds);
        }

        private static List<PreviewElementInfo> DescribeChanged(Document doc, AgentChangeSet changes) {
            var addedSet = new HashSet<ElementId>(changes.Added);
            var list = new List<PreviewElementInfo>();
            foreach (var id in changes.Touched) {
                var element = doc.GetElement(id);
                if (element == null)
                    continue;
                list.Add(DescribeElement(doc, element, addedSet.Contains(id)));
            }
            return list;
        }

        private static PreviewElementInfo DescribeElement(Document doc, Element element, bool isAdded) {
            var sheet = element as ViewSheet;
            var view = element as View;
            var ownerView = OwnerViewOf(doc, element);
            return new PreviewElementInfo {
                Id = AgentIds.ToValue(element.Id),
                IsAdded = isAdded,
                IsSheet = sheet != null && !sheet.IsTemplate,
                IsPrintableView = sheet == null && IsPrintable(view),
                PrintableOwnerViewId = IsPrintable(ownerView) ? (long?)AgentIds.ToValue(ownerView.Id) : null,
                IsModel3D = IsModel3D(element),
            };
        }

        private static View OwnerViewOf(Document doc, Element element) {
            if (element.OwnerViewId != null && element.OwnerViewId != ElementId.InvalidElementId)
                return doc.GetElement(element.OwnerViewId) as View;
            if (element is Viewport viewport && viewport.SheetId != null && viewport.SheetId != ElementId.InvalidElementId)
                return doc.GetElement(viewport.SheetId) as View;
            return null;
        }

        private static List<long> ChangedModelIds(Document doc, AgentChangeSet changes) {
            return changes.Touched
                .Select(doc.GetElement)
                .Where(e => e != null && IsModel3D(e))
                .Select(e => AgentIds.ToValue(e.Id))
                .Distinct()
                .ToList();
        }

        private static bool IsPrintable(View view) {
            return view != null && !view.IsTemplate && (view is ViewSchedule || view.CanBePrinted);
        }

        private static bool IsModel3D(Element element) {
            if (element is ElementType || element is View)
                return false;
            if (element.OwnerViewId != null && element.OwnerViewId != ElementId.InvalidElementId)
                return false;
            if (element.Category == null || element.Category.CategoryType != CategoryType.Model)
                return false;
            try { return element.get_BoundingBox(null) != null; }
            catch (Exception) { return false; }
        }

        private static JObject Skipped(string reason) => new JObject { ["skipped"] = reason };

        private static JObject Error(string type, string message) => new JObject {
            ["error"] = new JObject { ["type"] = type, ["message"] = message },
        };
    }
}
