using System;
using System.Collections;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

namespace FAA.Customization.Tests
{
    /// <summary>
    /// 2D weather radar panel: a return keeps its range ring and bearing in the texture and in the vector face at any panel size and
    /// range; picture freshness follows the HUD limit; the provenance line says what is X-Plane data and what is synthesized.
    /// </summary>
    public class FaaWeatherPanelGeometryTests
    {
        private static Type Geometry => Type.GetType("WeatherRadar.WeatherRadarPictureGeometry, WeatherRadar", true);
        private static Type FaceGeometry => Type.GetType("WeatherRadar.XPlaneWeatherRadarGeometry, WeatherRadar", true);
        private static Type Presentation => Type.GetType("FAA.Customization.FaaRadarPresentation, Assembly-CSharp", true);
        private static Type Palette => Type.GetType("WeatherRadar.WeatherRadarPalette, WeatherRadar", true);

        private static object G(string name, params object[] args) => Geometry.GetMethod(name).Invoke(null, args);

        [TestCase(512, 362, 40f)]
        [TestCase(724, 512, 160f)]
        [TestCase(256, 181, 10f)]
        public void PixelAndPolar_AreInverse(int w, int h, float range)
        {
            foreach (float bearing in new[] { -50f, -20f, 0f, 33f, 54f })
            foreach (float fraction in new[] { .1f, .5f, .9f })
            {
                var p = (Vector2)G("PolarToPixel", fraction * range, bearing, w, h, range);
                var args = new object[] { p.x, p.y, w, h, range, 0f, 0f };
                Assert.That(G("TryPixelToPolar", args), Is.True);
                Assert.That((float)args[5], Is.EqualTo(fraction * range).Within(range * 1e-4f));
                Assert.That((float)args[6], Is.EqualTo(bearing).Within(.01f));
            }
            var outside = new object[] { (float)w / 2, (float)h - 1f, w, h, range, 0f, 0f };
            Assert.That(G("TryPixelToPolar", outside), Is.EqualTo(h - 1f - Mathf.RoundToInt(h * .09f) <= h * .84f));
            var behind = new object[] { (float)w / 2, 0f, w, h, range, 0f, 0f };
            Assert.That(G("TryPixelToPolar", behind), Is.False, "Nothing behind the antenna.");
        }

        /// <summary>
        /// The texture is shown in a rect with its own aspect (AspectRatioFitter) and the face draws rings in the same normalized frame,
        /// so resizing or moving the panel cannot move a return off its ring. The only offset is the renderer's integer origin row and
        /// pixel-index sampling: under one texel.
        /// </summary>
        [TestCase(512, 362)]
        [TestCase(724, 512)]
        public void TextureAndFace_AgreeWithinOneTexelAtAnyPanelSize(int w, int h)
        {
            float aspect = w / (float)h, range = 80f;
            foreach (Vector2 panel in new[] { new Vector2(220f, 220f / aspect), new Vector2(600f, 600f / aspect), new Vector2(1400f, 1400f / aspect) })
            foreach (float bearing in new[] { -55f, -30f, 0f, 45f })
            foreach (float r in new[] { 20f, 40f, 79f })
            {
                var texel = (Vector2)G("PolarToPixel", r, bearing, w, h, range);
                Vector2 shown = new Vector2((texel.x + .5f) / w, (texel.y + .5f) / h);
                var face = (Vector2)G("PolarToNormalized", r, bearing, aspect, range);
                Assert.That(Mathf.Abs(shown.x - face.x) * w, Is.LessThanOrEqualTo(1f), $"{panel} {bearing} {r}");
                Assert.That(Mathf.Abs(shown.y - face.y) * h, Is.LessThanOrEqualTo(1f), $"{panel} {bearing} {r}");
                // In panel units the error shrinks or grows with the panel, never more than one texel's size.
                Assert.That(Vector2.Distance(Vector2.Scale(shown, panel), Vector2.Scale(face, panel)), Is.LessThanOrEqualTo(1.5f * panel.y / h));
                var args = new object[] { face, aspect, range, 0f, 0f };
                G("NormalizedToPolar", args);
                Assert.That((float)args[3], Is.EqualTo(r).Within(.01f));
                Assert.That((float)args[4], Is.EqualTo(bearing).Within(.01f));
            }
        }

        [TestCase(10f)]
        [TestCase(40f)]
        [TestCase(160f)]
        [TestCase(320f)]
        public void RingLabels_MatchTheScaleAtEveryRange(float range)
        {
            var ring = FaceGeometry.GetMethod("RangeAtRing");
            Assert.That(ring.Invoke(null, new object[] { range, 2, 4 }), Is.EqualTo(range * .5f));
            Assert.That(ring.Invoke(null, new object[] { range, 4, 4 }), Is.EqualTo(range));
            // A return at the labelled half range sits exactly on ring 2 of the face.
            var half = (Vector2)G("PolarToNormalized", range * .5f, 0f, 724f / 512f, range);
            float radius = (float)FaceGeometry.GetField("Radius").GetRawConstantValue(), origin = (float)FaceGeometry.GetField("OriginHeight").GetRawConstantValue();
            Assert.That(half.y - origin, Is.EqualTo(radius * 2f / 4f).Within(1e-5f));
        }

        [Test]
        public void Extractor_FindsDrawnCellsAtTheirRangeAndBearing()
        {
            const int w = 512, h = 362; const float range = 40f;
            var pixels = new Color32[w * h];
            for (int i = 0; i < pixels.Length; i++) pixels[i] = (Color32)Palette.GetField("NoReturn").GetValue(null);
            Paint(pixels, w, h, range, 12f, -25f, 1.2f, 2);
            Paint(pixels, w, h, range, 30f, 20f, 2f, 3);
            Paint(pixels, w, h, range, 20f, 5f, 1f, 1);
            var cells = FaaWeatherConformalTests.Extract(pixels, range, 1);
            Assert.That(cells.Count, Is.EqualTo(3));
            var moderate = FaaWeatherConformalTests.Extract(pixels, range, 2);
            Assert.That(moderate.Count, Is.EqualTo(2), "Light-rain areas are not cores.");
            foreach (object cell in cells)
            {
                int level = FaaWeatherConformalTests.C<int>(cell, "Level");
                float r = FaaWeatherConformalTests.C<float>(cell, "RangeNM"), b = FaaWeatherConformalTests.C<float>(cell, "RelativeBearing");
                float radius = FaaWeatherConformalTests.C<float>(cell, "RadiusNM");
                (float er, float eb, float erad) = level == 2 ? (12f, -25f, 1.2f) : level == 3 ? (30f, 20f, 2f) : (20f, 5f, 1f);
                float nmPerPixel = range / (h * .84f);
                Assert.That(r, Is.EqualTo(er).Within(nmPerPixel), "level " + level);
                Assert.That(b, Is.EqualTo(eb).Within(Mathf.Rad2Deg * nmPerPixel / er + .1f), "level " + level);
                Assert.That(radius, Is.EqualTo(erad).Within(2f * nmPerPixel), "level " + level);
            }
        }

        private static void Paint(Color32[] pixels, int w, int h, float range, float r, float bearing, float radiusNm, int level)
        {
            var centre = (Vector2)G("PolarToPixel", r, bearing, w, h, range);
            float rp = radiusNm / range * h * .84f;
            Color32 color = (Color32)Palette.GetMethod("ForLevel").Invoke(null, new object[] { level });
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                if ((new Vector2(x, y) - centre).sqrMagnitude <= rp * rp) pixels[y * w + x] = color;
        }

        // ---- Freshness and provenance ------------------------------------------------------------------

        [TestCase(true, .4f, true, 1.2f, false, true)]
        [TestCase(true, 1.4f, true, 1.2f, false, false)]   // packet older than a_max
        [TestCase(false, .1f, true, .5f, false, false)]    // feed unhealthy
        [TestCase(true, .4f, false, .5f, false, false)]    // no X-Plane weather values
        [TestCase(true, .4f, true, 3.1f, false, false)]    // picture not republished
        [TestCase(true, .4f, true, -1f, false, false)]     // never received a picture
        [TestCase(true, .4f, true, -1f, true, true)]       // standby / power off needs no picture
        public void WeatherFreshness_UsesTheHudLimit(bool healthy, float age, bool values, float pictureAge, bool standby, bool fresh)
        {
            Assert.That(Presentation.GetMethod("WeatherFresh").Invoke(null, new object[] { healthy, age, values, pictureAge, standby }), Is.EqualTo(fresh));
            Assert.That(Presentation.GetField("WeatherMaximumPacketAgeSeconds").GetRawConstantValue(), Is.EqualTo(1f));
        }

        [Test]
        public void StaleWeather_IsWithdrawnNotFrozen()
        {
            var resolve = Presentation.GetMethod("ResolveState");
            Assert.That(resolve.Invoke(null, new object[] { true, true, false, true, false, false }).ToString(), Is.EqualTo("Stale"));
            Assert.That(resolve.Invoke(null, new object[] { true, true, false, false, false, false }).ToString(), Is.EqualTo("Waiting"));
        }

        [TestCase(false, true, true, 62, "CELLS SIMULATED", "X-PLANE PRECIP 62%")]
        [TestCase(false, true, false, 0, "CELLS SIMULATED", null)]
        [TestCase(true, true, true, 40, "SYNTHETIC CELLS", "NOT X-PLANE WX")]
        [TestCase(false, false, true, 40, "X-PLANE RADAR RASTER", null)]
        public void Provenance_SaysWhatIsRealAndWhatIsSynthesized(bool training, bool procedural, bool hasRain, int percent, string first, string second)
        {
            var parts = new string[2];
            Presentation.GetMethod("ProvenanceParts").Invoke(null, new object[] { parts, training, procedural, hasRain, percent });
            Assert.That(parts[0], Is.EqualTo(first));
            Assert.That(parts[1], Is.EqualTo(second));
            // The caveat comes first, so it survives the narrowest footer.
            string narrow = (string)Presentation.GetMethod("ComposeFooter").Invoke(null, new object[] { parts, 2, 160f, 15f });
            Assert.That(narrow, Does.StartWith(first));
        }

        [Test]
        public void WeatherFooter_CarriesTheProvenanceRowWithoutOverlap()
        {
            var go = new GameObject("Weather Provenance Footer Test", typeof(RectTransform));
            try
            {
                go.GetComponent<RectTransform>().sizeDelta = new Vector2(260f, 260f);
                var panel = go.AddComponent(Presentation);
                var kind = Type.GetType("FAA.Customization.FaaRadarKind, Assembly-CSharp", true);
                Presentation.GetMethod("Configure").Invoke(panel, new[] { Enum.Parse(kind, "Weather"), null });
                var footer = (RectTransform)go.transform.Find("Radar Status Footer");
                var provenance = footer.Find("Provenance").GetComponent<TMPro.TMP_Text>();
                var range = footer.Find("Range").GetComponent<TMPro.TMP_Text>();
                Assert.That(provenance.gameObject.activeSelf, Is.True);
                Assert.That(provenance.text, Does.StartWith("CELLS SIMULATED"), "Outside Play the procedural picture is assumed (preview).");
                Assert.That(provenance.fontSize, Is.GreaterThanOrEqualTo(15f));
                Assert.That(provenance.rectTransform.anchoredPosition.y + provenance.rectTransform.rect.height * .5f,
                    Is.LessThanOrEqualTo(range.rectTransform.anchoredPosition.y - range.rectTransform.rect.height * .5f + .01f), "Own row under range/mode.");
                Assert.That(footer.rect.height, Is.GreaterThanOrEqualTo(provenance.rectTransform.rect.height + range.rectTransform.rect.height));
                Assert.That(Presentation.GetProperty("FooterPlateHeight").GetValue(panel), Is.EqualTo(footer.rect.height));
            }
            finally { UnityEngine.Object.DestroyImmediate(go); }
        }
    }
}
