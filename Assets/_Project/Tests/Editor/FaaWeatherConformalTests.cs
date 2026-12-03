using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

namespace FAA.Customization.Tests
{
    /// <summary>
    /// Conformal (3D) weather: coverage codes, layer parsing, the earth-referenced layer surface projected like the horizon, stale-data
    /// withdrawal, the single 3D switch, and agreement between the 2D radar picture and the cells placed in the scene.
    /// </summary>
    public class FaaWeatherConformalTests
    {
        private static Type MathType => Type.GetType("FAA.Customization.FaaWeatherConformalMath, Assembly-CSharp", true);
        private static Type CueMath => Type.GetType("FAA.Customization.FaaRotorcraftCueMath, Assembly-CSharp", true);
        private static Type LayerStruct => Type.GetType("FAA.Customization.FaaCloudLayer, Assembly-CSharp", true);
        private static Type Toggle => Type.GetType("FAA.Customization.FaaWeatherConformalToggle, Assembly-CSharp", true);
        private static Type Presentation => Type.GetType("FAA.Customization.FaaRadarPresentation, Assembly-CSharp", true);
        private static Type Bridge => Type.GetType("FAA.XPlaneIntegration.Runtime.XPlane12ApiHudBridge, Assembly-CSharp", true);
        private static Type Extractor => Type.GetType("WeatherRadar.WeatherRadarCellExtractor, WeatherRadar", true);
        private static Type CellType => Type.GetType("WeatherRadar.WeatherRadarCell, WeatherRadar", true);

        private static object M(string name, params object[] args)
        {
            foreach (var m in MathType.GetMethods(BindingFlags.Public | BindingFlags.Static))
                if (m.Name == name && m.GetParameters().Length == args.Length) return m.Invoke(null, args);
            throw new MissingMethodException(name);
        }
        private static float F(string name) => (float)MathType.GetField(name).GetRawConstantValue();

        // ---- Coverage codes ---------------------------------------------------------------------------

        [TestCase(0f, "SKC")]
        [TestCase(.06f, "SKC")]      // 0.5 okta rounds to 0
        [TestCase(.07f, "FEW")]      // 1 okta
        [TestCase(.25f, "FEW")]      // 2 oktas
        [TestCase(.375f, "SCT")]     // 3 oktas
        [TestCase(.5f, "SCT")]       // 4 oktas
        [TestCase(.625f, "BKN")]     // 5 oktas
        [TestCase(.875f, "BKN")]     // 7 oktas
        [TestCase(.95f, "OVC")]      // rounds to 8
        [TestCase(1f, "OVC")]
        public void CoverageCode_FollowsMetarOktas(float fraction, string expected) =>
            Assert.That(M("CodeText", M("CoverageCode", fraction)), Is.EqualTo(expected));

        [TestCase(.62f, true, .62f)]
        [TestCase(62f, true, .62f)]     // percent form is accepted
        [TestCase(100f, true, 1f)]
        [TestCase(-1f, false, 0f)]
        [TestCase(150f, false, 0f)]
        [TestCase(float.NaN, false, 0f)]
        public void Coverage_AcceptsRatioOrPercentAndRejectsNonsense(float raw, bool ok, float fraction)
        {
            var args = new object[] { raw, 0f };
            Assert.That(MathType.GetMethod("TryNormalizeCoverage").Invoke(null, args), Is.EqualTo(ok));
            if (ok) Assert.That((float)args[1], Is.EqualTo(fraction).Within(1e-5f));
        }

        // ---- Layer parsing and labels ----------------------------------------------------------------

        private static Dictionary<string, float> Weather(params (string key, float value)[] values)
        {
            var d = new Dictionary<string, float>(StringComparer.Ordinal);
            foreach (var (key, value) in values) d[key] = value;
            return d;
        }

        private static Array ReadLayers(Dictionary<string, float> weather, out bool valid, out int count)
        {
            var layers = Array.CreateInstance(LayerStruct, 3);
            var args = new object[] { weather, layers, 0 };
            valid = (bool)MathType.GetMethod("TryReadLayers").Invoke(null, args);
            count = (int)args[2];
            return layers;
        }

        private static T Field<T>(object layer, string name) =>
            (T)(LayerStruct.GetField(name)?.GetValue(layer) ?? LayerStruct.GetProperty(name).GetValue(layer));

        [Test]
        public void Layers_AreReadInMetersMslAndLabelledInFeet()
        {
            var layers = ReadLayers(Weather(("sim/weather/region/cloud_coverage_percent[0]", .7f),
                ("sim/weather/region/cloud_base_msl_m[0]", 3500f * .3048f), ("sim/weather/region/cloud_tops_msl_m[0]", 5500f * .3048f),
                ("sim/weather/region/cloud_coverage_percent[1]", .25f), ("sim/weather/region/cloud_base_msl_m[1]", 9000f * .3048f),
                ("sim/weather/region/cloud_coverage_percent[2]", 0f)), out bool valid, out int count);
            Assert.That(valid, Is.True);
            Assert.That(count, Is.EqualTo(3));
            Assert.That(M("LayerLabel", layers.GetValue(0)), Is.EqualTo("BKN 3500-5500 FT MSL"));
            Assert.That(M("LayerLabel", layers.GetValue(1)), Is.EqualTo("FEW 9000 FT MSL TOP --"), "A missing top is shown as unknown, never invented.");
            Assert.That(Field<bool>(layers.GetValue(2), "Meaningful"), Is.False, "0 oktas is not a layer to draw.");
        }

        [Test]
        public void Layers_WithImpossibleValuesAreInvalid()
        {
            ReadLayers(Weather(("sim/weather/region/cloud_coverage_percent[0]", .7f), ("sim/weather/region/cloud_base_msl_m[0]", 2000f),
                ("sim/weather/region/cloud_tops_msl_m[0]", 1000f)), out bool topBelowBase, out _);
            Assert.That(topBelowBase, Is.False, "A top below its base is invalid data.");
            ReadLayers(Weather(("sim/weather/region/cloud_coverage_percent[0]", .7f), ("sim/weather/region/cloud_base_msl_m[0]", float.NaN)), out bool nan, out _);
            Assert.That(nan, Is.False);
            ReadLayers(Weather(("sim/weather/region/cloud_coverage_percent[0]", 400f)), out bool coverage, out _);
            Assert.That(coverage, Is.False);
            ReadLayers(Weather(("sim/weather/region/cloud_coverage_percent[0]", 0f), ("sim/weather/region/cloud_base_msl_m[0]", -9999f)), out bool clearLayer, out _);
            Assert.That(clearLayer, Is.True, "Junk heights on a clear (0 okta) layer do not invalidate the picture.");
        }

        [TestCase(3000f, "NearBase", "BKN BASE 500 FT ABOVE")]
        [TestCase(3300f, "NearBase", "BKN BASE 200 FT ABOVE")]
        [TestCase(4200f, "Inside", "IN BKN LAYER")]
        [TestCase(5800f, "NearTop", "BKN TOP 300 FT BELOW")]
        [TestCase(3480f, "NearBase", "AT BKN BASE")]
        [TestCase(5520f, "NearTop", "AT BKN TOP")]
        [TestCase(2000f, "Clear", null)]
        [TestCase(6500f, "Clear", null)]
        public void Caution_NearOrInsideALayer(float ownFeet, string proximity, string text)
        {
            var layer = Layer(.7f, 3500f, 5500f);
            var args = new object[] { layer, ownFeet, 500f, 0f };
            object p = MathType.GetMethod("Proximity").Invoke(null, args);
            Assert.That(p.ToString(), Is.EqualTo(proximity));
            Assert.That(M("CautionText", layer, p, (float)args[3]), Is.EqualTo(text));
        }

        [Test]
        public void Caution_AboveABaseWithUnknownTopIsNotCalledClear()
        {
            var layer = Layer(1f, 3500f, float.NaN);
            var args = new object[] { layer, 4500f, 500f, 0f };
            object p = MathType.GetMethod("Proximity").Invoke(null, args);
            Assert.That(p.ToString(), Is.EqualTo("AboveBaseTopUnknown"));
            Assert.That(M("CautionText", layer, p, (float)args[3]), Is.EqualTo("ABOVE OVC BASE - TOP UNKNOWN"));
        }

        private static object Layer(float coverage, float baseFeet, float topFeet)
        {
            var layers = ReadLayers(Weather(("sim/weather/region/cloud_coverage_percent[0]", coverage),
                ("sim/weather/region/cloud_base_msl_m[0]", baseFeet * .3048f),
                ("sim/weather/region/cloud_tops_msl_m[0]", float.IsNaN(topFeet) ? -99999f : topFeet * .3048f)), out _, out _);
            object layer = layers.GetValue(0);
            if (float.IsNaN(topFeet)) { LayerStruct.GetField("TopKnown").SetValue(layer, false); }
            return layer;
        }

        [Test]
        public void CellColumn_SpansLowestBaseToHighestKnownTop()
        {
            var layers = ReadLayers(Weather(("sim/weather/region/cloud_coverage_percent[0]", .7f),
                ("sim/weather/region/cloud_base_msl_m[0]", 3500f * .3048f), ("sim/weather/region/cloud_tops_msl_m[0]", 5500f * .3048f),
                ("sim/weather/region/cloud_coverage_percent[1]", .4f), ("sim/weather/region/cloud_base_msl_m[1]", 8000f * .3048f),
                ("sim/weather/region/cloud_tops_msl_m[1]", 12000f * .3048f)), out _, out int count);
            var args = new object[] { layers, count, 0f, 0f, false };
            Assert.That(MathType.GetMethod("CellColumn").Invoke(null, args), Is.True);
            Assert.That((float)args[2], Is.EqualTo(3500f).Within(.1f));
            Assert.That((float)args[3], Is.EqualTo(12000f).Within(.1f));
            Assert.That((bool)args[4], Is.True);
            var none = ReadLayers(Weather(("sim/weather/region/cloud_coverage_percent[0]", 0f)), out _, out int c2);
            var noneArgs = new object[] { none, c2, 0f, 0f, false };
            Assert.That(MathType.GetMethod("CellColumn").Invoke(null, noneArgs), Is.False, "No cloud base known: no invented column height.");
        }

        // ---- Layer-plane projection geometry -----------------------------------------------------------

        [Test]
        public void LayerSurface_ElevationIsAtanOfHeightOverRangeLessCurvature()
        {
            float dh = 300f, range = 5000f;
            float drop = range * range / (2f * 6371000f);
            Assert.That((float)M("CurvatureDropMeters", range), Is.EqualTo(drop).Within(1e-4f));
            Assert.That((float)M("ElevationDegrees", dh, range), Is.EqualTo(Mathf.Atan2(dh - drop, range) * Mathf.Rad2Deg).Within(1e-4f));
            // A base above the eye is above the horizon, a top below is below it, and both close on the horizon with range.
            Assert.That((float)M("ElevationDegrees", 300f, 1852f), Is.GreaterThan((float)M("ElevationDegrees", 300f, 4f * 1852f)));
            Assert.That((float)M("ElevationDegrees", -300f, 1852f), Is.LessThan(0f));
            // Far out the layer dips below the eye's horizontal with the earth's curvature (here about 0.8 deg at 108 NM).
            float far = 200000f, farDrop = far * far / (2f * 6371000f);
            Assert.That((float)M("ElevationDegrees", 300f, far), Is.EqualTo(Mathf.Atan2(300f - farDrop, far) * Mathf.Rad2Deg).Within(1e-4f));
            Assert.That((float)M("ElevationDegrees", 300f, far), Is.LessThan(0f));
            Assert.That(float.IsNaN((float)M("ElevationDegrees", 300f, 0f)), Is.True);
        }

        [TestCase(0f, 0f)]
        [TestCase(30f, 10f)]
        [TestCase(275f, -6f)]
        public void LayerSurface_ProjectsThroughTheSamePipelineAsTheHorizon(float heading, float pitch)
        {
            var go = new GameObject("Weather Projection Camera");
            try
            {
                var camera = go.AddComponent<Camera>();
                camera.fieldOfView = 60f; camera.aspect = 16f / 9f;
                go.transform.rotation = Quaternion.Euler(-pitch, heading, 0f);
                Matrix4x4 projection = camera.nonJitteredProjectionMatrix;
                Quaternion inverse = Quaternion.Inverse(go.transform.rotation);
                var project = CueMath.GetMethod("TryProjectLocal");
                foreach (float bearingOffset in new[] { -20f, 0f, 15f })
                foreach (float rangeNm in new[] { 1f, 2f, 4f, 8f })
                {
                    float bearing = heading + bearingOffset, dh = 1000f * .3048f;
                    var direction = (Vector3)M("SurfaceDirection", dh, rangeNm * 1852f, bearing);
                    float elevation = (float)M("ElevationDegrees", dh, rangeNm * 1852f);
                    var ray = (Vector3)CueMath.GetMethod("EarthRay").Invoke(null, new object[] { elevation, bearing });
                    Assert.That(Vector3.Distance(direction, ray), Is.LessThan(1e-6f), "Same earth ray as the horizon and ladder.");
                    var a = new object[] { projection, inverse * direction, Vector2.zero };
                    var b = new object[] { projection, inverse * ray, Vector2.zero };
                    bool inFront = (bool)project.Invoke(null, a);
                    Assert.That(inFront, Is.EqualTo((bool)project.Invoke(null, b)));
                    Assert.That(Vector2.Distance((Vector2)a[2], (Vector2)b[2]), Is.LessThan(1e-6f));
                    // Unity's own world-to-viewport agrees with the unjittered pipeline for an un-jittered camera.
                    if (inFront)
                    {
                        Vector3 v = camera.WorldToViewportPoint(go.transform.position + direction * 1000f);
                        Assert.That(Vector2.Distance(new Vector2(v.x, v.y), (Vector2)a[2]), Is.LessThan(1e-3f));
                    }
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }

        [Test]
        public void LayerSurface_IsEarthFixedAndLevel()
        {
            // A constant-range arc has one elevation at every bearing (level), and its points do not depend on heading.
            float dh = 500f * .3048f;
            var north = (Vector3)M("SurfaceDirection", dh, 2f * 1852f, 0f);
            var east = (Vector3)M("SurfaceDirection", dh, 2f * 1852f, 90f);
            Assert.That(north.y, Is.EqualTo(east.y).Within(1e-6f));
            Assert.That(east.x, Is.GreaterThan(.99f));
            Assert.That(north.z, Is.GreaterThan(.99f));
            float range = (float)M("RangeForElevation", dh, 5f);
            Assert.That(Mathf.Abs((float)M("ElevationDegrees", dh, range) - 5f), Is.LessThan(.01f));
        }

        // ---- Stale-data withdrawal -------------------------------------------------------------------

        [TestCase(false, true, true, .2f, true, true, true, "Off")]
        [TestCase(true, false, false, float.PositiveInfinity, false, false, false, "NoFeed")]
        [TestCase(true, true, true, 1.5f, true, true, true, "Stale")]
        [TestCase(true, true, false, .1f, true, true, true, "Stale")]
        [TestCase(true, true, true, float.NaN, true, true, true, "Stale")]
        [TestCase(true, true, true, .2f, false, true, true, "NoAttitude")]
        [TestCase(true, true, true, .2f, true, false, true, "NoWeather")]
        [TestCase(true, true, true, .2f, true, true, false, "Invalid")]
        [TestCase(true, true, true, .99f, true, true, true, "Live")]
        public void Qualification_WithdrawsAndFlagsStaleOrMissingWeather(bool enabled, bool received, bool healthy, float age,
            bool attitude, bool hasWeather, bool valid, string expected)
        {
            object state = M("Qualify", enabled, received, healthy, age, attitude, hasWeather, valid, 1f);
            Assert.That(state.ToString(), Is.EqualTo(expected));
            string flag = (string)M("FlagText", state);
            if (expected == "Stale") Assert.That(flag, Is.EqualTo("WX 3D STALE"));
            else if (expected == "NoWeather") Assert.That(flag, Is.EqualTo("WX 3D NO DATA"));
            else if (expected == "Invalid") Assert.That(flag, Is.EqualTo("WX 3D INVALID"));
            else Assert.That(flag, Is.Null, "Off, no feed yet (nothing invented), no attitude (central ATT flag) and live draw no WX flag.");
        }

        [Test]
        public void CloudData_IsRequiredBeforeAnEmptySceneCanMeanClear()
        {
            Assert.That(M("HasCloudValues", Weather(("sim/weather/aircraft/precipitation_on_aircraft_ratio", .3f))), Is.False,
                "Precipitation alone: no cloud data, so the 3D layer flags WX 3D NO DATA instead of looking clear.");
            Assert.That(M("HasCloudValues", Weather(("sim/weather/region/cloud_coverage_percent[2]", 0f))), Is.True);
            Assert.That(M("HasCloudValues", new object[] { null }), Is.False);
        }

        [Test]
        public void Qualification_UsesTheHudFreshnessLimit() =>
            Assert.That(F("MaximumPacketAgeSeconds"), Is.EqualTo(1f));

        // ---- Toggle --------------------------------------------------------------------------------

        private static void ResetToggle() => Toggle.GetMethod("ResetForNewSession", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);

        [Test]
        public void Toggle_DefaultsToTheRadarDisplayUntilSetAndCanFollowAgain()
        {
            ResetToggle();
            try
            {
                var resolve = Toggle.GetMethod("Resolve");
                Assert.That(resolve.Invoke(null, new object[] { true }), Is.True);
                Assert.That(resolve.Invoke(null, new object[] { false }), Is.False);
                int changes = 0; bool last = false;
                Action<bool> handler = on => { changes++; last = on; };
                var changed = Toggle.GetEvent("Changed");
                changed.AddEventHandler(null, handler);
                Toggle.GetMethod("Set").Invoke(null, new object[] { false });
                Assert.That((bool)Toggle.GetProperty("HasExplicitState").GetValue(null), Is.True);
                Assert.That(resolve.Invoke(null, new object[] { true }), Is.False, "An explicit OFF holds while the radar display is ON.");
                Assert.That(changes, Is.EqualTo(1)); Assert.That(last, Is.False);
                Toggle.GetMethod("Set").Invoke(null, new object[] { false });
                Assert.That(changes, Is.EqualTo(1), "Setting the same state again is not a change.");
                Toggle.GetMethod("FollowRadarDisplay").Invoke(null, null);
                Assert.That((bool)Toggle.GetProperty("HasExplicitState").GetValue(null), Is.False);
                Assert.That(resolve.Invoke(null, new object[] { true }), Is.True);
                Assert.That(changes, Is.EqualTo(2));
                Assert.That(Toggle.GetMethod("StateText").Invoke(null, new object[] { true }), Is.EqualTo("ON (RADAR)"));
                changed.RemoveEventHandler(null, handler);
            }
            finally { ResetToggle(); }
        }

        [Test]
        public void Toggle_FollowsTheWeatherRadarPanelsDisplaySelector()
        {
            ResetToggle();
            var go = new GameObject("Weather Panel Toggle Test", typeof(RectTransform));
            try
            {
                go.GetComponent<RectTransform>().sizeDelta = new Vector2(300f, 300f);
                var panel = go.AddComponent(Presentation);
                var kind = Type.GetType("FAA.Customization.FaaRadarKind, Assembly-CSharp", true);
                Presentation.GetMethod("Configure").Invoke(panel, new[] { Enum.Parse(kind, "Weather"), null });
                Assert.That(Presentation.GetProperty("ActiveWeather").GetValue(null), Is.SameAs(panel));
                var isOn = Toggle.GetProperty("IsOn");
                Assert.That(isOn.GetValue(null), Is.True, "Defaults to the panel's DISPLAY ON.");
                Presentation.GetMethod("SetDisplayEnabled").Invoke(panel, new object[] { false });
                Assert.That(isOn.GetValue(null), Is.False, "Follows DISPLAY OFF.");
                Toggle.GetMethod("Set").Invoke(null, new object[] { true });
                Assert.That(isOn.GetValue(null), Is.True, "An explicit ON is kept while the panel is OFF.");
                Toggle.GetMethod("Toggle").Invoke(null, null);
                Assert.That(isOn.GetValue(null), Is.False);
                UnityEngine.Object.DestroyImmediate(go);
                go = null;
                Assert.That(Presentation.GetProperty("ActiveWeather").GetValue(null), Is.Null);
            }
            finally { if (go != null) UnityEngine.Object.DestroyImmediate(go); ResetToggle(); }
        }

        // ---- 2D / 3D consistency -----------------------------------------------------------------------

        private const int W = 512, H = 362;

        /// <summary>The bridge's own picture renderer (backdrop + SIM WX returns) at the given heading, range and field offset.</summary>
        internal static Color32[] RenderPicture(float heading, float rangeNm, Vector2 aircraftOffsetNm, float rain = .85f, float gain = 0f)
        {
            var metricsType = Bridge.GetNestedType("StreamWeatherMetrics", BindingFlags.NonPublic);
            var metrics = Activator.CreateInstance(metricsType);
            metricsType.GetField("Precipitation").SetValue(metrics, rain);
            metricsType.GetField("CloudCoverage").SetValue(metrics, 1f);
            metricsType.GetField("RangeNM").SetValue(metrics, rangeNm);
            metricsType.GetField("GainDB").SetValue(metrics, gain);
            metricsType.GetField("AircraftOffsetNM").SetValue(metrics, aircraftOffsetNm);
            var dataType = Type.GetType("AviationUI.AviationFlightData, Assembly-CSharp", true);
            var data = Activator.CreateInstance(dataType);
            dataType.GetField("heading").SetValue(data, heading);
            var pixels = new Color32[W * H];
            Bridge.GetMethod("DrawModernWeatherRadar", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null,
                new object[] { pixels, W, H, data, metrics });
            return pixels;
        }

        internal static IList Extract(Color32[] pixels, float rangeNm, int minimumLevel)
        {
            var extractor = Activator.CreateInstance(Extractor);
            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(CellType));
            Extractor.GetMethod("Extract").Invoke(extractor, new object[] { pixels, W, H, rangeNm, list, 4, minimumLevel });
            return list;
        }

        internal static T C<T>(object cell, string field) => (T)CellType.GetField(field).GetValue(cell);

        private static bool WellInside(object cell, float rangeNm) =>
            C<float>(cell, "MinBearing") > -48f && C<float>(cell, "MaxBearing") < 48f &&
            C<float>(cell, "MinRangeNM") > 2.5f && C<float>(cell, "MaxRangeNM") < .88f * rangeNm;

        [TestCase(30f, 75f, 1.5f, 2f)]
        [TestCase(350f, 10f, -2f, 1f)]
        [TestCase(120f, 120f, 0f, 3f)]
        public void Cells_StayOnTheSameEarthPositionWhenTheAircraftMovesAndTurns(float heading0, float heading1, float moveEast, float moveNorth)
        {
            const float range = 40f;
            Vector2 o0 = new Vector2(5f, -3f), o1 = o0 + new Vector2(moveEast, moveNorth);
            // 70 % rain gives separate moderate cores (heavier rain merges them into sector-wide areas).
            var first = Extract(RenderPicture(heading0, range, o0, .7f), range, 2);
            var second = Extract(RenderPicture(heading1, range, o1, .7f), range, 2);
            Assert.That(first.Count, Is.GreaterThan(0), "The fixture must contain moderate cells.");
            // The 3D layer's own transforms: picture offset -> east/north at the publication heading, then relative to the new position.
            double lat0 = 47.5, lon0 = -122.3;
            double lat1 = lat0 + (o1.y - o0.y) / 60.0, lon1 = lon0 + (o1.x - o0.x) / (60.0 * Math.Cos(lat0 * Math.PI / 180.0));
            int matched = 0;
            foreach (object a in first)
            {
                if (!WellInside(a, range)) continue;
                var earthFromPublish = (Vector2)M("PictureToEarth", C<Vector2>(a, "OffsetNM"), heading0);
                var fromOwnship = (Vector2)M("CellFromOwnship", earthFromPublish, lat0, lon0, lat1, lon1);
                Assert.That(Vector2.Distance(fromOwnship, o0 + earthFromPublish - o1), Is.LessThan(.02f), "Ownship motion from lat/lon.");
                object best = null; float bestDistance = float.MaxValue;
                foreach (object b in second)
                {
                    var bFromOwnship = (Vector2)M("PictureToEarth", C<Vector2>(b, "OffsetNM"), heading1);
                    float d = Vector2.Distance(bFromOwnship, fromOwnship);
                    if (d < bestDistance) { bestDistance = d; best = b; }
                }
                // Compare whole, comparable cells only (a thin neck can split differently after the raster is rotated).
                int pa = C<int>(a, "Pixels"), pb = best != null ? C<int>(best, "Pixels") : 0;
                if (best == null || !WellInside(best, range) || pa < 20 || pb < 20 || Mathf.Abs(pa - pb) > .25f * Mathf.Max(pa, pb)) continue;
                Assert.That(bestDistance, Is.LessThan(.15f), "The 2D picture after the move and turn shows the cell where the 3D layer keeps it.");
                Assert.That(Mathf.Abs(C<int>(best, "Level") - C<int>(a, "Level")), Is.LessThanOrEqualTo(1));
                // The 3D direction to the cell has the azimuth the 2D picture shows (relative bearing + heading).
                var direction = (Vector3)M("SurfaceDirection", 1000f, fromOwnship.magnitude * 1852f, (float)M("TrueBearing", fromOwnship));
                float azimuth = Mathf.Atan2(direction.x, direction.z) * Mathf.Rad2Deg;
                Assert.That(Mathf.Abs(Mathf.DeltaAngle(azimuth, C<float>(best, "RelativeBearing") + heading1)), Is.LessThan(1.5f));
                matched++;
            }
            Assert.That(matched, Is.GreaterThanOrEqualTo(2), "At least two cells must be compared, or the test proves nothing.");
        }

        [Test]
        public void Cells_AreWhereThePictureHasThatLevel()
        {
            const float range = 40f;
            var pixels = RenderPicture(60f, range, new Vector2(-4f, 7f));
            var cells = Extract(pixels, range, 1);
            Assert.That(cells.Count, Is.GreaterThan(2));
            var geometry = Type.GetType("WeatherRadar.WeatherRadarPictureGeometry, WeatherRadar", true);
            int total = 0;
            foreach (object cell in cells)
            {
                total += C<int>(cell, "Pixels");
                // Every cell's palette level occurs in the picture inside its own range/bearing envelope.
                Assert.That(C<int>(cell, "Level"), Is.InRange(1, 4));
                Assert.That(C<float>(cell, "MaxRangeNM"), Is.LessThanOrEqualTo(range + .2f));
                Assert.That(C<float>(cell, "RadiusNM"), Is.GreaterThan(0f));
            }
            int painted = 0;
            var level = geometry.GetMethod("PaletteLevel");
            foreach (var p in pixels) if ((int)level.Invoke(null, new object[] { p }) > 0) painted++;
            Assert.That(total, Is.LessThanOrEqualTo(painted));
            Assert.That(total, Is.GreaterThan(painted * .9f), "Nearly every painted return belongs to an extracted cell (only <4 px specks are dropped).");
        }

        [Test]
        public void Layer_AcceptPicturePlacesOnlyModerateOrHeavierCells()
        {
            var layerType = Type.GetType("FAA.Customization.FaaWeatherConformalLayer, Assembly-CSharp", true);
            var go = new GameObject("Weather Layer Picture Test");
            go.SetActive(false);
            try
            {
                var layer = go.AddComponent(layerType);
                var pixels = RenderPicture(10f, 40f, new Vector2(2f, 2f));
                int count = (int)layerType.GetMethod("AcceptPicture").Invoke(layer, new object[] { pixels, W, H, 10f, 47.5, -122.3, 40f });
                var cores = Extract(pixels, 40f, 2);
                int expected = 0;
                foreach (object c in cores) if (C<float>(c, "RadiusNM") >= .25f) expected++;
                Assert.That(count, Is.EqualTo(expected));
                Assert.That(layerType.GetProperty("PictureCellCount").GetValue(layer), Is.EqualTo(expected));
                Assert.That(layerType.GetField("LegendText").GetRawConstantValue(), Does.Contain("SIM WX").And.Contain("ILLUSTRATIVE"));
            }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }

        [Test]
        public void Precipitation_IsReadWithTheBridgeKeysAndNormalisation()
        {
            var args = new object[] { Weather(("sim/weather/region/rain_percent", 62f)), 0f };
            Assert.That(MathType.GetMethod("TryReadPrecipitation").Invoke(null, args), Is.True);
            Assert.That((float)args[1], Is.EqualTo(.62f).Within(1e-5f));
            args = new object[] { Weather(("sim/weather/aircraft/precipitation_on_aircraft_ratio", .3f), ("sim/weather/region/rain_percent", 90f)), 0f };
            MathType.GetMethod("TryReadPrecipitation").Invoke(null, args);
            Assert.That((float)args[1], Is.EqualTo(.9f).Within(1e-5f), "The larger of the aircraft and regional values, as the bridge's picture.");
            // Live X-Plane 12 below a raining BKN layer: no rain on the aircraft, 50 % regional rain. The radar must still paint it.
            args = new object[] { Weather(("sim/weather/aircraft/precipitation_on_aircraft_ratio", 0f), ("sim/weather/region/rain_percent", .5f)), 0f };
            Assert.That(MathType.GetMethod("TryReadPrecipitation").Invoke(null, args), Is.True);
            Assert.That((float)args[1], Is.EqualTo(.5f).Within(1e-5f));
            args = new object[] { Weather(("sim/weather/aircraft/precipitation_on_aircraft_ratio", .7f), ("sim/weather/region/rain_percent", .2f)), 0f };
            MathType.GetMethod("TryReadPrecipitation").Invoke(null, args);
            Assert.That((float)args[1], Is.EqualTo(.7f).Within(1e-5f), "Rain on the aircraft is never hidden by a drier region value.");
            args = new object[] { Weather(("sim/weather/temperature_ambient_c", 12f)), 0f };
            Assert.That(MathType.GetMethod("TryReadPrecipitation").Invoke(null, args), Is.False);
        }

        [Test]
        public void RadarPicture_PaintsRegionalRainWhenNoneFallsOnTheAircraft()
        {
            var bridgeType = Type.GetType("FAA.XPlaneIntegration.Runtime.XPlane12ApiHudBridge, Assembly-CSharp", true);
            var go = new GameObject("Inactive bridge"); go.SetActive(false);
            try
            {
                var bridge = go.AddComponent(bridgeType);
                const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                object snapshot = bridgeType.GetField("_snapshot", any).GetValue(bridge);
                var weather = (Dictionary<string, float>)snapshot.GetType().GetField("Weather").GetValue(snapshot);
                weather["sim/weather/aircraft/precipitation_on_aircraft_ratio"] = 0f;
                weather["sim/weather/region/rain_percent"] = .5f;
                object metrics = bridgeType.GetMethod("ReadStreamWeatherMetrics", any).Invoke(bridge, null);
                Assert.That((float)metrics.GetType().GetField("Precipitation").GetValue(metrics), Is.EqualTo(.5f).Within(1e-5f),
                    "X-Plane reports 0 on the aircraft below a raining layer; the radar picture must still show the regional rain.");
                weather["sim/weather/aircraft/precipitation_on_aircraft_ratio"] = .8f;
                metrics = bridgeType.GetMethod("ReadStreamWeatherMetrics", any).Invoke(bridge, null);
                Assert.That((float)metrics.GetType().GetField("Precipitation").GetValue(metrics), Is.EqualTo(.8f).Within(1e-5f));
            }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }
    }
}
