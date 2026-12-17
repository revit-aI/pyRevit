using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using PyRevitLabs.PyRevit.Runtime.Agent;
using pyRevitLabs.Json.Linq;

namespace PyRevitLabs.PyRevit.Runtime.Agent.Tests {
    [Trait("Environment", "HostFree")]
    [Trait("Level", "Unit")]
    public sealed class AgentPreviewCaptureTests {
        [Fact]
        public void EmptyObjectDefaultsToAutoExportWithChangedElements() {
            var options = AgentPreviewCaptureOptions.Parse(new JObject());

            Assert.NotNull(options);
            Assert.True(options.IsAuto);
            Assert.Equal("export", options.Mode);
            Assert.True(options.UseChangedElements);
            Assert.Null(options.ExplicitElements);
        }

        [Fact]
        public void InvalidPayloadsAndIncompatibleCombinationsAreRefused() {
            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JValue("auto")));
            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JObject { ["mode"] = "screen" }));
            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JObject { ["mode"] = 123 }));
            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JObject { ["view"] = 123 }));
            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JObject { ["elements"] = "all" }));
            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JObject { ["elements"] = 42 }));
            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JObject { ["elements"] = new JArray() }));
            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JObject { ["mode"] = "viewport" }));
            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JObject { ["mode"] = "viewport", ["view"] = "3d" }));
            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JObject { ["view_type"] = "FloorPlan" }));
            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JObject { ["view"] = "Level 1", ["view_type"] = "FloorPlan" }));
            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JObject { ["eye"] = new JArray(0, 0, 10) }));
            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JObject { ["section"] = new JObject() }));
        }

        [Fact]
        public void ViewportModeAllowsExplicitNamedOrActiveViewsAndOverLimitElementsFail() {
            var named = AgentPreviewCaptureOptions.Parse(new JObject { ["mode"] = "viewport", ["view"] = "Level 1" });
            var active = AgentPreviewCaptureOptions.Parse(new JObject { ["mode"] = "viewport", ["view"] = "active" });
            Assert.Equal("viewport", named.Mode);
            Assert.Equal("active", active.View);

            var tooMany = new JArray(Enumerable.Range(1, AgentPreviewCaptureOptions.MaxElements + 1));
            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JObject { ["elements"] = tooMany }));
        }

        [Fact]
        public void ToCaptureParamsCarriesOptionsOverridesAndCapsResolvedElements() {
            var options = AgentPreviewCaptureOptions.Parse(new JObject {
                ["view"] = "3d",
                ["direction"] = "southwest",
                ["width"] = 960,
                ["display_style"] = "shaded_edges",
            });
            var many = Enumerable.Range(1, AgentPreviewCaptureOptions.MaxElements + 50).Select(i => (long)i);

            var capture = options.ToCaptureParams("3d", many);

            Assert.Equal("southwest", capture.Value<string>("direction"));
            Assert.Equal(960, capture.Value<int>("width"));
            Assert.Equal(AgentPreviewCaptureOptions.MaxElements, ((JArray)capture["elements"]).Count);

            var explicitOpts = AgentPreviewCaptureOptions.Parse(new JObject { ["view"] = "3d", ["elements"] = new JArray(99) });
            Assert.Equal(new long[] { 99 }, explicitOpts.ToCaptureParams("3d", new long[] { 10, 20 })["elements"].ToObject<long[]>());
        }

        [Fact]
        public void AutoTargetPrioritizesAddedViewsThen3DThenModifiedViews() {
            var addedSheet = new PreviewElementInfo { Id = 1, IsAdded = true, IsSheet = true };
            var addedPlan = new PreviewElementInfo { Id = 2, IsAdded = true, IsPrintableView = true };
            var addedTag = new PreviewElementInfo { Id = 3, IsAdded = true, PrintableOwnerViewId = 20 };
            var modifiedSheet = new PreviewElementInfo { Id = 11, IsAdded = false, IsSheet = true };
            var modifiedPlan = new PreviewElementInfo { Id = 12, IsAdded = false, IsPrintableView = true };
            var regenTag = new PreviewElementInfo { Id = 8, IsAdded = false, PrintableOwnerViewId = 40 };
            var addedWall = new PreviewElementInfo { Id = 6, IsAdded = true, IsModel3D = true };
            var modifiedWall = new PreviewElementInfo { Id = 9, IsAdded = false, IsModel3D = true };

            Assert.Equal("1", AgentPreviewCaptureOptions.SelectAutoTarget(new[] { addedWall, addedPlan, addedSheet }, false, true).ViewSelector);
            Assert.Equal("2", AgentPreviewCaptureOptions.SelectAutoTarget(new[] { addedWall, addedTag, addedPlan }, false, true).ViewSelector);
            Assert.Equal("20", AgentPreviewCaptureOptions.SelectAutoTarget(new[] { addedWall, addedTag }, false, true).ViewSelector);
            Assert.Equal("11", AgentPreviewCaptureOptions.SelectAutoTarget(new[] { modifiedPlan, modifiedSheet }, false, true).ViewSelector);
            Assert.Equal("12", AgentPreviewCaptureOptions.SelectAutoTarget(new[] { regenTag, modifiedPlan }, false, true).ViewSelector);
            Assert.Equal("40", AgentPreviewCaptureOptions.SelectAutoTarget(new[] { regenTag }, false, true).ViewSelector);
        }

        [Fact]
        public void AutoTargetIgnoresRegenModifiedViewsWhen3DAdded() {
            var modifiedSheet = new PreviewElementInfo { Id = 11, IsAdded = false, IsSheet = true };
            var modifiedPlan = new PreviewElementInfo { Id = 12, IsAdded = false, IsPrintableView = true };
            var regenTag = new PreviewElementInfo { Id = 8, IsAdded = false, PrintableOwnerViewId = 40 };
            var addedWall = new PreviewElementInfo { Id = 6, IsAdded = true, IsModel3D = true };
            var modifiedWall = new PreviewElementInfo { Id = 9, IsAdded = false, IsModel3D = true };

            var added3D = AgentPreviewCaptureOptions.SelectAutoTarget(
                new[] { modifiedSheet, modifiedPlan, regenTag, modifiedWall, addedWall }, false, true);

            Assert.Equal(PreviewAutoKind.ThreeD, added3D.Kind);
            Assert.Equal(new long[] { 6 }, added3D.ElementIds);
        }

        [Fact]
        public void AutoTargetHandlesDeleteOnlyAndNonVisualChanges() {
            var deletedPrintable = AgentPreviewCaptureOptions.SelectAutoTarget(
                new List<PreviewElementInfo>(), hasDeletes: true, activeViewPrintable: true);
            var deletedNonPrintable = AgentPreviewCaptureOptions.SelectAutoTarget(
                new List<PreviewElementInfo>(), hasDeletes: true, activeViewPrintable: false);
            var nonVisual = AgentPreviewCaptureOptions.SelectAutoTarget(
                new[] { new PreviewElementInfo { Id = 7 } }, hasDeletes: false, activeViewPrintable: true);

            Assert.Equal(PreviewAutoKind.Active, deletedPrintable.Kind);
            Assert.Equal(PreviewAutoKind.Skipped, deletedNonPrintable.Kind);
            Assert.Equal("no_visual_changes", nonVisual.SkipReason);
        }

        [Fact]
        public void RunRequestParsesAndSerializesPreviewCapture() {
            var request = AgentRunRequest.FromJson(new JObject {
                ["script"] = "pass",
                ["engine"] = "ironpython",
                ["mode"] = "dry_run",
                ["preview_capture"] = new JObject { ["view"] = "Level 2", ["width"] = 800 },
            });

            Assert.NotNull(request.PreviewCapture);
            Assert.Equal("Level 2", request.PreviewCapture.View);
            Assert.Equal("Level 2", request.ToJson()["preview_capture"].Value<string>("view"));
        }

        [Fact]
        public void SuspendForCaptureScopesEventsAndTracksCaptureRollbackTraces() {
            var app = new UIApplication();
            var doc = new Document { Title = "Tower" };
            var other = new Document { Title = "Family" };
            app.Application.Documents.Add(doc);
            app.Application.Documents.Add(other);
            var tempViewId = new ElementId();
            using (var guard = new AgentRunGuard(app, doc)) {
                guard.Arm("Test");
                var token = guard.SuspendForCapture();
                using (token) {
                    Assert.True(app.Application.ExportView());
                    Assert.False(app.Application.ExportFile(@"C:\outside\bad.png"));
                    Assert.False(app.Application.ExportFile(@"C:\outside\bad.pdf", background: true));
                    Assert.False(app.Application.Save(doc));
                    app.Application.Change(doc, added: new[] { tempViewId });
                    app.Application.Change(other);
                }
                Assert.True(guard.Changes.IsEmpty);
                Assert.True(guard.ChangedOtherOpenDocument);
                guard.RollBack();
                Assert.True(guard.RollbackFailed);
            }
        }

        [Fact]
        public void SuspendForCaptureDoubleDisposeIsSafeNoOp() {
            var app = new UIApplication();
            var doc = new Document { Title = "Tower" };
            app.Application.Documents.Add(doc);
            using (var guard = new AgentRunGuard(app, doc)) {
                guard.Arm("Test");
                var token = guard.SuspendForCapture();
                token.Dispose();
                token.Dispose();
                Assert.False(app.Application.ExportView());
            }
        }

        [Fact]
        public void SuspendForCaptureSuppressesWatchedDocumentFailuresWithoutDisablingHandler() {
            var app = new UIApplication();
            var doc = new Document { Title = "Tower" };
            app.Application.Documents.Add(doc);
            using (var guard = new AgentRunGuard(app, doc)) {
                guard.Arm("Test");
                var warning = new FailureMessage(FailureSeverity.Warning, "Minor capture warning");
                var error = new FailureMessage(FailureSeverity.Error, "Capture error");
                var accessor = new FailuresAccessor(doc, warning, error);
                using (guard.SuspendForCapture()) {
                    var result = app.Application.ProcessFailures(accessor);
                    Assert.Equal(FailureProcessingResult.ProceedWithRollBack, result);
                }
                Assert.Single(accessor.DeletedWarnings);
                Assert.Empty(guard.Failures);
                Assert.Equal(0, guard.ErrorRollbacks);
                Assert.Null(guard.FirstErrorDescription);

                guard.MarkCaptureRollbackFailed("temp view stuck");
                Assert.True(guard.RollbackFailed);
                Assert.Equal("temp view stuck", guard.RollbackFailureReason);
            }
        }

        [Fact]
        public void SuspendForCaptureAllowsSynchronousExportOnlyInsideCaptureDir() {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                return;
            var captureDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "pyrevit-cap-" + Path.GetRandomFileName())).FullName;
            var outsideDir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "pyrevit-out-" + Path.GetRandomFileName())).FullName;
            try {
                var app = new UIApplication();
                var doc = new Document { Title = "Tower" };
                app.Application.Documents.Add(doc);
                using (var guard = new AgentRunGuard(app, doc)) {
                    guard.Arm("Test");
                    using (guard.SuspendForCapture(captureDir)) {
                        Assert.True(app.Application.ExportFile(Path.Combine(captureDir, "preview.png")));
                        Assert.False(app.Application.ExportFile(Path.Combine(captureDir, "preview.pdf"), background: true));
                        Assert.False(app.Application.ExportFile(Path.Combine(outsideDir, "escape.png")));
                    }
                    Assert.False(app.Application.ExportFile(Path.Combine(captureDir, "after.png")));
                }
            }
            finally {
                Directory.Delete(captureDir, recursive: true);
                Directory.Delete(outsideDir, recursive: true);
            }
        }

        [Fact]
        public void TrimMathDetectsBlankTightAndPaddedCrops() {
            Assert.False(AgentPreviewTrimMath.TryComputeCrop(200, 200, -1, -1, 200, 200, out _, out _, out _, out _, out var blank));
            Assert.True(blank);

            Assert.False(AgentPreviewTrimMath.TryComputeCrop(5, 5, 194, 194, 200, 200, out _, out _, out _, out _, out blank));
            Assert.False(blank);

            Assert.True(AgentPreviewTrimMath.TryComputeCrop(0, 0, 49, 49, 200, 200, out var x, out var y, out var w, out var h, out blank));
            Assert.False(blank);
            Assert.Equal(0, x);
            Assert.Equal(0, y);
            Assert.Equal(66, w);
            Assert.Equal(66, h);
        }

        [Fact]
        public void TrimMathScanRowUsesWhiteThreshold() {
            var row = Enumerable.Repeat((byte)255, 10 * 3).ToArray();
            const int ignoredNearWhitePixel = 3;
            const int detectedNonWhitePixel = 7;
            row[ignoredNearWhitePixel * 3] = 253;
            row[detectedNonWhitePixel * 3 + 2] = 252;
            int minX = 10, minY = 10, maxX = -1, maxY = -1;

            AgentPreviewTrimMath.ScanRow(row, 10, 4, ref minX, ref minY, ref maxX, ref maxY);

            Assert.Equal(detectedNonWhitePixel, minX);
            Assert.Equal(detectedNonWhitePixel, maxX);
            Assert.Equal(4, minY);
            Assert.Equal(4, maxY);
        }

        [Fact]
        public void PdfPolicyExports2DAndVector3DButSkipsShaded3D() {
            Assert.True(AgentPreviewPdfPolicy.ShouldExportPdf(is3D: false, isVector3D: false));
            Assert.True(AgentPreviewPdfPolicy.ShouldExportPdf(is3D: true, isVector3D: true));
            Assert.False(AgentPreviewPdfPolicy.ShouldExportPdf(is3D: true, isVector3D: false));
        }

        [Fact]
        public void PdfPolicyFindsExactOrPrefixedPdfAndReturnsNullWhenAbsent() {
            var dir = Path.Combine(Path.GetTempPath(), "pyrevit-pdf-policy-" + System.Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try {
                Assert.Null(AgentPreviewPdfPolicy.FindExportedPdf(dir, "cap-1"));
                var prefixed = Path.Combine(dir, "cap-1 - L4.pdf");
                File.WriteAllText(prefixed, "%PDF-1.4");
                Assert.Equal(prefixed, AgentPreviewPdfPolicy.FindExportedPdf(dir, "cap-1"));

                var exact = Path.Combine(dir, "cap-1.pdf");
                File.WriteAllText(exact, "%PDF-1.4");
                Assert.Equal(exact, AgentPreviewPdfPolicy.FindExportedPdf(dir, "cap-1"));
            }
            finally {
                Directory.Delete(dir, recursive: true);
            }
        }

        [Fact]
        public void OptionsParseDiffAndMaxViewsWithValidation() {
            var defaults = AgentPreviewCaptureOptions.Parse(new JObject());
            Assert.False(defaults.Diff);
            Assert.Equal(AgentPreviewCaptureOptions.DefaultMaxViews, defaults.MaxViews);

            var enabled = AgentPreviewCaptureOptions.Parse(new JObject { ["diff"] = true, ["max_views"] = 3 });
            Assert.True(enabled.Diff);
            Assert.Equal(3, enabled.MaxViews);

            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JObject { ["diff"] = "yes" }));
            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JObject { ["max_views"] = 0 }));
            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JObject { ["max_views"] = 6 }));
        }

        [Fact]
        public void DiffPlannerRanksHostingSheetAndResolvesInactiveDeletedTags() {
            var pre = new PreRunViewIndex();
            pre.Views[10] = new PreRunViewMeta { ViewId = 10, Name = "L4", Kind = "plan", Printable = true };
            pre.Views[20] = new PreRunViewMeta { ViewId = 20, Name = "Floor Plan", SheetNumber = "A101", Kind = "sheet", Printable = true, IsSheet = true };
            pre.AddSheetHost(10, 20);
            pre.ElementToOwnerView[501] = 10;
            pre.ElementToOwnerView[502] = 10;

            var ranked = AgentPreviewDiffPlanner.RankTargets(new DiffRankInput {
                ActiveViewId = 99,
                ActiveViewPrintable = true,
                DeletedIds = new long[] { 501, 502 },
                PreIndex = pre,
                AfterViews = new System.Collections.Generic.Dictionary<long, PreRunViewMeta>(pre.Views),
                AfterViewToSheets = new System.Collections.Generic.Dictionary<long, System.Collections.Generic.List<long>>(),
                MaxViews = 5,
            });

            Assert.Single(ranked);
            Assert.Equal(20, ranked[0].ViewId);
            Assert.Equal("A101 · Floor Plan", ranked[0].Label);
            Assert.Equal("2 changes", ranked[0].Reason);
        }

        [Fact]
        public void DiffPlannerYieldsToStandardCaptureForExplicit3DAndModelOnlyChanges() {
            var views = new System.Collections.Generic.Dictionary<long, PreRunViewMeta> {
                [99] = new PreRunViewMeta { ViewId = 99, Name = "Cover", SheetNumber = "G000", Kind = "sheet", Printable = true, IsSheet = true },
            };

            var explicit3d = AgentPreviewDiffPlanner.RankTargets(new DiffRankInput {
                ExplicitViewSelector = "3d",
                ExplicitViewId = null,
                ActiveViewId = 99,
                ActiveViewPrintable = true,
                AfterViews = views,
                MaxViews = 5,
            });
            Assert.Empty(explicit3d);

            var modelOnly = AgentPreviewDiffPlanner.RankTargets(new DiffRankInput {
                ActiveViewId = 99,
                ActiveViewPrintable = true,
                AfterChanged = new[] { new PreviewElementInfo { Id = 700, IsAdded = true, IsModel3D = true } },
                AfterViews = views,
                MaxViews = 5,
            });
            Assert.Empty(modelOnly);
        }

        [Fact]
        public void DiffPlannerMatchesModel3DElementsToLevelFloorPlanAndHostingSheet() {
            var pre = new PreRunViewIndex();
            pre.Views[10] = new PreRunViewMeta {
                ViewId = 10, Name = "L4", Kind = "plan", Printable = true, IsFloorPlan = true, LevelId = 400,
                CropActive = true, HasWorldBounds = true, WorldMinX = 0, WorldMinY = 0, WorldMaxX = 100, WorldMaxY = 100,
            };
            pre.Views[11] = new PreRunViewMeta {
                ViewId = 11, Name = "L4 RCP", Kind = "plan", Printable = true, IsFloorPlan = false, LevelId = 400,
            };
            pre.Views[20] = new PreRunViewMeta {
                ViewId = 20, Name = "Level 4 Plan", SheetNumber = "A104", Kind = "sheet", Printable = true, IsSheet = true,
            };
            pre.AddSheetHost(10, 20);
            pre.ElementToLevel[888] = 400;

            var afterHosts = new System.Collections.Generic.Dictionary<long, System.Collections.Generic.List<long>> {
                [10] = new System.Collections.Generic.List<long> { 20 },
            };

            var addedWall = AgentPreviewDiffPlanner.RankTargets(new DiffRankInput {
                ActiveViewId = 99,
                ActiveViewPrintable = true,
                AfterChanged = new[] {
                    new PreviewElementInfo { Id = 701, IsAdded = true, IsModel3D = true, LevelId = 400, CenterX = 50, CenterY = 50 },
                },
                PreIndex = pre,
                AfterViews = new System.Collections.Generic.Dictionary<long, PreRunViewMeta>(pre.Views),
                AfterViewToSheets = afterHosts,
                MaxViews = 5,
            });
            Assert.NotEmpty(addedWall);
            Assert.Equal(20, addedWall[0].ViewId);
            Assert.Equal("A104 · Level 4 Plan", addedWall[0].Label);
            Assert.Equal("1 change", addedWall[0].Reason);

            var deletedDoor = AgentPreviewDiffPlanner.RankTargets(new DiffRankInput {
                ActiveViewId = 99,
                ActiveViewPrintable = true,
                DeletedIds = new long[] { 888 },
                PreIndex = pre,
                AfterViews = new System.Collections.Generic.Dictionary<long, PreRunViewMeta>(pre.Views),
                AfterViewToSheets = afterHosts,
                MaxViews = 5,
            });
            Assert.NotEmpty(deletedDoor);
            Assert.Equal(20, deletedDoor[0].ViewId);

            pre.Views[12] = new PreRunViewMeta {
                ViewId = 12, Name = "L4 West Wing", Kind = "plan", Printable = true, IsFloorPlan = true, LevelId = 400,
                CropActive = true, HasWorldBounds = true, WorldMinX = 200, WorldMinY = 0, WorldMaxX = 300, WorldMaxY = 100,
            };
            pre.Views[22] = new PreRunViewMeta {
                ViewId = 22, Name = "Level 4 West", SheetNumber = "A104W", Kind = "sheet", Printable = true, IsSheet = true,
            };
            pre.AddSheetHost(12, 22);
            afterHosts[12] = new System.Collections.Generic.List<long> { 22 };
            pre.ElementToLevel[889] = 400;
            pre.ElementToWorldBox[889] = new PreRunBox { MinX = 240, MinY = 40, MinZ = 0, MaxX = 260, MaxY = 50, MaxZ = 10 };

            var deletedWestWall = AgentPreviewDiffPlanner.RankTargets(new DiffRankInput {
                ActiveViewId = 99,
                ActiveViewPrintable = true,
                DeletedIds = new long[] { 889 },
                PreIndex = pre,
                AfterViews = new System.Collections.Generic.Dictionary<long, PreRunViewMeta>(pre.Views),
                AfterViewToSheets = afterHosts,
                MaxViews = 5,
            });
            Assert.Equal(22, deletedWestWall[0].ViewId);
            Assert.DoesNotContain(deletedWestWall, t => t.ViewId == 20);

            pre.Views[13] = new PreRunViewMeta {
                ViewId = 13, Name = "L4 Shaped Core", Kind = "plan", Printable = true, IsFloorPlan = true, LevelId = 400,
                CropActive = true, CropSplit = true, HasWorldBounds = true, WorldMinX = 0, WorldMinY = 0, WorldMaxX = 20, WorldMaxY = 20,
            };
            pre.Views[23] = new PreRunViewMeta {
                ViewId = 23, Name = "Enlarged Cores", SheetNumber = "A403", Kind = "sheet", Printable = true, IsSheet = true,
            };
            pre.AddSheetHost(13, 23);
            afterHosts[13] = new System.Collections.Generic.List<long> { 23 };

            var outsideShaped = AgentPreviewDiffPlanner.RankTargets(new DiffRankInput {
                ActiveViewId = 99,
                ActiveViewPrintable = true,
                AfterChanged = new[] {
                    new PreviewElementInfo { Id = 702, IsAdded = true, IsModel3D = true, LevelId = 400, MinX = 50, MinY = 50, MaxX = 60, MaxY = 51 },
                },
                PreIndex = pre,
                AfterViews = new System.Collections.Generic.Dictionary<long, PreRunViewMeta>(pre.Views),
                AfterViewToSheets = afterHosts,
                MaxViews = 5,
            });
            Assert.DoesNotContain(outsideShaped, t => t.ViewId == 23);

            pre.ElementToLevel[890] = 400;
            pre.ElementToWorldBox[890] = new PreRunBox { MinX = 10, MinY = 10, MinZ = 0, MaxX = 70, MaxY = 12, MaxZ = 10 };
            var crossingCrop = AgentPreviewDiffPlanner.RankTargets(new DiffRankInput {
                ActiveViewId = 99,
                ActiveViewPrintable = true,
                DeletedIds = new long[] { 890 },
                PreIndex = pre,
                AfterViews = new System.Collections.Generic.Dictionary<long, PreRunViewMeta>(pre.Views),
                AfterViewToSheets = afterHosts,
                MaxViews = 5,
            });
            Assert.Contains(crossingCrop, t => t.ViewId == 23);
        }

        [Fact]
        public void DiffMathComputesStandaloneFrameAndNormalizedProjection() {
            var frame = AgentPreviewDiffMath.ComputeStandaloneFrame(-120, -100, 120, 100, 96, hasCrop: true);
            Assert.True(frame.Landscape);
            Assert.InRange(frame.ZoomPercent, 5, 100);
            var center = AgentPreviewDiffMath.ProjectToNormalized(-0.1, -0.1, 0.1, 0.1, frame);
            Assert.NotNull(center);
            Assert.InRange(center.X + center.W * 0.5, 0.45, 0.55);
            Assert.InRange(center.Y + center.H * 0.5, 0.45, 0.55);
        }

        [Fact]
        public void DiffMathBuildsSidecarPathAndJson() {
            var dir = Path.Combine(Path.GetTempPath(), "captures");
            var path = AgentPreviewDiffMath.SidecarPathFor(Path.Combine(dir, "cap-1.pdf"));
            Assert.Equal(Path.Combine(dir, "cap-1.diff.json"), path);
            var target = new PreviewDiffTarget {
                Key = "v-20",
                Label = "A101 · Floor Plan",
                Kind = "sheet",
                Reason = "2 change(s)",
                BeforePdf = "/tmp/captures/cap-1-before.pdf",
                AfterPdf = "/tmp/captures/cap-1.pdf",
            };
            target.Changes.Add(new PreviewDiffChange {
                ElementId = 501,
                Operation = "removed",
                Category = "Door Tags",
                Label = "104",
                BeforeRect = new PreviewDiffRect { X = 0.2, Y = 0.3, W = 0.05, H = 0.05 },
            });
            var json = AgentPreviewDiffMath.BuildSidecarJson(0, new[] { target });
            Assert.Equal(1, json["version"].Value<int>());
            Assert.Single((JArray)json["views"]);
            Assert.Equal("/tmp/captures/cap-1-before.pdf", json["views"][0]["beforePdf"].Value<string>());
        }

        [Fact]
        public void DiffPlannerAppendsShaded3DTargetAndSerializesImagePair() {
            var frame3D = AgentPreviewDiffMath.ComputePadded3DFrame(0, 0, 0, 10, 1, 8, "southeast", 1280, "fine", "wireframe");
            Assert.True(frame3D.MinX <= -4.0);
            Assert.True(frame3D.MaxX >= 14.0);
            Assert.True(frame3D.MinZ <= -2.0);
            Assert.True(frame3D.MaxZ >= 10.0);
            Assert.Equal("southeast", frame3D.Direction);
            Assert.Equal(1280, frame3D.Width);
            Assert.Equal("fine", frame3D.DetailLevel);
            Assert.Equal("wireframe", frame3D.DisplayStyle);
            Assert.True(frame3D.IsVectorStyle);
            Assert.False(AgentPreviewDiffMath.ComputePadded3DFrame(0, 0, 0, 10, 1, 8, "southeast", 1280).IsVectorStyle);

            var targets = new List<PreviewDiffTarget> {
                new PreviewDiffTarget { Key = "v-1", Label = "A101 · Plan 1", Kind = "sheet", AfterPdf = "/tmp/1.pdf" },
                new PreviewDiffTarget { Key = "v-2", Label = "A102 · Plan 2", Kind = "sheet", AfterPdf = "/tmp/2.pdf" },
                new PreviewDiffTarget { Key = "v-3", Label = "A103 · Plan 3", Kind = "sheet", AfterPdf = "/tmp/3.pdf" },
            };
            AgentPreviewDiffPlanner.AppendShaded3DTarget(targets, frame3D, maxViews: 3);
            Assert.Equal(3, targets.Count);
            Assert.Equal("v-1", targets[0].Key);
            Assert.Equal("v-3d", targets[1].Key);
            Assert.Equal("v-2", targets[2].Key);
            Assert.True(targets[1].IsShaded3D);
            targets[1].BeforeImage = "/tmp/captures/cap-3d-before.png";
            targets[1].AfterImage = "/tmp/captures/cap-3d.png";

            var json = AgentPreviewDiffMath.BuildSidecarJson(0, targets);
            var views = (JArray)json["views"];
            Assert.Equal(3, views.Count);
            Assert.Equal("3d", views[1]["kind"].Value<string>());
            Assert.Equal("Wireframe 3D view", views[1]["reason"].Value<string>());
            Assert.Equal("/tmp/captures/cap-3d-before.png", views[1]["beforeImage"].Value<string>());
            Assert.Equal("/tmp/captures/cap-3d.png", views[1]["afterImage"].Value<string>());
        }

        [Fact]
        public void DiffPlannerIgnoresStationaryCascadeAndDisambiguatesSheetCollections() {
            var pre = new PreRunViewIndex();
            pre.ElementToWorldBox[701] = new PreRunBox { MinX = 10, MinY = 10, MinZ = 0, MaxX = 12, MaxY = 12, MaxZ = 4 };
            var views = new Dictionary<long, PreRunViewMeta> {
                [10] = new PreRunViewMeta { ViewId = 10, Name = "L4_SD", Kind = "plan", Printable = true, IsFloorPlan = true, LevelId = 4 },
                [11] = new PreRunViewMeta { ViewId = 11, Name = "L4", Kind = "plan", Printable = true, IsFloorPlan = true, LevelId = 4 },
                [12] = new PreRunViewMeta { ViewId = 12, Name = "L4 Life Safety", Kind = "plan", Printable = true, IsFloorPlan = true, LevelId = 4 },
                [20] = new PreRunViewMeta { ViewId = 20, Name = "Fourth Floor Plan", SheetNumber = "A104", SheetCollectionName = "Schematic Design", Kind = "sheet", Printable = true, IsSheet = true },
                [21] = new PreRunViewMeta { ViewId = 21, Name = "Fourth Floor Plan", SheetNumber = "A104", Kind = "sheet", Printable = true, IsSheet = true },
                [22] = new PreRunViewMeta { ViewId = 22, Name = "Fourth Floor Life Safety", SheetNumber = "G104", Kind = "sheet", Printable = true, IsSheet = true },
            };
            var hosts = new Dictionary<long, List<long>> {
                [10] = new List<long> { 20 },
                [11] = new List<long> { 21 },
                [12] = new List<long> { 22 },
            };
            var changed = new[] {
                new PreviewElementInfo { Id = 700, IsAdded = true, IsModel3D = true, LevelId = 4, MinX = 0, MinY = 0, MaxX = 10, MaxY = 1 },
                new PreviewElementInfo { Id = 701, IsAdded = false, IsModel3D = true, LevelId = 4, MinX = 10, MinY = 10, MinZ = 0, MaxX = 12, MaxY = 12, MaxZ = 4 },
                new PreviewElementInfo { Id = 702, IsAdded = false, CategoryId = -2008232, PrintableOwnerViewId = 12 },
            };
            var targets = AgentPreviewDiffPlanner.RankTargets(new DiffRankInput {
                AfterChanged = changed,
                PreIndex = pre,
                AfterViews = views,
                AfterViewToSheets = hosts,
                MaxViews = 5,
            });
            Assert.Equal(3, targets.Count);
            Assert.Equal("v-21", targets[0].Key);
            Assert.Equal("A104 · Fourth Floor Plan", targets[0].Label);
            Assert.Equal("1 change", targets[0].Reason);
            Assert.Equal("v-22", targets[1].Key);
            Assert.Equal("v-20", targets[2].Key);
            Assert.Equal("A104 · Fourth Floor Plan (Schematic Design)", targets[2].Label);
        }

        [Fact]
        public void DiffPlannerRanksMatchingScheduleFirstForParameterOnlyEdits() {
            var pre = new PreRunViewIndex();
            pre.ElementToWorldBox[800] = new PreRunBox { MinX = 0, MinY = 0, MinZ = 0, MaxX = 3, MaxY = 1, MaxZ = 7 };
            var views = new Dictionary<long, PreRunViewMeta> {
                [10] = new PreRunViewMeta { ViewId = 10, Name = "L1", Kind = "plan", Printable = true, IsFloorPlan = true, LevelId = 1 },
                [11] = new PreRunViewMeta { ViewId = 11, Name = "Door Schedule", Kind = "schedule", Printable = true, IsSchedule = true, ScheduleCategoryId = -2000023 },
                [20] = new PreRunViewMeta { ViewId = 20, Name = "First Floor Plan", SheetNumber = "A101", Kind = "sheet", Printable = true, IsSheet = true },
                [21] = new PreRunViewMeta { ViewId = 21, Name = "Door Schedule", SheetNumber = "A601", Kind = "sheet", Printable = true, IsSheet = true },
            };
            var hosts = new Dictionary<long, List<long>> {
                [10] = new List<long> { 20 },
                [11] = new List<long> { 21 },
            };
            var changed = new[] {
                new PreviewElementInfo { Id = 800, IsAdded = false, IsModel3D = true, CategoryId = -2000023, LevelId = 1, MinX = 0, MinY = 0, MinZ = 0, MaxX = 3, MaxY = 1, MaxZ = 7 },
            };
            Assert.False(AgentPreviewDiffPlanner.HasPrimaryModelChange(changed, new long[0], pre));
            var targets = AgentPreviewDiffPlanner.RankTargets(new DiffRankInput {
                AfterChanged = changed,
                PreIndex = pre,
                AfterViews = views,
                AfterViewToSheets = hosts,
                MaxViews = 5,
            });
            Assert.Equal(2, targets.Count);
            Assert.Equal("v-21", targets[0].Key);
            Assert.Equal("A601 · Door Schedule", targets[0].Label);
        }
    }
}
