using System.Collections.Generic;
using System.Linq;

using pyRevitLabs.Json.Linq;

using PyRevitLabs.PyRevit.Runtime.Agent;

namespace pyRevitLabs.PyRevit.Runtime.Agent.Tests {
    [Trait("Environment", "HostFree")]
    [Trait("Level", "Unit")]
    public sealed class AgentChangeDeltaPlanTests {
        private static ChangeElementSnapshot Snapshot(
            long id,
            string level,
            double[] locationFt,
            params (string Name, string Value, bool ReadOnly)[] parameters) {
            var snap = new ChangeElementSnapshot { Id = id, Level = level, LocationFt = locationFt };
            foreach (var p in parameters)
                snap.Params[p.Name] = new ChangeParamValue { Name = p.Name, Value = p.Value, IsReadOnly = p.ReadOnly };
            return snap;
        }

        [Fact]
        public void ComputeDeltas_PrioritizesIdentityAndDimensionsAndCapsAtThree() {
            var before = Snapshot(10, "L4", null,
                ("Zebra Custom", "Old", false),
                ("Length", "10'-0\"", false),
                ("Fire Rating", "", false),
                ("Mark", "404", false),
                ("Area", "120 SF", true),
                ("Volume", "80 CF", true));
            var after = Snapshot(10, "L4", null,
                ("Zebra Custom", "New", false),
                ("Length", "6'-0\"", false),
                ("Fire Rating", "60 min", false),
                ("Mark", "404A", false),
                ("Area", "72 SF", true),
                ("Volume", "48 CF", true));

            var deltas = AgentChangeDeltaPlan.ComputeDeltas(before, after);

            Assert.Equal(new[] { "Mark", "Fire Rating", "Length" }, deltas.Select(d => d.Name).ToArray());
            Assert.Equal("404", deltas[0].Before);
            Assert.Equal("404A", deltas[0].After);
            Assert.Equal("—", deltas[1].Before);
            Assert.Equal("60 min", deltas[1].After);
            Assert.Equal("10'-0\"", deltas[2].Before);
            Assert.Equal("6'-0\"", deltas[2].After);
        }

        [Fact]
        public void ComputeDeltas_ReportsLocationShiftWhenElementMoves() {
            var before = Snapshot(11, "L4", new[] { 0.0, 0.0, 0.0 }, ("Comments", "Same", false));
            var after = Snapshot(11, "L4", new[] { 3.0, 4.0, 0.0 }, ("Comments", "Same", false));

            var deltas = AgentChangeDeltaPlan.ComputeDeltas(before, after);

            Assert.Single(deltas);
            Assert.Equal("Location", deltas[0].Name);
            Assert.Equal("", deltas[0].Before);
            Assert.Equal("Moved 5 ft", deltas[0].After);
        }

        [Fact]
        public void ComputeDeltas_IgnoresNoiseAndFallsBackToReadOnlyOnlyWhenNeeded() {
            var before = Snapshot(12, "L1", null,
                ("Area", "10 SF", true),
                ("Computed Span", "8'-0\"", true));
            var after = Snapshot(12, "L1", null,
                ("Area", "12 SF", true),
                ("Computed Span", "9'-0\"", true));

            var deltas = AgentChangeDeltaPlan.ComputeDeltas(before, after);

            Assert.Single(deltas);
            Assert.Equal("Computed Span", deltas[0].Name);
        }

        [Fact]
        public void ApplyLevelsAndDeltas_AttachesMetadataAndSortsEditedElementsFirst() {
            var changes = new JObject {
                ["added"] = new JArray { new JObject { ["id"] = 1L, ["category"] = "Walls", ["name"] = "Partition" } },
                ["modified"] = new JArray {
                    new JObject { ["id"] = 2L, ["category"] = "Rooms", ["name"] = "Cascade Room" },
                    new JObject { ["id"] = 3L, ["category"] = "Doors", ["name"] = "Single-Flush" },
                },
            };
            AgentChangeDeltaPlan.ApplyLevels(changes, new Dictionary<long, string> { [1L] = "L4", [3L] = "L4" });
            AgentChangeDeltaPlan.ApplyDeltas(changes, new Dictionary<long, List<ChangeParameterDelta>> {
                [3L] = new List<ChangeParameterDelta> {
                    new ChangeParameterDelta { Name = "Fire Rating", Before = "—", After = "60 min" },
                },
            });

            Assert.Equal("L4", changes["added"][0]["level"].Value<string>());
            Assert.Equal(3L, changes["modified"][0]["id"].Value<long>());
            Assert.Equal("L4", changes["modified"][0]["level"].Value<string>());
            Assert.Equal("60 min", changes["modified"][0]["deltas"][0]["after"].Value<string>());
            Assert.Equal(2L, changes["modified"][1]["id"].Value<long>());
            Assert.Null(changes["modified"][1]["deltas"]);
        }
    }
}
