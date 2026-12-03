using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

namespace FAA.Customization.Tests
{
    /// <summary>
    /// A traffic target in view stays drawn at its true conformal position when it crosses central symbology
    /// (waterline, ladder gap, flight-path vector). Only its data tag moves or is dropped.
    /// </summary>
    public sealed class TrafficCueNoseCrossingTests
    {
        private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        private static Type T(string name)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()) { var type = assembly.GetType(name); if (type != null) return type; }
            throw new InvalidOperationException(name);
        }
        private static object Get(object o, string name) => o.GetType().GetField(name, Any).GetValue(o);
        private static void Set(object o, string name, object value) => o.GetType().GetField(name, Any).SetValue(o, value);

        private GameObject host; private Component controller; private ScriptableObject settings; private List<Rect> occupied;

        [SetUp]
        public void Setup()
        {
            host = new GameObject("Inactive nose-crossing fixture"); host.SetActive(false);
            controller = host.AddComponent(T("IndicatorSystem.Controller.IndicatorSystemController"));
            settings = ScriptableObject.CreateInstance(T("IndicatorSystem.Core.IndicatorSettings")); Set(settings, "globalScale", 1f);
            Set(controller, "settings", settings);
            occupied = (List<Rect>)Get(controller, "_occupiedCueBounds");
        }

        [TearDown]
        public void Cleanup() { UnityEngine.Object.DestroyImmediate(host); UnityEngine.Object.DestroyImmediate(settings); }

        private static object Data(Vector2 at, bool onScreen = true, string id = "XPL-01")
        {
            var data = Activator.CreateInstance(T("IndicatorSystem.Core.IndicatorData"));
            Set(data, "Id", id); Set(data, "ScreenPosition", at); Set(data, "ProjectionRect", new Rect(0, 0, 2560, 1440));
            Set(data, "Type", Enum.Parse(T("IndicatorSystem.Core.IndicatorType"), "Traffic"));
            Set(data, "Visibility", Enum.Parse(T("IndicatorSystem.Core.IndicatorVisibility"), onScreen ? "OnScreen" : "OffScreen"));
            Set(data, "ArrowRotation", 90f); Set(data, "IsActive", true); Set(data, "DistanceNM", .25f);
            return data;
        }

        private bool Layout(ref object data, out Rect bounds)
        {
            object[] args = { data, 1f, null };
            bool placed = (bool)controller.GetType().GetMethod("TryLayoutPilotCue", Any).Invoke(controller, args);
            data = args[0]; bounds = (Rect)args[2]; return placed;
        }

        private static Rect Bounds(object data) =>
            (Rect)T("IndicatorSystem.Display.PilotIndicatorCue").GetMethod("ScreenBoundsForSettings").Invoke(null, new[] { data, (object)1f, null });

        [Test]
        public void TargetCrossingTheCentralSymbologyIsDrawnAtItsExactAnchor()
        {
            // Keep-outs around the waterline and flight-path vector, as collected by the HUD at the screen centre.
            occupied.Add(new Rect(1180, 560, 200, 120));
            occupied.Add(new Rect(1230, 760, 100, 60));
            var anchor = new Vector2(1317, 648);
            object data = Data(anchor);
            Assert.That(Layout(ref data, out Rect bounds), Is.True, "An in-view target must never be withdrawn by the layout.");
            Assert.That(Get(data, "ScreenPosition"), Is.EqualTo(anchor), "The glyph stays on the aircraft.");
            Assert.That(Get(data, "Visibility").ToString(), Is.EqualTo("OnScreen"));
            Assert.That((bool)Get(data, "HideReadout"), Is.True, "With no clear side the data tag is dropped, not the target.");
            Assert.That(bounds.width, Is.LessThan(120f), "Only the glyph is reserved, so other cues still avoid it.");
            Assert.That(bounds.Contains(anchor), Is.True);
        }

        [Test]
        public void TagMovesToTheClearSideBeforeItIsDropped()
        {
            var anchor = new Vector2(1500, 700);
            object probe = Data(anchor);
            Rect right = Bounds(probe); // anchor right of centre: label on the left by default
            Set(probe, "HasReadoutSide", true); Set(probe, "ReadoutOnLeft", false);
            Rect other = Bounds(probe);
            occupied.Add(new Rect(right.xMin, right.yMin, anchor.x - 50 - right.xMin, right.height)); // blocks the default (left) tag only
            object data = Data(anchor);
            Assert.That(Layout(ref data, out Rect bounds), Is.True);
            Assert.That((bool)Get(data, "HideReadout"), Is.False);
            Assert.That((bool)Get(data, "ReadoutOnLeft"), Is.False, "The tag moved to the clear side.");
            Assert.That(bounds, Is.EqualTo(other));
            Assert.That(bounds.Overlaps(occupied[0]), Is.False);
            Assert.That(Get(data, "ScreenPosition"), Is.EqualTo(anchor));
        }

        [Test]
        public void ConsecutiveFramesThroughTheNoseNeverDropTheGlyph()
        {
            occupied.Add(new Rect(1180, 560, 200, 120));
            for (int frame = 0; frame <= 120; frame++)
            {
                // Right to left across the nose, as in the recorded crossing.
                var anchor = new Vector2(1600 - frame * 5f, 650 + Mathf.Sin(frame * .3f) * .2f);
                object data = Data(anchor);
                Assert.That(Layout(ref data, out _), Is.True, $"frame {frame}");
                Assert.That(Get(data, "ScreenPosition"), Is.EqualTo(anchor), $"frame {frame}");
            }
        }

        [Test]
        public void EdgeCuesKeepTheirExistingLaneRulesAndCanStillBeSuppressed()
        {
            occupied.Add(new Rect(0, 0, 2560, 1440));
            object edge = Data(new Vector2(2488, 700), false);
            Assert.That(Layout(ref edge, out _), Is.False, "An out-of-view edge cue with no free lane is still suppressed as before.");
        }

        [Test]
        public void ReadoutPlateIsHiddenWhenTheControllerDropsTheTag()
        {
            var canvasHost = new GameObject("Cue canvas", typeof(RectTransform), typeof(Canvas));
            try
            {
                Type cueType = T("IndicatorSystem.Display.PilotIndicatorCue");
                var cue = (Component)cueType.GetMethod("Create").Invoke(null, new object[] { canvasHost.transform });
                Transform plate = cue.transform.Find("Readout");
                object data = Data(new Vector2(1317, 648));
                cueType.GetMethod("Present").Invoke(cue, new[] { data });
                Assert.That(plate.gameObject.activeSelf, Is.True);
                Set(data, "HideReadout", true);
                cueType.GetMethod("Present").Invoke(cue, new[] { data });
                Assert.That(plate.gameObject.activeSelf, Is.False);
                Assert.That(cue.transform.Find("Reference aircraft symbol").gameObject.activeSelf, Is.True, "The target glyph itself stays.");
                object edge = Data(new Vector2(2488, 700), false); Set(edge, "HideReadout", true);
                cueType.GetMethod("Present").Invoke(cue, new[] { edge });
                Assert.That(plate.gameObject.activeSelf, Is.True, "Edge cues keep their tag (direction text).");
            }
            finally { UnityEngine.Object.DestroyImmediate(canvasHost); }
        }
    }
}
