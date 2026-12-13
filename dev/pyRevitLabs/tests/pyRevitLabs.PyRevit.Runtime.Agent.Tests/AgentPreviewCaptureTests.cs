using System.Collections.Generic;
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
        public void ScreenModeAndInvalidPayloadsAreRefused() {
            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JValue("auto")));
            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JObject { ["mode"] = "screen" }));
            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JObject { ["elements"] = "all" }));
            Assert.Throws<AgentException>(() => AgentPreviewCaptureOptions.Parse(new JObject { ["elements"] = 42 }));
        }

        [Fact]
        public void ToCaptureParamsCarriesDisplayOptionsAndResolvedElements() {
            var options = AgentPreviewCaptureOptions.Parse(new JObject {
                ["view"] = "3d",
                ["direction"] = "southwest",
                ["width"] = 960,
                ["display_style"] = "shaded_edges",
            });

            var capture = options.ToCaptureParams("3d", new long[] { 10, 20, 10 });

            Assert.Equal("3d", capture.Value<string>("view"));
            Assert.Equal("export", capture.Value<string>("mode"));
            Assert.Equal("southwest", capture.Value<string>("direction"));
            Assert.Equal(960, capture.Value<int>("width"));
            Assert.Equal("shaded_edges", capture.Value<string>("display_style"));
            Assert.Equal(new long[] { 10, 20 }, capture["elements"].ToObject<long[]>());
        }

        [Fact]
        public void AutoTargetPrioritizesSheetThenViewThenAddedOwnerThenModel3DThenModifiedOwner() {
            var sheet = new PreviewElementInfo { Id = 1, IsSheet = true };
            var plan = new PreviewElementInfo { Id = 2, IsPrintableView = true };
            var addedTagA = new PreviewElementInfo { Id = 3, IsAdded = true, PrintableOwnerViewId = 20 };
            var addedTagB = new PreviewElementInfo { Id = 4, IsAdded = true, PrintableOwnerViewId = 20 };
            var addedTagC = new PreviewElementInfo { Id = 5, IsAdded = true, PrintableOwnerViewId = 30 };
            var regenTag = new PreviewElementInfo { Id = 8, IsAdded = false, PrintableOwnerViewId = 40 };
            var addedWall = new PreviewElementInfo { Id = 6, IsAdded = true, IsModel3D = true };
            var modifiedWall = new PreviewElementInfo { Id = 9, IsAdded = false, IsModel3D = true };
            var nonVisual = new PreviewElementInfo { Id = 7 };

            Assert.Equal("1", AgentPreviewCaptureOptions.SelectAutoTarget(new[] { addedWall, plan, sheet }, false, true).ViewSelector);
            Assert.Equal("2", AgentPreviewCaptureOptions.SelectAutoTarget(new[] { addedWall, addedTagA, plan }, false, true).ViewSelector);
            Assert.Equal("20", AgentPreviewCaptureOptions.SelectAutoTarget(new[] { addedWall, addedTagC, addedTagA, addedTagB }, false, true).ViewSelector);

            // Regenerated room tags (modified, not added) must not hijack a newly added 3D wall.
            var added3D = AgentPreviewCaptureOptions.SelectAutoTarget(new[] { regenTag, modifiedWall, addedWall }, false, true);
            Assert.Equal(PreviewAutoKind.ThreeD, added3D.Kind);
            Assert.Equal(new long[] { 6 }, added3D.ElementIds);

            // Modified-only 2D annotations (no 3D model changes) still pick their owner view.
            Assert.Equal("40", AgentPreviewCaptureOptions.SelectAutoTarget(new[] { nonVisual, regenTag }, false, true).ViewSelector);

            var deletedOnly = AgentPreviewCaptureOptions.SelectAutoTarget(new List<PreviewElementInfo>(), hasDeletes: true, activeViewPrintable: true);
            Assert.Equal(PreviewAutoKind.Active, deletedOnly.Kind);

            var skipped = AgentPreviewCaptureOptions.SelectAutoTarget(new[] { nonVisual }, hasDeletes: false, activeViewPrintable: true);
            Assert.Equal(PreviewAutoKind.Skipped, skipped.Kind);
            Assert.Equal("no_visual_changes", skipped.SkipReason);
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
        public void SuspendForCapturePausesExportsAndChangeRecordingButKeepsSaveBlocked() {
            var app = new UIApplication();
            var document = new Document { Title = "Tower" };
            app.Application.Documents.Add(document);
            using (var guard = new AgentRunGuard(app, document)) {
                guard.Arm("Test");
                using (guard.SuspendForCapture()) {
                    Assert.True(app.Application.ExportFile());
                    app.Application.Change(document);
                    Assert.False(app.Application.Save(document));
                }
                Assert.True(guard.Changes.IsEmpty);
                Assert.Single(guard.Blocked);
                Assert.Equal("save", guard.Blocked[0].Value<string>("operation"));

                Assert.False(app.Application.ExportFile());
                app.Application.Change(document);
                Assert.False(guard.Changes.IsEmpty);
                Assert.Equal(2, guard.Blocked.Count);
            }
        }
    }
}
