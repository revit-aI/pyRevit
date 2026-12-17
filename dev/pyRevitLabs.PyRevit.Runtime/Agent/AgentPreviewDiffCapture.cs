using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

using pyRevitLabs.Json;
using pyRevitLabs.Json.Linq;

namespace PyRevitLabs.PyRevit.Runtime.Agent {
    internal sealed class PendingDiffCapture {
        public JObject PrimaryCapture { get; set; }
        public string PrimaryAnchorPath { get; set; }
        public string DocumentTitle { get; set; }
        public List<PreviewDiffTarget> Targets { get; } = new List<PreviewDiffTarget>();
        public List<long> AddedIds { get; set; }
        public List<long> ModifiedIds { get; set; }
        public List<long> DeletedIds { get; set; }
    }

    /// <summary>
    /// Orchestrates paired Before/After vector PDF and framed shaded 3D PNG captures across ranked
    /// impacted views/sheets around <see cref="AgentRunGuard.RollBack"/> and writes the local
    /// <c>.diff.json</c> sidecar.
    /// </summary>
    internal static class AgentPreviewDiffCapture {
        private const int MaxIndexedAnnotations = 100000;
        private const int MaxIndexedModelBoxes = 25000;
        private const int AfterExportBudgetMs = 4000;
        private const int TotalBeforeBudgetMs = 5000;
        private const int MaxMetadataElements = 200;

        public static PreRunViewIndex SnapshotBeforeRun(Document doc) {
            var index = new PreRunViewIndex();
            if (doc == null) return index;
            try {
                IndexViewsAndSheets(doc, index.Views, index.ViewToSheets);
                IndexElementsBeforeRun(doc, index);
            }
            catch (Exception) {
            }
            return index;
        }

        public static PendingDiffCapture CaptureAfter(
            UIApplication app, Document doc, AgentRunGuard guard, AgentPreviewCaptureOptions options,
            PreRunViewIndex preIndex, AgentExportFolder captureFolder) {
            if (doc == null || doc.IsReadOnly || !guard.HasOpenGroup)
                return null;
            try {
                return RunAfterCapture(app, doc, guard, options, preIndex, captureFolder);
            }
            catch (AgentException ex) {
                var failure = ex.Code == "rollback_incomplete"
                    ? ex.Message
                    : ex.Details?["rollback_failure"]?.Value<string>();
                if (!string.IsNullOrEmpty(failure))
                    guard.MarkCaptureRollbackFailed(failure);
                return null;
            }
            catch (Exception ex) {
                var failure = AgentCaptureGroup.RollbackFailureOf(ex);
                if (!string.IsNullOrEmpty(failure))
                    guard.MarkCaptureRollbackFailed(failure);
                return null;
            }
        }

        public static void CompleteBeforeAndWriteSidecar(Document doc, PendingDiffCapture pending) {
            if (doc == null || pending == null || string.IsNullOrEmpty(pending.PrimaryAnchorPath))
                return;
            if (!string.Equals(doc.Title, pending.DocumentTitle, StringComparison.Ordinal))
                return;
            var sw = Stopwatch.StartNew();
            var dir = AgentPaths.CapturesDir;
            Directory.CreateDirectory(dir);
            for (int i = 0; i < pending.Targets.Count; i++) {
                var target = pending.Targets[i];
                var primaryDone = !string.IsNullOrEmpty(pending.Targets[0].BeforePdf)
                    || !string.IsNullOrEmpty(pending.Targets[0].BeforeImage);
                if (i > 1 && sw.ElapsedMilliseconds > TotalBeforeBudgetMs && primaryDone)
                    break;
                CaptureBeforeForTarget(doc, target, dir, pending);
            }
            WriteSidecarAtomic(pending.PrimaryAnchorPath, pending.Targets);
        }

        private static PendingDiffCapture RunAfterCapture(
            UIApplication app, Document doc, AgentRunGuard guard, AgentPreviewCaptureOptions options,
            PreRunViewIndex preIndex, AgentExportFolder captureFolder) {
            var afterViews = new Dictionary<long, PreRunViewMeta>();
            var afterHosts = new Dictionary<long, List<long>>();
            IndexViewsAndSheets(doc, afterViews, afterHosts);
            var rankInput = BuildRankInput(app, doc, guard, options, preIndex, afterViews, afterHosts);
            var targets = AgentPreviewDiffPlanner.RankTargets(rankInput);
            if (ShouldIncludeShaded3D(options, rankInput.AfterChanged, rankInput.DeletedIds, preIndex)) {
                var frame3D = Compute3DFrame(doc, rankInput.AfterChanged, rankInput.DeletedIds, preIndex, options);
                AgentPreviewDiffPlanner.AppendShaded3DTarget(targets, frame3D, options.MaxViews);
            }
            if (targets.Count == 0)
                return null;
            return ExportAfterTargets(app, doc, guard, options, preIndex, captureFolder, targets, rankInput.AfterChanged);
        }

        private static bool ShouldIncludeShaded3D(
            AgentPreviewCaptureOptions options,
            IReadOnlyList<PreviewElementInfo> afterChanged,
            IReadOnlyList<long> deletedIds,
            PreRunViewIndex preIndex) {
            if (IsExplicitIsometric3D(options)) {
                if (options.ExplicitElements != null)
                    return true;
                if (afterChanged != null && AgentPreviewCaptureOptions.ModelIdsToFrame(afterChanged).Count > 0)
                    return true;
                return Deleted3DIds(deletedIds, preIndex).Count > 0;
            }
            if (!options.IsAuto)
                return false;
            if (options.ExplicitElements != null)
                return true;
            return AgentPreviewDiffPlanner.HasPrimaryModelChange(afterChanged, deletedIds, preIndex);
        }

        private static bool IsExplicitIsometric3D(AgentPreviewCaptureOptions options) =>
            string.Equals(options.View, "3d", StringComparison.OrdinalIgnoreCase)
            && options.Raw?["eye"] == null
            && options.Raw?["section"] == null;

        private static PreviewDiff3DFrame Compute3DFrame(
            Document doc,
            IReadOnlyList<PreviewElementInfo> afterChanged,
            IReadOnlyList<long> deletedIds,
            PreRunViewIndex preIndex,
            AgentPreviewCaptureOptions options) {
            var ids = Resolve3DElementIds(afterChanged, deletedIds, preIndex, options);
            if (ids.Count == 0) return null;
            var bounds = ComputeCombined3DBounds(doc, ids, preIndex);
            if (bounds == null) return null;
            var direction = options.Raw?["direction"]?.Value<string>() ?? "southeast";
            var width = options.Raw?["width"]?.Value<int?>() ?? 1280;
            var detailLevel = options.Raw?["detail_level"]?.Value<string>();
            var displayStyle = options.Raw?["display_style"]?.Value<string>();
            return AgentPreviewDiffMath.ComputePadded3DFrame(
                bounds.MinX, bounds.MinY, bounds.MinZ, bounds.MaxX, bounds.MaxY, bounds.MaxZ,
                direction, width, detailLevel, displayStyle);
        }

        private static PreRunBox ComputeCombined3DBounds(
            Document doc, IReadOnlyList<long> ids, PreRunViewIndex preIndex) {
            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            var any = false;
            foreach (var rawId in ids) {
                if (TryWorldBox(doc.GetElement(AgentIds.FromValue(rawId))) is BoundingBoxXYZ post) {
                    ExpandBounds(ref any, ref minX, ref minY, ref minZ, ref maxX, ref maxY, ref maxZ,
                        post.Min.X, post.Min.Y, post.Min.Z, post.Max.X, post.Max.Y, post.Max.Z);
                }
                if (preIndex != null && preIndex.ElementToWorldBox.TryGetValue(rawId, out var pre)) {
                    ExpandBounds(ref any, ref minX, ref minY, ref minZ, ref maxX, ref maxY, ref maxZ,
                        pre.MinX, pre.MinY, pre.MinZ, pre.MaxX, pre.MaxY, pre.MaxZ);
                }
            }
            return any ? new PreRunBox { MinX = minX, MinY = minY, MinZ = minZ, MaxX = maxX, MaxY = maxY, MaxZ = maxZ } : null;
        }

        private static void ExpandBounds(
            ref bool any,
            ref double minX, ref double minY, ref double minZ,
            ref double maxX, ref double maxY, ref double maxZ,
            double x0, double y0, double z0, double x1, double y1, double z1) {
            any = true;
            if (x0 < minX) minX = x0;
            if (y0 < minY) minY = y0;
            if (z0 < minZ) minZ = z0;
            if (x1 > maxX) maxX = x1;
            if (y1 > maxY) maxY = y1;
            if (z1 > maxZ) maxZ = z1;
        }

        private static List<long> Resolve3DElementIds(
            IReadOnlyList<PreviewElementInfo> afterChanged,
            IReadOnlyList<long> deletedIds,
            PreRunViewIndex preIndex,
            AgentPreviewCaptureOptions options) {
            if (options.ExplicitElements != null)
                return options.ExplicitElements.Values<long>().Distinct().ToList();
            var primary = afterChanged?
                .Where(e => e.IsModel3D && (e.IsAdded || AgentPreviewDiffPlanner.HasGeometryMoved(e, preIndex)))
                .Select(e => e.Id)
                .ToList() ?? new List<long>();
            var deleted = Deleted3DIds(deletedIds, preIndex);
            if (primary.Count > 0 || deleted.Count > 0)
                return primary.Concat(deleted).Distinct().ToList();
            return afterChanged?.Where(e => e.IsModel3D).Select(e => e.Id).Distinct().ToList()
                ?? new List<long>();
        }

        private static List<long> Deleted3DIds(IReadOnlyList<long> deletedIds, PreRunViewIndex preIndex) {
            if (deletedIds == null || preIndex == null || preIndex.ElementToWorldBox.Count == 0)
                return new List<long>();
            return deletedIds.Where(id => preIndex.ElementToWorldBox.ContainsKey(id)).Distinct().ToList();
        }

        private static BoundingBoxXYZ TryWorldBox(Element el) {
            if (el == null) return null;
            try { return el.get_BoundingBox(null); }
            catch (Exception) { return null; }
        }

        private static DiffRankInput BuildRankInput(
            UIApplication app, Document doc, AgentRunGuard guard, AgentPreviewCaptureOptions options,
            PreRunViewIndex preIndex, Dictionary<long, PreRunViewMeta> afterViews, Dictionary<long, List<long>> afterHosts) {
            var active = app.ActiveUIDocument?.ActiveView;
            return new DiffRankInput {
                ExplicitViewSelector = options.IsAuto ? null : options.View,
                ExplicitViewId = ResolveExplicitViewId(app, doc, options),
                ActiveViewId = active != null ? (long?)AgentIds.ToValue(active.Id) : null,
                ActiveViewPrintable = AgentPreviewCapture.IsPrintable(active),
                AfterChanged = AgentPreviewCapture.DescribeChanged(doc, guard.Changes),
                DeletedIds = guard.Changes.DeletedIds.Select(AgentIds.ToValue).ToList(),
                PreIndex = preIndex,
                AfterViews = afterViews,
                AfterViewToSheets = afterHosts,
                MaxViews = options.MaxViews,
            };
        }

        private static long? ResolveExplicitViewId(UIApplication app, Document doc, AgentPreviewCaptureOptions options) {
            if (options.IsAuto || string.Equals(options.View, "3d", StringComparison.OrdinalIgnoreCase))
                return null;
            try {
                var v = AgentCapture.ResolveView(doc, app.ActiveUIDocument, options.View);
                return v != null ? (long?)AgentIds.ToValue(v.Id) : null;
            }
            catch (Exception) {
                return null;
            }
        }

        private static PendingDiffCapture ExportAfterTargets(
            UIApplication app, Document doc, AgentRunGuard guard, AgentPreviewCaptureOptions options,
            PreRunViewIndex preIndex, AgentExportFolder captureFolder, List<PreviewDiffTarget> targets,
            IReadOnlyList<PreviewElementInfo> afterChanged) {
            var dir = AgentPaths.CapturesDir;
            Directory.CreateDirectory(dir);
            var folder = captureFolder ?? new AgentExportFolder(dir);
            var pending = new PendingDiffCapture {
                DocumentTitle = doc.Title,
                AddedIds = guard.Changes.AddedIds.Select(AgentIds.ToValue).ToList(),
                ModifiedIds = OrderModifiedIds(guard.Changes.ModifiedIds, afterChanged, guard.Changes.DeletedIds, preIndex),
                DeletedIds = guard.Changes.DeletedIds.Select(AgentIds.ToValue).ToList(),
            };
            var sw = Stopwatch.StartNew();
            using (guard.SuspendForCapture(folder)) {
                for (int i = 0; i < targets.Count; i++) {
                    if (i > 1 && sw.ElapsedMilliseconds > AfterExportBudgetMs) break;
                    ExportOneAfter(doc, targets[i], i == 0, dir, preIndex, pending);
                }
            }
            return pending.PrimaryCapture != null ? pending : null;
        }

        private static List<long> OrderModifiedIds(
            IReadOnlyList<ElementId> rawModified,
            IReadOnlyList<PreviewElementInfo> afterChanged,
            IReadOnlyList<ElementId> deletedIds,
            PreRunViewIndex preIndex) {
            var infoList = afterChanged ?? Array.Empty<PreviewElementInfo>();
            var deletedRaw = deletedIds?.Select(AgentIds.ToValue).ToList() ?? new List<long>();
            var hasPrimary = AgentPreviewDiffPlanner.HasPrimaryModelChange(infoList, deletedRaw, preIndex);
            var infoById = new Dictionary<long, PreviewElementInfo>();
            foreach (var info in infoList)
                infoById[info.Id] = info;
            var moved = new HashSet<long>(
                infoList
                .Where(e => !e.IsAdded && AgentPreviewDiffPlanner.HasGeometryMoved(e, preIndex))
                .Select(e => e.Id));
            return rawModified
                .Select(AgentIds.ToValue)
                .Where(id => !infoById.TryGetValue(id, out var info)
                    || !AgentPreviewDiffPlanner.IsCascadeNoise(info, preIndex, hasPrimary))
                .OrderByDescending(id => moved.Contains(id))
                .ToList();
        }

        private static void ExportOneAfter(
            Document doc, PreviewDiffTarget target, bool isPrimary, string dir,
            PreRunViewIndex preIndex, PendingDiffCapture pending) {
            if (target.IsShaded3D) {
                ExportShaded3DAfter(doc, target, isPrimary, dir, pending);
                return;
            }
            var view = LookupLiveView(doc, target.ViewId);
            if (view == null || !AgentPreviewCapture.IsPrintable(view)) return;
            target.Frame = ComputeFrame(doc, view, preIndex);
            var stem = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            var pdfPath = AgentCapture.ExportFramedVectorPdf(doc, view, dir, stem, target.Frame);
            if (string.IsNullOrEmpty(pdfPath)) return;
            target.AfterPdf = pdfPath;
            CollectElementMetadata(doc, view, target, pending.AddedIds, "added", isBefore: false);
            CollectElementMetadata(doc, view, target, pending.ModifiedIds, "modified", isBefore: false);
            if (isPrimary) {
                var pngPath = ExportPrimaryPng(doc, view, dir, stem);
                if (pngPath == null) return;
                pending.PrimaryAnchorPath = pdfPath;
                pending.PrimaryCapture = BuildPrimaryCaptureJson(view, pngPath, pdfPath);
            }
            pending.Targets.Add(target);
        }

        private static void ExportShaded3DAfter(
            Document doc, PreviewDiffTarget target, bool isPrimary, string dir, PendingDiffCapture pending) {
            var stem = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) + "-3d";
            var pngPath = AgentCapture.ExportFramed3DPng(doc, dir, stem, target.Frame3D);
            if (string.IsNullOrEmpty(pngPath)) return;
            AgentCapture.ScaleDown(pngPath, target.Frame3D.Width, out var w, out var h);
            var pdfPath = target.Frame3D.IsVectorStyle ? AgentPreviewPdfPolicy.FindExportedPdf(dir, stem) : null;
            if (!string.IsNullOrEmpty(pdfPath))
                target.AfterPdf = pdfPath;
            else
                target.AfterImage = pngPath;
            if (isPrimary) {
                pending.PrimaryAnchorPath = !string.IsNullOrEmpty(pdfPath) ? pdfPath : pngPath;
                pending.PrimaryCapture = BuildPrimary3DCaptureJson(target.Frame3D, pngPath, pdfPath, w, h);
            }
            pending.Targets.Add(target);
        }

        private static JObject BuildPrimary3DCaptureJson(
            PreviewDiff3DFrame frame, string pngPath, string pdfPath, int width, int height) {
            var result = new JObject {
                ["mode"] = "export",
                ["view"] = new JObject {
                    ["name"] = "temporary isometric 3D view",
                    ["type"] = "ThreeD",
                    ["direction"] = frame.Direction,
                },
                ["path"] = pngPath,
                ["width"] = width,
                ["height"] = height,
                ["image_base64"] = Convert.ToBase64String(File.ReadAllBytes(pngPath)),
            };
            if (!string.IsNullOrEmpty(pdfPath))
                result["pdf_path"] = pdfPath;
            if (!string.IsNullOrEmpty(frame.DetailLevel))
                result["detail_level"] = frame.DetailLevel;
            if (!string.IsNullOrEmpty(frame.DisplayStyle))
                result["display_style"] = frame.DisplayStyle;
            return result;
        }

        private static string ExportPrimaryPng(Document doc, View view, string dir, string stem) {
            try {
                if (view is ViewSchedule schedule) {
                    var req = AgentCapture.Parse(new JObject { ["view"] = AgentIds.ToValue(schedule.Id).ToString(), ["mode"] = "export" });
                    return AgentCapture.ExportPng(doc, view, dir, stem, req.Width);
                }
                return AgentCapture.ExportPng(doc, view, dir, stem, 1600);
            }
            catch (Exception) {
                return null;
            }
        }

        private static JObject BuildPrimaryCaptureJson(View view, string pngPath, string pdfPath) {
            AgentCapture.ScaleDown(pngPath, 1600, out var w, out var h);
            return new JObject {
                ["mode"] = "export",
                ["view"] = new JObject {
                    ["id"] = AgentIds.ToValue(view.Id),
                    ["name"] = view.Name,
                    ["type"] = view.ViewType.ToString(),
                },
                ["path"] = pngPath,
                ["pdf_path"] = pdfPath,
                ["width"] = w,
                ["height"] = h,
                ["image_base64"] = Convert.ToBase64String(File.ReadAllBytes(pngPath)),
            };
        }

        private static void CaptureBeforeForTarget(
            Document doc, PreviewDiffTarget target, string dir, PendingDiffCapture pending) {
            if (target.IsShaded3D) {
                var stem3d = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) + "-3d-before";
                var pngPath = AgentCapture.ExportFramed3DPng(doc, dir, stem3d, target.Frame3D);
                if (!string.IsNullOrEmpty(pngPath)) {
                    AgentCapture.ScaleDown(pngPath, target.Frame3D.Width, out _, out _);
                    var pdf3d = target.Frame3D.IsVectorStyle ? AgentPreviewPdfPolicy.FindExportedPdf(dir, stem3d) : null;
                    if (!string.IsNullOrEmpty(pdf3d))
                        target.BeforePdf = pdf3d;
                    else
                        target.BeforeImage = pngPath;
                }
                return;
            }
            var view = LookupLiveView(doc, target.ViewId);
            if (view == null || !AgentPreviewCapture.IsPrintable(view)) return;
            var stem = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) + "-before";
            var pdfPath = AgentCapture.ExportFramedVectorPdf(doc, view, dir, stem, target.Frame);
            if (!string.IsNullOrEmpty(pdfPath))
                target.BeforePdf = pdfPath;
            CollectElementMetadata(doc, view, target, pending.DeletedIds, "removed", isBefore: true);
            CollectElementMetadata(doc, view, target, pending.ModifiedIds, "modified", isBefore: true);
        }

        private static PreviewDiffFrame ComputeFrame(Document doc, View view, PreRunViewIndex preIndex) {
            if (view is ViewSheet sheet)
                return ComputeSheetFrame(doc, sheet);
            if (view is ViewSchedule)
                return null;
            PreRunViewMeta pre = null;
            preIndex?.Views.TryGetValue(AgentIds.ToValue(view.Id), out pre);
            return ComputeStandaloneFrame(view, pre);
        }

        private static PreviewDiffFrame ComputeSheetFrame(Document doc, ViewSheet sheet) {
            var tb = new FilteredElementCollector(doc, sheet.Id)
                .OfCategory(BuiltInCategory.OST_TitleBlocks)
                .WhereElementIsNotElementType()
                .FirstOrDefault();
            var bb = tb?.get_BoundingBox(sheet);
            if (bb != null)
                return AgentPreviewDiffMath.ComputeSheetFrame(bb.Min.X, bb.Min.Y, bb.Max.X, bb.Max.Y);
            var outline = sheet.Outline;
            return AgentPreviewDiffMath.ComputeSheetFrame(outline.Min.U, outline.Min.V, outline.Max.U, outline.Max.V);
        }

        private static PreviewDiffFrame ComputeStandaloneFrame(View view, PreRunViewMeta pre) {
            var cb = view.CropBox;
            if (cb == null) return null;
            var split = IsSplitCrop(view);
            var minX = cb.Min.X;
            var minY = cb.Min.Y;
            var maxX = cb.Max.X;
            var maxY = cb.Max.Y;
            if (pre != null && pre.CropMaxX > pre.CropMinX && pre.CropMaxY > pre.CropMinY) {
                minX = Math.Min(minX, pre.CropMinX);
                minY = Math.Min(minY, pre.CropMinY);
                maxX = Math.Max(maxX, pre.CropMaxX);
                maxY = Math.Max(maxY, pre.CropMaxY);
            }
            var canLockCrop = !split && !(view is View3D);
            return AgentPreviewDiffMath.ComputeStandaloneFrame(minX, minY, maxX, maxY, view.Scale, canLockCrop);
        }

        private static bool IsSplitCrop(View view) {
            try {
                var mgr = view.GetCropRegionShapeManager();
                return mgr != null && (mgr.Split || mgr.ShapeSet);
            }
            catch (Exception) {
                return true;
            }
        }

        private static void CollectElementMetadata(
            Document doc, View view, PreviewDiffTarget target, List<long> ids, string op, bool isBefore) {
            if (ids == null || ids.Count == 0) return;
            var byId = target.Changes.ToDictionary(c => c.ElementId);
            int count = 0;
            foreach (var rawId in ids) {
                if (++count > MaxMetadataElements) break;
                var el = doc.GetElement(AgentIds.FromValue(rawId));
                if (el == null || el.Category == null) continue;
                var rect = ProjectElementRect(doc, view, el, target.Frame);
                if (!byId.TryGetValue(rawId, out var change)) {
                    if (rect == null && !BelongsToView(doc, view, el)) continue;
                    change = new PreviewDiffChange {
                        ElementId = rawId,
                        Operation = op,
                        Category = el.Category?.Name ?? "",
                        Label = ElementLabel(el),
                    };
                    target.Changes.Add(change);
                    byId[rawId] = change;
                }
                if (isBefore && rect != null) change.BeforeRect = rect;
                if (!isBefore && rect != null) change.AfterRect = rect;
            }
        }

        private static bool BelongsToView(Document doc, View view, Element el) {
            if (el.OwnerViewId == view.Id) return true;
            if (view is ViewSheet sheet) {
                foreach (var vpId in sheet.GetAllViewports()) {
                    if (doc.GetElement(vpId) is Viewport vp && vp.ViewId == el.OwnerViewId)
                        return true;
                }
            }
            return false;
        }

        private static PreviewDiffRect ProjectElementRect(Document doc, View view, Element el, PreviewDiffFrame frame) {
#if REVIT2022_OR_GREATER && !REVIT2022
            if (frame == null) return null;
            try {
                if (view is ViewSheet sheet)
                    return ProjectOnSheet(doc, sheet, el, frame);
                return ProjectOnView(view, el, frame);
            }
            catch (Exception) {
                return null;
            }
#else
            return null;
#endif
        }

#if REVIT2022_OR_GREATER && !REVIT2022
        private static PreviewDiffRect ProjectOnView(View view, Element el, PreviewDiffFrame frame) {
            var bb = el.get_BoundingBox(view);
            if (bb == null) return null;
            var xforms = view.GetModelToProjectionTransforms();
            if (xforms == null || xforms.Count == 0) return null;
            var xform = xforms[0].GetModelToProjectionTransform();
            return ProjectTransformedBox(bb, p => xform.OfPoint(p), frame);
        }

        private static PreviewDiffRect ProjectOnSheet(Document doc, ViewSheet sheet, Element el, PreviewDiffFrame frame) {
            if (el.OwnerViewId == sheet.Id) {
                var sbb = el.get_BoundingBox(sheet);
                return sbb == null ? null : AgentPreviewDiffMath.ProjectToNormalized(sbb.Min.X, sbb.Min.Y, sbb.Max.X, sbb.Max.Y, frame);
            }
            foreach (var vpId in sheet.GetAllViewports()) {
                if (!(doc.GetElement(vpId) is Viewport vp)) continue;
                if (!(doc.GetElement(vp.ViewId) is View vpView)) continue;
                if (!IsViewportEligibleForElement(vpView, el)) continue;
                var bb = el.get_BoundingBox(vpView);
                if (bb == null) continue;
                var xforms = vpView.GetModelToProjectionTransforms();
                if (xforms == null || xforms.Count == 0) continue;
                var toProj = xforms[0].GetModelToProjectionTransform();
                var toSheet = vp.GetProjectionToSheetTransform();
                var vpOutline = vp.GetBoxOutline();
                var rect = ProjectTransformedBox(bb, p => toSheet.OfPoint(toProj.OfPoint(p)), frame, vpOutline);
                if (rect != null) return rect;
            }
            return null;
        }

        private static bool IsViewportEligibleForElement(View vpView, Element el) {
            if (el.OwnerViewId != null && el.OwnerViewId != ElementId.InvalidElementId)
                return el.OwnerViewId == vpView.Id;
            if (vpView is ViewPlan vpPlan && vpPlan.GenLevel != null) {
                var elLevel = AgentPreviewCapture.ResolveModelLevelId(el);
                if (elLevel.HasValue && elLevel.Value != AgentIds.ToValue(vpPlan.GenLevel.Id))
                    return false;
            }
            return true;
        }

        private static PreviewDiffRect ProjectTransformedBox(
            BoundingBoxXYZ bb, Func<XYZ, XYZ> map, PreviewDiffFrame frame, Outline clipOutline = null) {
            var tr = bb.Transform ?? Transform.Identity;
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (var cx in new[] { bb.Min.X, bb.Max.X })
            foreach (var cy in new[] { bb.Min.Y, bb.Max.Y })
            foreach (var cz in new[] { bb.Min.Z, bb.Max.Z }) {
                var p = map(tr.OfPoint(new XYZ(cx, cy, cz)));
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
            }
            if (clipOutline != null) {
                minX = Math.Max(minX, clipOutline.MinimumPoint.X);
                minY = Math.Max(minY, clipOutline.MinimumPoint.Y);
                maxX = Math.Min(maxX, clipOutline.MaximumPoint.X);
                maxY = Math.Min(maxY, clipOutline.MaximumPoint.Y);
                if (maxX <= minX || maxY <= minY) return null;
            }
            return AgentPreviewDiffMath.ProjectToNormalized(minX, minY, maxX, maxY, frame);
        }
#endif

        private static string ElementLabel(Element el) {
            var mark = el.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString()?.Trim();
            if (!string.IsNullOrEmpty(mark)) return mark;
            var num = el.get_Parameter(BuiltInParameter.ROOM_NUMBER)?.AsString()?.Trim();
            if (!string.IsNullOrEmpty(num)) return num;
            if (!string.IsNullOrWhiteSpace(el.Name)) return el.Name.Trim();
            return el.Category?.Name ?? $"Element {AgentIds.ToValue(el.Id)}";
        }

        private static void IndexViewsAndSheets(
            Document doc, Dictionary<long, PreRunViewMeta> views, Dictionary<long, List<long>> viewToSheets) {
            foreach (var view in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()) {
                if (view.IsTemplate) continue;
                var meta = BuildViewMeta(doc, view);
                views[meta.ViewId] = meta;
            }
            foreach (var vp in new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>())
                AddHost(viewToSheets, AgentIds.ToValue(vp.ViewId), AgentIds.ToValue(vp.SheetId));
            foreach (var si in new FilteredElementCollector(doc).OfClass(typeof(ScheduleSheetInstance)).Cast<ScheduleSheetInstance>())
                AddHost(viewToSheets, AgentIds.ToValue(si.ScheduleId), AgentIds.ToValue(si.OwnerViewId));
        }

        private static PreRunViewMeta BuildViewMeta(Document doc, View view) {
            var sheet = view as ViewSheet;
            var plan = view as ViewPlan;
            var schedule = view as ViewSchedule;
            var cb = TryCropBox(view);
            var level = plan?.GenLevel;
            var meta = new PreRunViewMeta {
                ViewId = AgentIds.ToValue(view.Id),
                Name = view.Name,
                SheetNumber = sheet?.SheetNumber,
                SheetCollectionName = ReadSheetCollectionName(doc, sheet),
                Kind = ViewKindName(view),
                Printable = AgentPreviewCapture.IsPrintable(view),
                IsSheet = sheet != null,
                IsSchedule = schedule != null,
                ScheduleCategoryId = ReadScheduleCategoryId(schedule),
                IsFloorPlan = view.ViewType == ViewType.FloorPlan,
                LevelId = level != null ? (long?)AgentIds.ToValue(level.Id) : null,
                CropActive = cb != null && view.CropBoxActive,
                CropSplit = cb != null && IsSplitCrop(view),
                Scale = view.Scale,
                CropMinX = cb?.Min.X ?? 0,
                CropMinY = cb?.Min.Y ?? 0,
                CropMaxX = cb?.Max.X ?? 0,
                CropMaxY = cb?.Max.Y ?? 0,
            };
            PopulateWorldCropBounds(meta, cb);
            return meta;
        }

        private static string ReadSheetCollectionName(Document doc, ViewSheet sheet) {
            if (doc == null || sheet == null) return null;
            try {
                var prop = typeof(ViewSheet).GetProperty("SheetCollectionId");
                if (prop == null) return null;
                var collId = prop.GetValue(sheet) as ElementId;
                if (collId == null || collId == ElementId.InvalidElementId) return null;
                var name = doc.GetElement(collId)?.Name?.Trim();
                return string.IsNullOrEmpty(name) ? null : name;
            }
            catch (Exception) {
                return null;
            }
        }

        private static long? ReadScheduleCategoryId(ViewSchedule schedule) {
            if (schedule == null) return null;
            try {
                var catId = schedule.Definition?.CategoryId;
                if (catId == null || catId == ElementId.InvalidElementId) return null;
                return AgentIds.ToValue(catId);
            }
            catch (Exception) {
                return null;
            }
        }

        private static void PopulateWorldCropBounds(PreRunViewMeta meta, BoundingBoxXYZ cb) {
            if (cb == null) return;
            var tr = cb.Transform ?? Transform.Identity;
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            foreach (var x in new[] { cb.Min.X, cb.Max.X })
            foreach (var y in new[] { cb.Min.Y, cb.Max.Y })
            foreach (var z in new[] { cb.Min.Z, cb.Max.Z }) {
                var p = tr.OfPoint(new XYZ(x, y, z));
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
            }
            meta.HasWorldBounds = maxX > minX && maxY > minY;
            meta.WorldMinX = minX;
            meta.WorldMinY = minY;
            meta.WorldMaxX = maxX;
            meta.WorldMaxY = maxY;
        }

        private static BoundingBoxXYZ TryCropBox(View view) {
            if (view is ViewSheet || view is ViewSchedule) return null;
            try { return view.CropBox; }
            catch (Exception) { return null; }
        }

        private static string ViewKindName(View view) {
            if (view is ViewSheet) return "sheet";
            if (view is ViewSchedule) return "schedule";
            if (view is ViewPlan) return "plan";
            if (view is ViewSection) return view.ViewType == ViewType.Elevation ? "elevation" : "section";
            if (view is View3D) return "3d";
            return "view";
        }

        private static void IndexElementsBeforeRun(Document doc, PreRunViewIndex index) {
            int seen = 0;
            int boxed = 0;
            foreach (var el in new FilteredElementCollector(doc).WhereElementIsNotElementType()) {
                var owner = el.OwnerViewId;
                if (owner != null && owner != ElementId.InvalidElementId) {
                    index.ElementToOwnerView[AgentIds.ToValue(el.Id)] = AgentIds.ToValue(owner);
                }
                else {
                    IndexPreRunModelElement(el, index, ref boxed);
                }
                if (++seen >= MaxIndexedAnnotations) break;
            }
        }

        private static void IndexPreRunModelElement(Element el, PreRunViewIndex index, ref int boxed) {
            var id = AgentIds.ToValue(el.Id);
            if (el.Category != null)
                index.ElementToCategoryId[id] = AgentIds.ToValue(el.Category.Id);
            var levelId = AgentPreviewCapture.ResolveModelLevelId(el);
            if (levelId.HasValue)
                index.ElementToLevel[id] = levelId.Value;
            if (boxed >= MaxIndexedModelBoxes || !AgentPreviewCapture.IsModel3DCandidate(el))
                return;
            var bb = TryWorldBox(el);
            if (bb == null) return;
            index.ElementToWorldBox[id] = new PreRunBox {
                MinX = bb.Min.X, MinY = bb.Min.Y, MinZ = bb.Min.Z,
                MaxX = bb.Max.X, MaxY = bb.Max.Y, MaxZ = bb.Max.Z,
            };
            boxed++;
        }

        private static void AddHost(Dictionary<long, List<long>> map, long viewId, long sheetId) {
            if (!map.TryGetValue(viewId, out var list)) {
                list = new List<long>();
                map[viewId] = list;
            }
            if (!list.Contains(sheetId)) list.Add(sheetId);
        }

        private static View LookupLiveView(Document doc, long? viewId) {
            if (!viewId.HasValue) return null;
            try { return doc.GetElement(AgentIds.FromValue(viewId.Value)) as View; }
            catch (Exception) { return null; }
        }

        private static void WriteSidecarAtomic(string primaryPdfPath, List<PreviewDiffTarget> targets) {
            var sidecarPath = AgentPreviewDiffMath.SidecarPathFor(primaryPdfPath);
            if (string.IsNullOrEmpty(sidecarPath)) return;
            var temp = sidecarPath + ".tmp";
            try {
                var json = AgentPreviewDiffMath.BuildSidecarJson(0, targets).ToString(Formatting.None);
                File.WriteAllText(temp, json, new UTF8Encoding(false));
                if (File.Exists(sidecarPath)) File.Replace(temp, sidecarPath, null);
                else File.Move(temp, sidecarPath);
            }
            catch (Exception) {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception) { }
            }
        }
    }
}
