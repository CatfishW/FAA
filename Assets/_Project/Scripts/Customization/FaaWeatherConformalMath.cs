using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace FAA.Customization
{
    /// <summary>METAR-style cloud amount from a coverage fraction (oktas rounded to the nearest eighth).</summary>
    public enum FaaCloudCoverage { None = 0, Few = 1, Scattered = 2, Broken = 3, Overcast = 4 }

    /// <summary>Where the ownship is relative to a cloud layer (validated geometric altitude against the layer's MSL base/top).</summary>
    public enum FaaCloudProximity { Clear = 0, NearBase = 1, NearTop = 2, Inside = 3, AboveBaseTopUnknown = 4 }

    /// <summary>
    /// Qualification of the conformal weather picture, evaluated every frame (thesis Eq. fresh, a_max = 1 s):
    /// Off (toggle off), NoFeed (nothing ever received: draw nothing), NoAttitude (the conformal frame itself is invalid; the
    /// central ATT flag covers it), Stale (packet age above a_max or feed unhealthy), NoWeather (fresh feed but no X-Plane cloud
    /// or precipitation datarefs), Invalid (cloud values present but outside physical limits), Live.
    /// </summary>
    public enum FaaWeatherDataState { Off = 0, NoFeed = 1, NoAttitude = 2, Stale = 3, NoWeather = 4, Invalid = 5, Live = 6 }

    /// <summary>One X-Plane 12 regional cloud layer as read from the bridge snapshot (feet MSL, geometric like the HUD's altitude).</summary>
    public struct FaaCloudLayer
    {
        public int Index;
        public float Coverage;
        public FaaCloudCoverage Code;
        public bool BaseKnown, TopKnown;
        public float BaseFeet, TopFeet;
        public bool Meaningful => Code != FaaCloudCoverage.None;
    }

    /// <summary>A precipitation cell fixed to the earth: east/north offset (NM) from a geographic reference.</summary>
    public struct FaaWeatherGeoCell
    {
        public int Level;
        public Vector2 EastNorthNM;
        public float RadiusNM;
    }

    /// <summary>
    /// Pure geometry and data rules for the conformal weather layer (FaaWeatherConformalLayer). Unity axes: east X, up Y, north Z.
    /// Research simulator presentation; not certified weather-avoidance information.
    /// </summary>
    public static class FaaWeatherConformalMath
    {
        public const float FeetToMeters = .3048f, MetersPerNauticalMile = 1852f;
        /// <summary>Mean earth radius, the same constant as the traffic scope's haversine (thesis Eq. haversine).</summary>
        public const float EarthRadiusMeters = 6371000f;
        /// <summary>Freshness limit for conformal data (thesis section on validity: a_max = 1 s).</summary>
        public const float MaximumPacketAgeSeconds = 1f;
        /// <summary>A cloud surface (base or top) is drawn only within this height of the ownship.</summary>
        public const float DefaultVerticalWindowFeet = 3000f;
        /// <summary>Caution when the ownship is within this height of a base or top, or inside a layer.</summary>
        public const float NearLayerFeet = 500f;
        /// <summary>Plausible X-Plane cloud heights (m MSL): anything outside is treated as invalid data, never drawn.</summary>
        public const float MinimumCloudMeters = -500f, MaximumCloudMeters = 25000f;

        public const string CoverageKey = "sim/weather/region/cloud_coverage_percent[", BaseKey = "sim/weather/region/cloud_base_msl_m[",
            TopKey = "sim/weather/region/cloud_tops_msl_m[";
        public static readonly string[] PrecipitationKeys =
        {
            "sim/weather/aircraft/precipitation_on_aircraft_ratio", "sim/weather/precipitation_on_aircraft_ratio",
            "sim/weather/region/rain_percent", "sim/weather/rain_percent"
        };
        private static readonly string[] CoverageKeys = { CoverageKey + "0]", CoverageKey + "1]", CoverageKey + "2]" };
        private static readonly string[] BaseKeys = { BaseKey + "0]", BaseKey + "1]", BaseKey + "2]" };
        private static readonly string[] TopKeys = { TopKey + "0]", TopKey + "1]", TopKey + "2]" };

        public static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

        // ---- Coverage -----------------------------------------------------------------------------------------

        /// <summary>
        /// X-Plane 12 publishes cloud_coverage_percent as a 0..1 ratio despite its name; a 0..100 value is also accepted.
        /// Anything else (negative, above 100, NaN) is invalid.
        /// </summary>
        public static bool TryNormalizeCoverage(float raw, out float fraction)
        {
            fraction = 0f;
            if (!Finite(raw) || raw < 0f || raw > 100f) return false;
            fraction = raw <= 1f ? raw : raw / 100f;
            return true;
        }

        /// <summary>Nearest okta: 0 none, 1-2 FEW, 3-4 SCT, 5-7 BKN, 8 OVC (METAR convention, FMH-1).</summary>
        public static FaaCloudCoverage CoverageCode(float fraction)
        {
            if (!Finite(fraction) || fraction < 0f) return FaaCloudCoverage.None;
            int oktas = Mathf.Clamp(Mathf.RoundToInt(Mathf.Clamp01(fraction) * 8f), 0, 8);
            return oktas == 0 ? FaaCloudCoverage.None : oktas <= 2 ? FaaCloudCoverage.Few : oktas <= 4 ? FaaCloudCoverage.Scattered
                : oktas <= 7 ? FaaCloudCoverage.Broken : FaaCloudCoverage.Overcast;
        }

        public static string CodeText(FaaCloudCoverage code) => code switch
        {
            FaaCloudCoverage.Few => "FEW", FaaCloudCoverage.Scattered => "SCT", FaaCloudCoverage.Broken => "BKN",
            FaaCloudCoverage.Overcast => "OVC", _ => "SKC"
        };

        // ---- Snapshot parsing ---------------------------------------------------------------------------------

        /// <summary>True when the snapshot holds any X-Plane weather value this layer can use (cloud cover or precipitation).</summary>
        public static bool HasWeatherValues(IDictionary<string, float> weather)
        {
            if (weather == null || weather.Count == 0) return false;
            for (int i = 0; i < CoverageKeys.Length; i++) if (weather.ContainsKey(CoverageKeys[i])) return true;
            for (int i = 0; i < PrecipitationKeys.Length; i++) if (weather.ContainsKey(PrecipitationKeys[i])) return true;
            return false;
        }

        /// <summary>True when the snapshot carries X-Plane cloud coverage (the layer picture can be qualified as live or clear).</summary>
        public static bool HasCloudValues(IDictionary<string, float> weather)
        {
            if (weather == null || weather.Count == 0) return false;
            for (int i = 0; i < CoverageKeys.Length; i++) if (weather.ContainsKey(CoverageKeys[i])) return true;
            return false;
        }

        /// <summary>
        /// Reads up to three X-Plane 12 regional layers into <paramref name="into"/> (index order). Returns false when a present value
        /// is invalid (non-finite, outside physical limits, top below base): the caller withdraws the layer picture and flags it.
        /// A layer without a base cannot be placed and is reported with BaseKnown = false.
        /// </summary>
        public static bool TryReadLayers(IDictionary<string, float> weather, FaaCloudLayer[] into, out int count)
        {
            count = 0;
            if (into == null) return false;
            bool valid = true;
            for (int i = 0; i < 3 && i < into.Length; i++)
            {
                var layer = new FaaCloudLayer { Index = i };
                if (weather != null && weather.TryGetValue(CoverageKeys[i], out float raw))
                {
                    if (TryNormalizeCoverage(raw, out float fraction)) { layer.Coverage = fraction; layer.Code = CoverageCode(fraction); }
                    else valid = false;
                }
                if (weather != null && weather.TryGetValue(BaseKeys[i], out float baseMeters))
                {
                    if (Finite(baseMeters) && baseMeters >= MinimumCloudMeters && baseMeters <= MaximumCloudMeters)
                    { layer.BaseKnown = true; layer.BaseFeet = baseMeters / FeetToMeters; }
                    else if (layer.Meaningful) valid = false;
                }
                if (weather != null && weather.TryGetValue(TopKeys[i], out float topMeters))
                {
                    if (Finite(topMeters) && topMeters >= MinimumCloudMeters && topMeters <= MaximumCloudMeters &&
                        (!layer.BaseKnown || topMeters / FeetToMeters >= layer.BaseFeet - .01f))
                    { layer.TopKnown = true; layer.TopFeet = topMeters / FeetToMeters; }
                    else if (layer.Meaningful) valid = false;
                }
                into[count++] = layer;
            }
            return valid;
        }

        /// <summary>Feet rounded to the nearest 100 (cloud heights are reported in hundreds of feet).</summary>
        public static int RoundHundreds(float feet) => Finite(feet) ? Mathf.RoundToInt(feet / 100f) * 100 : 0;

        /// <summary>"BKN 3500-5500 FT MSL", or "BKN 3500 FT MSL TOP --" when X-Plane gives no top.</summary>
        public static string LayerLabel(in FaaCloudLayer layer)
        {
            string code = CodeText(layer.Code), b = layer.BaseKnown ? RoundHundreds(layer.BaseFeet).ToString(CultureInfo.InvariantCulture) : "--";
            return layer.TopKnown
                ? code + " " + b + "-" + RoundHundreds(layer.TopFeet).ToString(CultureInfo.InvariantCulture) + " FT MSL"
                : code + " " + b + " FT MSL TOP --";
        }

        // ---- Vertical window and caution -----------------------------------------------------------------------

        public static bool SurfaceInWindow(float surfaceFeet, float ownFeet, float windowFeet) =>
            Finite(surfaceFeet) && Finite(ownFeet) && Mathf.Abs(surfaceFeet - ownFeet) <= Mathf.Max(0f, windowFeet);

        /// <summary>
        /// Inside when base &lt;= own &lt;= top; near a base or top within <paramref name="nearFeet"/>; at or above a base with an unknown
        /// top is reported separately (it may be inside). <paramref name="distanceFeet"/> is the vertical distance to the nearer surface.
        /// </summary>
        public static FaaCloudProximity Proximity(in FaaCloudLayer layer, float ownFeet, float nearFeet, out float distanceFeet)
        {
            distanceFeet = float.PositiveInfinity;
            if (!layer.Meaningful || !layer.BaseKnown || !Finite(ownFeet)) return FaaCloudProximity.Clear;
            float toBase = layer.BaseFeet - ownFeet;
            if (layer.TopKnown)
            {
                float toTop = ownFeet - layer.TopFeet;
                if (toBase <= 0f && toTop <= 0f) { distanceFeet = Mathf.Min(-toBase, -toTop); return FaaCloudProximity.Inside; }
                if (toBase > 0f && toBase <= nearFeet) { distanceFeet = toBase; return FaaCloudProximity.NearBase; }
                if (toTop > 0f && toTop <= nearFeet) { distanceFeet = toTop; return FaaCloudProximity.NearTop; }
                return FaaCloudProximity.Clear;
            }
            if (toBase <= 0f) { distanceFeet = -toBase; return FaaCloudProximity.AboveBaseTopUnknown; }
            if (toBase <= nearFeet) { distanceFeet = toBase; return FaaCloudProximity.NearBase; }
            return FaaCloudProximity.Clear;
        }

        /// <summary>Amber caution wording; null when clear.</summary>
        public static string CautionText(in FaaCloudLayer layer, FaaCloudProximity proximity, float distanceFeet)
        {
            string code = CodeText(layer.Code);
            int d = Mathf.Max(0, RoundHundreds(distanceFeet));
            switch (proximity)
            {
                case FaaCloudProximity.Inside: return "IN " + code + " LAYER";
                // Within 50 ft the distance rounds to 0: say "AT", never "0 FT ABOVE" (that surface is not drawn either).
                case FaaCloudProximity.NearBase: return d == 0 ? "AT " + code + " BASE" : code + " BASE " + d.ToString(CultureInfo.InvariantCulture) + " FT ABOVE";
                case FaaCloudProximity.NearTop: return d == 0 ? "AT " + code + " TOP" : code + " TOP " + d.ToString(CultureInfo.InvariantCulture) + " FT BELOW";
                case FaaCloudProximity.AboveBaseTopUnknown: return "ABOVE " + code + " BASE - TOP UNKNOWN";
                default: return null;
            }
        }

        // ---- Layer-plane geometry (projected exactly like the horizon and ladder) ------------------------------

        /// <summary>Drop of a level surface below the local horizontal at <paramref name="rangeMeters"/> (spherical earth, no refraction).</summary>
        public static float CurvatureDropMeters(float rangeMeters) =>
            Finite(rangeMeters) ? rangeMeters * rangeMeters / (2f * EarthRadiusMeters) : 0f;

        /// <summary>Elevation angle (deg) of a point on a constant-MSL surface <paramref name="deltaHeightMeters"/> above the eye.</summary>
        public static float ElevationDegrees(float deltaHeightMeters, float rangeMeters)
        {
            if (!Finite(deltaHeightMeters) || !Finite(rangeMeters) || rangeMeters <= 0f) return float.NaN;
            return Mathf.Atan2(deltaHeightMeters - CurvatureDropMeters(rangeMeters), rangeMeters) * Mathf.Rad2Deg;
        }

        /// <summary>
        /// Earth-referenced unit vector (E, U, N) to a point at horizontal range and true bearing on the surface
        /// <paramref name="deltaHeightMeters"/> above the eye: FaaRotorcraftCueMath.EarthRay(elevation, bearing). The projection
        /// through the camera (rotation and unjittered projection) is then identical to the horizon and pitch ladder.
        /// </summary>
        public static Vector3 SurfaceDirection(float deltaHeightMeters, float rangeMeters, float trueBearingDegrees)
        {
            float elevation = ElevationDegrees(deltaHeightMeters, rangeMeters);
            return Finite(elevation) ? FaaRotorcraftCueMath.EarthRay(elevation, trueBearingDegrees) : Vector3.zero;
        }

        /// <summary>Range (m) at which a surface <paramref name="deltaHeightMeters"/> away appears at |elevation| = <paramref name="elevationDegrees"/>.</summary>
        public static float RangeForElevation(float deltaHeightMeters, float elevationDegrees)
        {
            float t = Mathf.Tan(Mathf.Clamp(Mathf.Abs(elevationDegrees), .01f, 89f) * Mathf.Deg2Rad);
            return Mathf.Abs(deltaHeightMeters) / t;
        }

        // ---- Qualification ---------------------------------------------------------------------------------------

        public static FaaWeatherDataState Qualify(bool enabled, bool everReceived, bool feedHealthy, float packetAge, bool liveAttitude,
            bool hasWeatherValues, bool weatherValid, float maximumAge = MaximumPacketAgeSeconds)
        {
            if (!enabled) return FaaWeatherDataState.Off;
            if (!everReceived) return FaaWeatherDataState.NoFeed;
            if (!FaaRotorcraftCueMath.Fresh(feedHealthy, packetAge, maximumAge)) return FaaWeatherDataState.Stale;
            if (!liveAttitude) return FaaWeatherDataState.NoAttitude;
            if (!hasWeatherValues) return FaaWeatherDataState.NoWeather;
            return weatherValid ? FaaWeatherDataState.Live : FaaWeatherDataState.Invalid;
        }

        /// <summary>Boxed amber flag text for a withdrawn picture; null when nothing is flagged.</summary>
        public static string FlagText(FaaWeatherDataState state) => state switch
        {
            FaaWeatherDataState.Stale => "WX 3D STALE",
            FaaWeatherDataState.NoWeather => "WX 3D NO DATA",
            FaaWeatherDataState.Invalid => "WX 3D INVALID",
            _ => null
        };

        // ---- Earth-fixed precipitation cells ----------------------------------------------------------------------

        /// <summary>Heading-up picture offset (X right, Y ahead) to east/north for the heading the picture was drawn at.</summary>
        public static Vector2 PictureToEarth(Vector2 pictureNM, float headingDegrees)
        {
            float h = (Finite(headingDegrees) ? headingDegrees : 0f) * Mathf.Deg2Rad, s = Mathf.Sin(h), c = Mathf.Cos(h);
            return new Vector2(pictureNM.x * c + pictureNM.y * s, pictureNM.y * c - pictureNM.x * s);
        }

        /// <summary>East/north offset in NM from (lat0, lon0) to (lat1, lon1): local tangent plane, as the radar's own field.</summary>
        public static Vector2 OffsetNM(double lat0, double lon0, double lat1, double lon1)
        {
            double dLon = lon1 - lon0;
            dLon -= 360.0 * System.Math.Round(dLon / 360.0);
            return new Vector2((float)(dLon * 60.0 * System.Math.Cos(lat0 * System.Math.PI / 180.0)), (float)((lat1 - lat0) * 60.0));
        }

        /// <summary>True bearing (deg, 0..360) of an east/north vector.</summary>
        public static float TrueBearing(Vector2 eastNorth) => Mathf.Repeat(Mathf.Atan2(eastNorth.x, eastNorth.y) * Mathf.Rad2Deg, 360f);

        /// <summary>
        /// A cell from the picture published at (<paramref name="publishLat"/>, <paramref name="publishLon"/>) and heading
        /// <paramref name="publishHeading"/>, expressed relative to the ownship now at (<paramref name="lat"/>, <paramref name="lon"/>):
        /// east/north NM. The cell stays fixed to the earth while the aircraft moves and turns, as on the 2D scope.
        /// </summary>
        public static Vector2 CellFromOwnship(Vector2 cellEastNorthFromPublish, double publishLat, double publishLon, double lat, double lon) =>
            cellEastNorthFromPublish - OffsetNM(publishLat, publishLon, lat, lon);

        /// <summary>
        /// Vertical extent drawn for precipitation cells: from the lowest known base to the highest known top of the meaningful
        /// X-Plane layers (feet MSL). False when no meaningful layer has a known base: the cell is then drawn without a column
        /// (bearing marks only), never on an invented height. <paramref name="topKnown"/> is false when no top is known.
        /// </summary>
        public static bool CellColumn(FaaCloudLayer[] layers, int count, out float baseFeet, out float topFeet, out bool topKnown)
        {
            baseFeet = float.PositiveInfinity; topFeet = float.NegativeInfinity; topKnown = false;
            for (int i = 0; layers != null && i < count && i < layers.Length; i++)
            {
                var layer = layers[i];
                if (!layer.Meaningful) continue;
                if (layer.BaseKnown) baseFeet = Mathf.Min(baseFeet, layer.BaseFeet);
                if (layer.TopKnown) { topFeet = Mathf.Max(topFeet, layer.TopFeet); topKnown = true; }
            }
            if (float.IsInfinity(baseFeet)) { baseFeet = topFeet = float.NaN; topKnown = false; return false; }
            if (!topKnown || topFeet < baseFeet) { topFeet = baseFeet; topKnown = false; }
            return true;
        }

        /// <summary>
        /// The precipitation magnitude the 2D picture is drawn from (same keys and normalisation as the bridge): the larger of the
        /// aircraft value (first present of the two aircraft keys) and the regional value (first present of the two region keys),
        /// each a ratio 0..1 (values above 1 are percent). False when no key is present or a present value is not finite.
        /// </summary>
        public static bool TryReadPrecipitation(IDictionary<string, float> weather, out float ratio)
        {
            ratio = 0f;
            if (weather == null) return false;
            bool any = false;
            for (int group = 0; group < PrecipitationKeys.Length; group += 2)
            {
                for (int i = group; i < group + 2 && i < PrecipitationKeys.Length; i++)
                {
                    if (!weather.TryGetValue(PrecipitationKeys[i], out float value)) continue;
                    if (!Finite(value)) return false;
                    ratio = Mathf.Max(ratio, Mathf.Clamp01(value > 1f ? value / 100f : value));
                    any = true;
                    break;
                }
            }
            return any;
        }

        /// <summary>Display order of cells: heavier first, then nearer. Cells beyond <paramref name="maximumRangeNM"/> are dropped.</summary>
        public static int CompareCells(int levelA, float rangeA, int levelB, float rangeB) =>
            levelA != levelB ? levelB.CompareTo(levelA) : rangeA.CompareTo(rangeB);
    }
}
