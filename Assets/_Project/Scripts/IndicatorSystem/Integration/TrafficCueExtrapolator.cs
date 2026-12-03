using System;
using System.Collections.Generic;
using UnityEngine;

namespace IndicatorSystem.Integration
{
    /// <summary>
    /// Bounded dead reckoning for conformal traffic cues between data samples.
    ///
    /// Positions are ownship-relative, in metres, Unity world axes (x east, y up, z true north). Each target keeps
    /// the relative position from its latest sample. Between samples the cue is projected forward:
    /// <code>r(t) = r_k + v_target * min(t - t_target, H) - v_own * min(t - t_own, H)</code>
    /// t_target is the time the target's reported position last changed, and t_own is the time the ownship
    /// reference last changed. v_target is the reported velocity (track/heading, speed, vertical rate) when the
    /// source gives one, otherwise a least-squares fit of the target's own recent positions. With no usable velocity
    /// the cue is not projected. The horizon H is capped (0.2 s by default), so after a data loss the cue holds
    /// still. Withdrawal of stale or lost targets stays with the caller and is never delayed here.
    ///
    /// A new sample never makes the cue jump. The difference between what was shown and the new projection is eased
    /// out with time constant tau, so the display converges on the extrapolated position, not on the stale sample. A
    /// new or recovered track, or a correction larger than max(SnapMeters, SnapFraction * range), is shown at once.
    /// </summary>
    public sealed class TrafficCueExtrapolator
    {
        public const float DefaultHorizonSeconds = 0.2f;
        public const float MaxHorizonSeconds = 0.25f;
        public const float DefaultEaseSeconds = 0.1f;

        private float _horizon = DefaultHorizonSeconds;
        /// <summary>Longest projection past a sample, in seconds (clamped to 0..0.25).</summary>
        public float HorizonSeconds { get => _horizon; set => _horizon = Mathf.Clamp(Finite(value) ? value : DefaultHorizonSeconds, 0f, MaxHorizonSeconds); }
        /// <summary>Time constant for easing out corrections at a new sample; 0 shows the new projection at once.</summary>
        public float EaseSeconds = DefaultEaseSeconds;
        public float SnapMeters = 30f;
        public float SnapFraction = .05f;
        /// <summary>A gap this long since the previous sample restarts the track (recovery is shown at once).</summary>
        public float MaxSampleGapSeconds = 1f;
        /// <summary>Window of target samples used for a velocity fit when no reported velocity is available.</summary>
        public float FitWindowSeconds = 1f;
        public float MinFitSpanSeconds = .2f;

        public enum VelocitySource { None, Reported, Fitted }

        private sealed class Track
        {
            public bool HasSample;
            public Vector3 Relative;                  // relative position at the latest sample
            public double TargetTime, OwnTime, LastSampleTime;
            public double Lat, Lon; public float Alt; // last reported target position, to tell a new report from a held one
            public double AnchorLat, AnchorLon; public float AnchorAlt;
            public Vector3 TargetVelocity, OwnVelocity;
            public VelocitySource Source;
            public Vector3 Error; public double ErrorTime;
            public readonly List<(double t, Vector3 p)> History = new List<(double, Vector3)>();
        }

        private readonly Dictionary<string, Track> _tracks = new Dictionary<string, Track>(StringComparer.Ordinal);
        private readonly HashSet<string> _scratch = new HashSet<string>(StringComparer.Ordinal);

        public int Count => _tracks.Count;

        /// <summary>
        /// Record the current sample for a target. Call once per data refresh. Repeated calls with an unchanged
        /// target report and ownship reference change nothing.
        /// </summary>
        /// <param name="relative">Target minus ownship, metres (east, up, north), from this refresh's data.</param>
        /// <param name="targetLat">Reported target position; unchanged values mean the report is being held.</param>
        /// <param name="targetSampleTime">When this target report was taken (now minus its age).</param>
        /// <param name="ownSampleTime">When the ownship reference used for <paramref name="relative"/> was taken.</param>
        /// <param name="reportedTargetVelocity">Target ground velocity (east, up, north) m/s, if the source reports one.</param>
        /// <param name="ownVelocity">Ownship velocity (east, up, north) m/s, if known.</param>
        public void Observe(string id, Vector3 relative, double targetLat, double targetLon, float targetAltMeters,
            double targetSampleTime, double ownSampleTime, Vector3? reportedTargetVelocity, Vector3? ownVelocity, double now)
        {
            if (id == null || !Finite(relative) || !Finite(now)) return;
            if (!_tracks.TryGetValue(id, out var track)) _tracks[id] = track = new Track();

            bool first = !track.HasSample;
            bool targetChanged = first || targetLat != track.Lat || targetLon != track.Lon || targetAltMeters != track.Alt;
            bool ownChanged = first || ownSampleTime != track.OwnTime;
            if (!targetChanged && !ownChanged && track.Relative == relative) return;

            Vector3 shown = first ? Vector3.zero : Evaluate(track, now);
            bool gap = !first && now - track.LastSampleTime > MaxSampleGapSeconds;
            if (first || gap) { track.History.Clear(); track.AnchorLat = targetLat; track.AnchorLon = targetLon; track.AnchorAlt = targetAltMeters; }

            if (targetChanged)
            {
                track.Lat = targetLat; track.Lon = targetLon; track.Alt = targetAltMeters;
                track.TargetTime = Finite(targetSampleTime) ? Math.Min(targetSampleTime, now) : now;
                track.History.Add((track.TargetTime, LocalPosition(track, targetLat, targetLon, targetAltMeters)));
                while (track.History.Count > 0 && track.TargetTime - track.History[0].t > FitWindowSeconds) track.History.RemoveAt(0);
                if (track.History.Count > 64) track.History.RemoveAt(0);
            }
            track.OwnTime = Finite(ownSampleTime) ? Math.Min(ownSampleTime, now) : now;
            track.Relative = relative;
            track.LastSampleTime = now;
            track.HasSample = true;

            if (reportedTargetVelocity.HasValue && Finite(reportedTargetVelocity.Value))
            { track.TargetVelocity = reportedTargetVelocity.Value; track.Source = VelocitySource.Reported; }
            else if (TryFitVelocity(track.History, MinFitSpanSeconds, out Vector3 fitted))
            { track.TargetVelocity = fitted; track.Source = VelocitySource.Fitted; }
            else { track.TargetVelocity = Vector3.zero; track.Source = VelocitySource.None; }
            track.OwnVelocity = ownVelocity.HasValue && Finite(ownVelocity.Value) ? ownVelocity.Value : Vector3.zero;

            // Ease from what was on screen to the new projection; never jump, never lag the projection itself.
            track.Error = Vector3.zero; track.ErrorTime = now;
            if (!first && !gap && EaseSeconds > 0f)
            {
                Vector3 projected = Predict(track, now);
                Vector3 correction = shown - projected;
                float snap = Mathf.Max(SnapMeters, SnapFraction * projected.magnitude);
                if (Finite(correction) && correction.magnitude <= snap) track.Error = correction;
            }
        }

        /// <summary>Displayed relative position at time <paramref name="now"/>.</summary>
        public bool TryEvaluate(string id, double now, out Vector3 relative)
        {
            relative = default;
            if (id == null || !_tracks.TryGetValue(id, out var track) || !track.HasSample) return false;
            relative = Evaluate(track, now);
            return true;
        }

        /// <summary>Seconds the target part is currently projected past its sample (0..H); diagnostics and tests.</summary>
        public float ProjectionSeconds(string id, double now) =>
            id != null && _tracks.TryGetValue(id, out var track) && track.HasSample ? Horizon(now - track.TargetTime) : 0f;

        public VelocitySource SourceOf(string id) => id != null && _tracks.TryGetValue(id, out var track) ? track.Source : VelocitySource.None;

        /// <summary>Forget every target not in <paramref name="ids"/> (withdrawn or lost targets).</summary>
        public void Retain(IEnumerable<string> ids)
        {
            _scratch.Clear();
            if (ids != null) foreach (var id in ids) if (id != null) _scratch.Add(id);
            List<string> drop = null;
            foreach (var key in _tracks.Keys) if (!_scratch.Contains(key)) (drop ??= new List<string>()).Add(key);
            if (drop != null) foreach (var key in drop) _tracks.Remove(key);
        }

        public void Clear() => _tracks.Clear();

        private Vector3 Predict(Track track, double now) =>
            track.Relative + track.TargetVelocity * Horizon(now - track.TargetTime) - track.OwnVelocity * Horizon(now - track.OwnTime);

        private Vector3 Evaluate(Track track, double now)
        {
            Vector3 projected = Predict(track, now);
            if (track.Error == Vector3.zero || EaseSeconds <= 0f) return projected;
            double elapsed = Math.Max(0d, now - track.ErrorTime);
            return projected + track.Error * (float)Math.Exp(-elapsed / EaseSeconds);
        }

        private float Horizon(double elapsed) => !Finite(elapsed) || elapsed <= 0d ? 0f : (float)Math.Min(elapsed, _horizon);

        private static Vector3 LocalPosition(Track track, double lat, double lon, float alt)
        {
            const double R = 6371008.8, D = Math.PI / 180d;
            double east = (lon - track.AnchorLon) * D * R * Math.Cos(track.AnchorLat * D);
            double north = (lat - track.AnchorLat) * D * R;
            return new Vector3((float)east, alt - track.AnchorAlt, (float)north);
        }

        /// <summary>Least-squares velocity over the samples, if they span at least <paramref name="minSpan"/> seconds.</summary>
        public static bool TryFitVelocity(IReadOnlyList<(double t, Vector3 p)> samples, float minSpan, out Vector3 velocity)
        {
            velocity = Vector3.zero;
            int n = samples?.Count ?? 0;
            if (n < 3 || samples[n - 1].t - samples[0].t < minSpan) return false;
            double mt = 0; Vector3 mp = Vector3.zero;
            for (int i = 0; i < n; i++) { mt += samples[i].t; mp += samples[i].p; }
            mt /= n; mp /= n;
            double stt = 0; double sx = 0, sy = 0, sz = 0;
            for (int i = 0; i < n; i++)
            {
                double dt = samples[i].t - mt; Vector3 dp = samples[i].p - mp;
                stt += dt * dt; sx += dt * dp.x; sy += dt * dp.y; sz += dt * dp.z;
            }
            if (stt <= 1e-9) return false;
            velocity = new Vector3((float)(sx / stt), (float)(sy / stt), (float)(sz / stt));
            return Finite(velocity);
        }

        /// <summary>Ground velocity (east, up, north) from a reported track or heading, speed and vertical rate.</summary>
        public static bool TryReportedVelocity(bool hasDirection, float directionDegrees, float speedMetersPerSecond,
            bool hasVerticalRate, float verticalMetersPerSecond, out Vector3 velocity)
        {
            velocity = Vector3.zero;
            if (!hasDirection || !Finite(directionDegrees) || !Finite(speedMetersPerSecond) || speedMetersPerSecond <= .05f) return false;
            float vertical = hasVerticalRate && Finite(verticalMetersPerSecond) ? verticalMetersPerSecond : 0f;
            // Some sources report the 3-D speed; never let the climb component inflate the ground speed.
            float ground = Mathf.Sqrt(Mathf.Max(0f, speedMetersPerSecond * speedMetersPerSecond - vertical * vertical));
            float a = directionDegrees * Mathf.Deg2Rad;
            velocity = new Vector3(ground * Mathf.Sin(a), vertical, ground * Mathf.Cos(a));
            return Finite(velocity);
        }

        private static bool Finite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
        private static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
        private static bool Finite(Vector3 v) => Finite(v.x) && Finite(v.y) && Finite(v.z);
    }
}
