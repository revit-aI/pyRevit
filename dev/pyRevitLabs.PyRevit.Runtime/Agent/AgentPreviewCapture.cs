using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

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
        private static readonly HashSet<long> NonFramingCategories = new HashSet<long> {
            (long)BuiltInCategory.OST_StairsRailingBaluster,
            (long)BuiltInCategory.OST_SketchLines,
            (long)BuiltInCategory.OST_Lines,
            (long)BuiltInCategory.OST_CLines,
            (long)BuiltInCategory.OST_StairsPaths,
            (long)BuiltInCategory.OST_RailingRailPathExtensionLines,
        };

        public static JObject Capture(
            UIApplication app, Document doc, AgentRunGuard guard, AgentPreviewCaptureOptions options) {
            if (doc == null || !guard.HasOpenGroup)
                return Skipped("no_active_document");
            try {
                var captureParams = BuildCaptureParams(app, doc, guard, options, out var skipReason);
                if (skipReason != null)
                    return Skipped(skipReason);
                var request = AgentCapture.Parse(captureParams);
                JObject captured;
                using (guard.SuspendForCapture())
                    captured = (JObject)AgentCapture.Capture(app, doc, request);
                if (string.Equals(request.View, "3d", StringComparison.OrdinalIgnoreCase))
                    TrimTemporary3dPadding(captured);
                return captured;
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
            var added = ModelIdsFrom(doc, changes.Added);
            return added.Count > 0 ? added : ModelIdsFrom(doc, changes.Touched);
        }

        private static List<long> ModelIdsFrom(Document doc, IEnumerable<ElementId> ids) {
            return ids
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
            if (element is ElementType || element is View || element is CurveElement
                || element is ReferencePlane || element is SketchPlane)
                return false;
            if (element.OwnerViewId != null && element.OwnerViewId != ElementId.InvalidElementId)
                return false;
            if (element.Category == null || element.Category.CategoryType != CategoryType.Model)
                return false;
            if (NonFramingCategories.Contains(AgentIds.ToValue(element.Category.Id)))
                return false;
            try { return element.get_BoundingBox(null) != null; }
            catch (Exception) { return false; }
        }

        private static void TrimTemporary3dPadding(JObject captured) {
            var path = captured?["path"]?.Value<string>();
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return;
            if (!TryTrimWhiteBorder(path, out var w, out var h))
                return;
            captured["width"] = w;
            captured["height"] = h;
            if (captured["image_base64"] != null)
                captured["image_base64"] = Convert.ToBase64String(File.ReadAllBytes(path));
        }

        // Revit's 3D FitToPage export includes unclipped extents of section-box-cut walls,
        // leaving tall pure-white bands; trimming empty white margin keeps the preview tight.
        internal static bool TryTrimWhiteBorder(string path, out int outW, out int outH) {
            outW = 0;
            outH = 0;
            System.Drawing.Rectangle crop;
            using (var src = new Bitmap(path)) {
                var bounds = FindNonWhiteBounds(src);
                if (bounds.IsEmpty)
                    return false;
                crop = PadBounds(bounds, src.Width, src.Height);
                if (crop.Width >= src.Width * 0.85 && crop.Height >= src.Height * 0.85)
                    return false;
                var temp = path + ".trim.png";
                using (var dst = src.Clone(crop, src.PixelFormat))
                    dst.Save(temp, ImageFormat.Png);
            }
            File.Delete(path);
            File.Move(path + ".trim.png", path);
            outW = crop.Width;
            outH = crop.Height;
            return true;
        }

        private static System.Drawing.Rectangle FindNonWhiteBounds(Bitmap bmp) {
            var rect = new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height);
            var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try {
                int stride = Math.Abs(data.Stride);
                var buf = new byte[stride * bmp.Height];
                Marshal.Copy(data.Scan0, buf, 0, buf.Length);
                return ScanBounds(buf, stride, bmp.Width, bmp.Height);
            }
            finally { bmp.UnlockBits(data); }
        }

        private static System.Drawing.Rectangle ScanBounds(byte[] buf, int stride, int w, int h) {
            int minX = w, minY = h, maxX = -1, maxY = -1;
            for (int y = 0; y < h; y++) {
                int row = y * stride;
                for (int x = 0; x < w; x++) {
                    int i = row + x * 3;
                    if (buf[i] < 250 || buf[i + 1] < 250 || buf[i + 2] < 250) {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }
            }
            return maxX < minX ? System.Drawing.Rectangle.Empty
                : new System.Drawing.Rectangle(minX, minY, maxX - minX + 1, maxY - minY + 1);
        }

        private static System.Drawing.Rectangle PadBounds(System.Drawing.Rectangle b, int w, int h) {
            int pad = Math.Max(16, (int)(Math.Max(b.Width, b.Height) * 0.04));
            int x0 = Math.Max(0, b.Left - pad);
            int y0 = Math.Max(0, b.Top - pad);
            int x1 = Math.Min(w, b.Right + pad);
            int y1 = Math.Min(h, b.Bottom + pad);
            return new System.Drawing.Rectangle(x0, y0, x1 - x0, y1 - y0);
        }

        private static JObject Skipped(string reason) => new JObject { ["skipped"] = reason };

        private static JObject Error(string type, string message) => new JObject {
            ["error"] = new JObject { ["type"] = type, ["message"] = message },
        };
    }
}
