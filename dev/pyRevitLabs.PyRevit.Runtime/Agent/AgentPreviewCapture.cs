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
    /// failures are returned under <c>preview_capture.error</c> and never fail the dry run unless
    /// rollback of the temporary capture group fails.
    /// </summary>
    internal static class AgentPreviewCapture {
        private static readonly HashSet<long> NonFramingCategories = new HashSet<long> {
            (long)BuiltInCategory.OST_StairsRailingBaluster,
            (long)BuiltInCategory.OST_RailingRailPathExtensionLines,
            (long)BuiltInCategory.OST_VolumeOfInterest,
        };

        public static JObject Capture(
            UIApplication app, Document doc, AgentRunGuard guard, AgentPreviewCaptureOptions options,
            AgentExportFolder preResolvedCaptureFolder = null) {
            if (doc == null)
                return Skipped("no_active_document");
            if (doc.IsReadOnly)
                return Skipped("document_read_only");
            if (!guard.HasOpenGroup)
                return Skipped("no_open_group");
            try {
                return RunCapture(app, doc, guard, options, preResolvedCaptureFolder);
            }
            catch (AgentException ex) {
                return HandleAgentException(guard, ex);
            }
            catch (Exception ex) {
                return HandleUnexpectedException(guard, ex);
            }
        }

        private static JObject RunCapture(
            UIApplication app, Document doc, AgentRunGuard guard, AgentPreviewCaptureOptions options,
            AgentExportFolder preResolvedCaptureFolder) {
            var captureParams = BuildCaptureParams(app, doc, guard, options, out var skipReason);
            if (skipReason != null)
                return Skipped(skipReason);
            var request = AgentCapture.Parse(captureParams);
            var captureFolder = preResolvedCaptureFolder;
            if (captureFolder == null) {
                var captureDir = AgentPaths.CapturesDir;
                Directory.CreateDirectory(captureDir);
                captureFolder = new AgentExportFolder(captureDir);
            }
            JObject captured;
            using (guard.SuspendForCapture(captureFolder))
                captured = (JObject)AgentCapture.Capture(app, request);
            if (ShouldTrim3dPadding(request))
                TryTrimAndUpdate(captured);
            return captured;
        }

        private static JObject HandleAgentException(AgentRunGuard guard, AgentException ex) {
            var rollbackFailure = ex.Code == "rollback_incomplete"
                ? ex.Message
                : ex.Details?["rollback_failure"]?.Value<string>();
            if (!string.IsNullOrEmpty(rollbackFailure))
                guard.MarkCaptureRollbackFailed(rollbackFailure);
            return Error(ex.Code, ex.Message, ex.Code == "rollback_incomplete" ? null : rollbackFailure);
        }

        private static JObject HandleUnexpectedException(AgentRunGuard guard, Exception ex) {
            var rollbackFailure = AgentCaptureGroup.RollbackFailureOf(ex);
            if (!string.IsNullOrEmpty(rollbackFailure))
                guard.MarkCaptureRollbackFailed(rollbackFailure);
            return Error("preview_capture_failed", ex.Message, rollbackFailure);
        }

        private static bool ShouldTrim3dPadding(AgentCapture.Request request) {
            return request.Mode == "export"
                && string.Equals(request.View, "3d", StringComparison.OrdinalIgnoreCase)
                && request.Eye == null
                && request.Section == null;
        }

        private static JObject BuildCaptureParams(
            UIApplication app, Document doc, AgentRunGuard guard, AgentPreviewCaptureOptions options, out string skipReason) {
            skipReason = null;
            if (options.IsAuto)
                return BuildAutoParams(app, doc, guard, options, out skipReason);
            var changedIds = options.UseChangedElements
                ? AgentPreviewCaptureOptions.ModelIdsToFrame(DescribeChanged(doc, guard.Changes))
                : null;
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
            var uidoc = app.ActiveUIDocument;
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

        internal static List<PreviewElementInfo> DescribeChanged(Document doc, AgentChangeSet changes) {
            var addedSet = new HashSet<ElementId>(changes.Added);
            var list = new List<PreviewElementInfo>();
            foreach (var id in changes.Touched) {
                if (list.Count >= AgentPreviewCaptureOptions.MaxElements)
                    break;
                var element = doc.GetElement(id);
                if (element != null)
                    list.Add(DescribeElement(doc, element, addedSet.Contains(id)));
            }
            return list;
        }

        private static PreviewElementInfo DescribeElement(Document doc, Element element, bool isAdded) {
            var sheet = element as ViewSheet;
            var view = element as View;
            var ownerView = OwnerViewOf(doc, element);
            var isModel3D = IsModel3D(element);
            var bb = isModel3D ? TryModelBox(element) : null;
            return new PreviewElementInfo {
                Id = AgentIds.ToValue(element.Id),
                IsAdded = isAdded,
                IsSheet = sheet != null && !sheet.IsTemplate,
                IsPrintableView = sheet == null && IsPrintable(view),
                PrintableOwnerViewId = IsPrintable(ownerView) ? (long?)AgentIds.ToValue(ownerView.Id) : null,
                IsModel3D = isModel3D,
                CategoryId = element.Category != null ? (long?)AgentIds.ToValue(element.Category.Id) : null,
                LevelId = isModel3D ? ResolveModelLevelId(element) : null,
                CenterX = bb != null ? (double?)((bb.Min.X + bb.Max.X) * 0.5) : null,
                CenterY = bb != null ? (double?)((bb.Min.Y + bb.Max.Y) * 0.5) : null,
                MinX = bb != null ? (double?)bb.Min.X : null,
                MinY = bb != null ? (double?)bb.Min.Y : null,
                MinZ = bb != null ? (double?)bb.Min.Z : null,
                MaxX = bb != null ? (double?)bb.Max.X : null,
                MaxY = bb != null ? (double?)bb.Max.Y : null,
                MaxZ = bb != null ? (double?)bb.Max.Z : null,
            };
        }

        private static readonly BuiltInParameter[] LevelParameters = {
            BuiltInParameter.WALL_BASE_CONSTRAINT,
            BuiltInParameter.FAMILY_LEVEL_PARAM,
            BuiltInParameter.SCHEDULE_LEVEL_PARAM,
            BuiltInParameter.LEVEL_PARAM,
            BuiltInParameter.INSTANCE_SCHEDULE_ONLY_LEVEL_PARAM,
        };

        internal static long? ResolveModelLevelId(Element element) {
            if (element == null) return null;
            if (element.LevelId != null && element.LevelId != ElementId.InvalidElementId)
                return AgentIds.ToValue(element.LevelId);
            foreach (var bip in LevelParameters) {
                var id = element.get_Parameter(bip)?.AsElementId();
                if (id != null && id != ElementId.InvalidElementId)
                    return AgentIds.ToValue(id);
            }
            if (element is FamilyInstance fi && fi.Host != null && fi.Host.LevelId != null
                && fi.Host.LevelId != ElementId.InvalidElementId)
                return AgentIds.ToValue(fi.Host.LevelId);
            return null;
        }

        private static BoundingBoxXYZ TryModelBox(Element element) {
            try { return element.get_BoundingBox(null); }
            catch (Exception) { return null; }
        }

        private static View OwnerViewOf(Document doc, Element element) {
            if (element.OwnerViewId != null && element.OwnerViewId != ElementId.InvalidElementId)
                return doc.GetElement(element.OwnerViewId) as View;
            if (element is Viewport viewport && viewport.SheetId != null && viewport.SheetId != ElementId.InvalidElementId)
                return doc.GetElement(viewport.SheetId) as View;
            return null;
        }

        internal static bool IsPrintable(View view) {
            if (view == null || view.IsTemplate)
                return false;
            if (view is ViewSchedule schedule)
                return !schedule.IsTitleblockRevisionSchedule;
            return view.CanBePrinted;
        }

        internal static bool IsModel3DCandidate(Element element) {
            if (element is ElementType || element is View || element is CurveElement
                || element is ReferencePlane || element is SketchPlane
                || element is SpatialElement || element is RevitLinkInstance
                || element is Group)
                return false;
            if (element.OwnerViewId != null && element.OwnerViewId != ElementId.InvalidElementId)
                return false;
            if (element.Category == null || element.Category.CategoryType != CategoryType.Model)
                return false;
            return !NonFramingCategories.Contains(AgentIds.ToValue(element.Category.Id));
        }

        private static bool IsModel3D(Element element) {
            if (!IsModel3DCandidate(element))
                return false;
            try { return element.get_BoundingBox(null) != null; }
            catch (Exception) { return false; }
        }

        /// <remarks>
        /// Trimming is purely cosmetic; any GDI+ or I/O failure is swallowed so the untrimmed capture
        /// is still returned to the caller.
        /// </remarks>
        private static void TryTrimAndUpdate(JObject captured) {
            var path = captured?["path"]?.Value<string>();
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return;
            try {
                var trimmed = TryTrimWhiteBorder(path, out var w, out var h, out var isBlank);
                if (isBlank)
                    captured["blank"] = true;
                if (!trimmed)
                    return;
                captured["width"] = w;
                captured["height"] = h;
                if (captured["image_base64"] != null)
                    captured["image_base64"] = Convert.ToBase64String(File.ReadAllBytes(path));
            }
            catch (Exception) {
            }
        }

        /// <remarks>
        /// Revit's 3D FitToPage export includes unclipped extents of section-box-cut walls,
        /// leaving tall pure-white bands; trimming empty white margin keeps the preview tight.
        /// </remarks>
        internal static bool TryTrimWhiteBorder(string path, out int outW, out int outH, out bool isBlank) {
            outW = 0;
            outH = 0;
            isBlank = false;
            var temp = path + ".trim.png";
            try {
                System.Drawing.Rectangle crop;
                using (var src = new Bitmap(path)) {
                    if (!TryFindCrop(src, out crop, out isBlank))
                        return false;
                    using (var dst = src.Clone(crop, src.PixelFormat))
                        dst.Save(temp, ImageFormat.Png);
                }
                File.Replace(temp, path, null);
                outW = crop.Width;
                outH = crop.Height;
                return true;
            }
            finally {
                TryDeleteFile(temp);
            }
        }

        private static bool TryFindCrop(Bitmap bmp, out System.Drawing.Rectangle crop, out bool isBlank) {
            var rect = new System.Drawing.Rectangle(0, 0, bmp.Width, bmp.Height);
            var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            int minX = bmp.Width, minY = bmp.Height, maxX = -1, maxY = -1;
            try {
                var row = new byte[bmp.Width * 3];
                for (int y = 0; y < bmp.Height; y++) {
                    Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), row, 0, row.Length);
                    AgentPreviewTrimMath.ScanRow(row, bmp.Width, y, ref minX, ref minY, ref maxX, ref maxY);
                }
            }
            finally { bmp.UnlockBits(data); }
            var shouldCrop = AgentPreviewTrimMath.TryComputeCrop(
                minX, minY, maxX, maxY, bmp.Width, bmp.Height,
                out var x, out var cy, out var cw, out var ch, out isBlank);
            crop = shouldCrop ? new System.Drawing.Rectangle(x, cy, cw, ch) : System.Drawing.Rectangle.Empty;
            return shouldCrop;
        }

        private static void TryDeleteFile(string path) {
            try {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception) { }
        }

        private static JObject Skipped(string reason) => new JObject { ["skipped"] = reason };

        private static JObject Error(string type, string message, string rollbackFailure = null) {
            var error = new JObject { ["type"] = type, ["message"] = message };
            if (!string.IsNullOrEmpty(rollbackFailure))
                error["rollback_failure"] = rollbackFailure;
            return new JObject { ["error"] = error };
        }
    }
}
