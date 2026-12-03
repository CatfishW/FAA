using System.Collections.Generic;
using UnityEngine;

namespace WeatherRadar
{
    /// <summary>
    /// One precipitation cell found in a published weather-radar picture (the heading-up sector raster the 2D panel shows).
    /// Offsets are in the picture's own axes at publication time: X to the right of the aircraft heading, Y ahead.
    /// </summary>
    public struct WeatherRadarCell
    {
        /// <summary>Highest palette level inside the cell (1 light, 2 moderate, 3 heavy, 4 extreme).</summary>
        public int Level;
        /// <summary>Member pixels (palette level 1 or above, inside the scan sector).</summary>
        public int Pixels;
        /// <summary>Area-weighted centroid: X right of heading, Y ahead, nautical miles.</summary>
        public Vector2 OffsetNM;
        /// <summary>Range of the centroid from the aircraft, nautical miles.</summary>
        public float RangeNM;
        /// <summary>Bearing of the centroid relative to the heading the picture was drawn for, degrees (+ right).</summary>
        public float RelativeBearing;
        /// <summary>Radius of the circle with the cell's area, nautical miles.</summary>
        public float RadiusNM;
        public float MinRangeNM, MaxRangeNM, MinBearing, MaxBearing;
    }

    /// <summary>
    /// Pixel geometry of the dataref weather picture, identical to the renderer in XPlane12ApiHudBridge
    /// (DrawModernWeatherReturns: origin (width/2, round(height x OriginHeight)), radius height x Radius, +-HalfAngle sector)
    /// and to the vector face (XPlaneWeatherRadarFace) that draws the range rings over the same rectangle.
    /// </summary>
    public static class WeatherRadarPictureGeometry
    {
        /// <summary>Per-channel tolerance when a non-palette raster is classified (exact palette pixels always match).</summary>
        public const int PaletteTolerance = 40;

        public static Vector2 OriginPixel(int width, int height) =>
            new Vector2(width / 2, Mathf.RoundToInt(height * XPlaneWeatherRadarGeometry.OriginHeight));

        public static float RadiusPixels(int height) => height * XPlaneWeatherRadarGeometry.Radius;

        /// <summary>Range (NM) and relative bearing (deg, + right) of texture pixel (x, y); false outside the scan sector.</summary>
        public static bool TryPixelToPolar(float x, float y, int width, int height, float displayRangeNM, out float rangeNM, out float bearing)
        {
            Vector2 origin = OriginPixel(width, height);
            float radius = RadiusPixels(height), dx = x - origin.x, dy = y - origin.y, r = Mathf.Sqrt(dx * dx + dy * dy);
            rangeNM = radius > 0f ? r / radius * Mathf.Max(0f, displayRangeNM) : 0f;
            bearing = Mathf.Atan2(dx, dy) * Mathf.Rad2Deg;
            return radius > 0f && dy >= 0f && r <= radius && Mathf.Abs(bearing) <= XPlaneWeatherRadarGeometry.HalfAngle;
        }

        /// <summary>Texture pixel of a return at <paramref name="rangeNM"/> and relative <paramref name="bearing"/>.</summary>
        public static Vector2 PolarToPixel(float rangeNM, float bearing, int width, int height, float displayRangeNM)
        {
            float radius = RadiusPixels(height) * (displayRangeNM > 0f ? rangeNM / displayRangeNM : 0f);
            return XPlaneWeatherRadarGeometry.Point(OriginPixel(width, height), radius, bearing);
        }

        /// <summary>
        /// Position of a return inside the displayed picture rectangle (0..1 on both axes), using the vector face's geometry
        /// (origin at OriginHeight of the height, radius Radius of the height). <paramref name="aspect"/> is width/height.
        /// The panel can be resized or moved: the face and the picture share this normalized frame, so a return keeps its range ring.
        /// </summary>
        public static Vector2 PolarToNormalized(float rangeNM, float bearing, float aspect, float displayRangeNM)
        {
            float r = XPlaneWeatherRadarGeometry.Radius * (displayRangeNM > 0f ? rangeNM / displayRangeNM : 0f), b = bearing * Mathf.Deg2Rad;
            return new Vector2(.5f + Mathf.Sin(b) * r / Mathf.Max(.01f, aspect), XPlaneWeatherRadarGeometry.OriginHeight + Mathf.Cos(b) * r);
        }

        /// <summary>Inverse of <see cref="PolarToNormalized"/>.</summary>
        public static void NormalizedToPolar(Vector2 uv, float aspect, float displayRangeNM, out float rangeNM, out float bearing)
        {
            float x = (uv.x - .5f) * aspect, y = uv.y - XPlaneWeatherRadarGeometry.OriginHeight;
            rangeNM = new Vector2(x, y).magnitude / XPlaneWeatherRadarGeometry.Radius * displayRangeNM;
            bearing = Mathf.Atan2(x, y) * Mathf.Rad2Deg;
        }

        /// <summary>
        /// Palette level of a pixel: exact WeatherRadarPalette colours (what the procedural picture contains), otherwise the
        /// nearest level within <see cref="PaletteTolerance"/> per channel; 0 for no return, transparent or backdrop pixels.
        /// </summary>
        public static int PaletteLevel(Color32 c)
        {
            if (c.a < 128) return 0;
            int best = 0, bestDistance = int.MaxValue;
            for (int level = 1; level <= WeatherRadarPalette.MaxLevel; level++)
            {
                Color32 p = WeatherRadarPalette.ForLevel(level);
                int dr = Mathf.Abs(c.r - p.r), dg = Mathf.Abs(c.g - p.g), db = Mathf.Abs(c.b - p.b);
                if (dr > PaletteTolerance || dg > PaletteTolerance || db > PaletteTolerance) continue;
                int distance = dr + dg + db;
                if (distance < bestDistance) { bestDistance = distance; best = level; }
            }
            return best;
        }
    }

    /// <summary>
    /// Finds precipitation cells in the picture the 2D panel shows, so a 3D presentation can place exactly the same cells.
    /// 8-connected components of palette pixels (at or above a minimum level) inside the scan sector; each component is one cell
    /// with its highest level. Pixel coordinates are sampled exactly as the renderer samples them (pixel index, no half-texel shift).
    /// Buffers are reused between calls (one allocation per picture size).
    /// </summary>
    public sealed class WeatherRadarCellExtractor
    {
        private int[] _labels = new int[0];
        private int[] _stack = new int[0];
        private byte[] _levels = new byte[0];
        private bool[] _sector = new bool[0];
        private int _sectorWidth, _sectorHeight;

        /// <param name="minimumLevel">Only pixels at or above this palette level form cells (2 = moderate cores, ignoring light rain areas).</param>
        public int Extract(Color32[] pixels, int width, int height, float displayRangeNM, List<WeatherRadarCell> into, int minPixels = 4,
            int minimumLevel = 1)
        {
            if (into == null) return 0;
            into.Clear();
            if (pixels == null || width <= 0 || height <= 0 || pixels.Length < width * height ||
                float.IsNaN(displayRangeNM) || float.IsInfinity(displayRangeNM) || displayRangeNM <= 0f) return 0;
            int n = width * height;
            if (_labels.Length < n) { _labels = new int[n]; _stack = new int[n]; _levels = new byte[n]; }
            if (_sectorWidth != width || _sectorHeight != height || _sector.Length < n)
            {
                // The scan-sector mask depends only on the picture size (not on range), so it is built once per size.
                _sector = new bool[n]; _sectorWidth = width; _sectorHeight = height;
                for (int i = 0; i < n; i++) _sector[i] = WeatherRadarPictureGeometry.TryPixelToPolar(i % width, i / width, width, height, 1f, out _, out _);
            }
            Vector2 origin = WeatherRadarPictureGeometry.OriginPixel(width, height);
            float radius = WeatherRadarPictureGeometry.RadiusPixels(height), nmPerPixel = displayRangeNM / Mathf.Max(1f, radius);
            for (int i = 0; i < n; i++)
            {
                _labels[i] = 0;
                int level = _sector[i] ? WeatherRadarPictureGeometry.PaletteLevel(pixels[i]) : 0;
                _levels[i] = (byte)(level >= minimumLevel ? level : 0);
            }
            int label = 0;
            for (int seed = 0; seed < n; seed++)
            {
                if (_levels[seed] == 0 || _labels[seed] != 0) continue;
                label++;
                int top = 0, count = 0, maxLevel = 0;
                double sx = 0, sy = 0;
                float minRange = float.PositiveInfinity, maxRange = 0f, minBearing = float.PositiveInfinity, maxBearing = float.NegativeInfinity;
                _stack[top++] = seed; _labels[seed] = label;
                while (top > 0)
                {
                    int i = _stack[--top], x = i % width, y = i / width;
                    count++;
                    maxLevel = Mathf.Max(maxLevel, _levels[i]);
                    float ex = (x - origin.x) * nmPerPixel, ey = (y - origin.y) * nmPerPixel;
                    sx += ex; sy += ey;
                    float r = Mathf.Sqrt(ex * ex + ey * ey), b = Mathf.Atan2(ex, ey) * Mathf.Rad2Deg;
                    minRange = Mathf.Min(minRange, r); maxRange = Mathf.Max(maxRange, r);
                    minBearing = Mathf.Min(minBearing, b); maxBearing = Mathf.Max(maxBearing, b);
                    for (int oy = -1; oy <= 1; oy++)
                    for (int ox = -1; ox <= 1; ox++)
                    {
                        int nx = x + ox, ny = y + oy;
                        if ((ox == 0 && oy == 0) || nx < 0 || ny < 0 || nx >= width || ny >= height) continue;
                        int j = ny * width + nx;
                        if (_levels[j] == 0 || _labels[j] != 0) continue;
                        _labels[j] = label;
                        _stack[top++] = j;
                    }
                }
                if (count < Mathf.Max(1, minPixels)) continue;
                var centroid = new Vector2((float)(sx / count), (float)(sy / count));
                into.Add(new WeatherRadarCell
                {
                    Level = maxLevel, Pixels = count, OffsetNM = centroid, RangeNM = centroid.magnitude,
                    RelativeBearing = Mathf.Atan2(centroid.x, centroid.y) * Mathf.Rad2Deg,
                    RadiusNM = Mathf.Sqrt(count / Mathf.PI) * nmPerPixel,
                    MinRangeNM = minRange, MaxRangeNM = maxRange, MinBearing = minBearing, MaxBearing = maxBearing
                });
            }
            return into.Count;
        }
    }
}
