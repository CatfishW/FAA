using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

namespace FAA.Customization.Tests
{
    /// <summary>Bounded traffic-cue projection between samples (TrafficCueExtrapolator, TrafficIndicatorBridge).</summary>
    public sealed class TrafficCueExtrapolationTests
    {
        private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        private static Type T(string name)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()) { var type = assembly.GetType(name); if (type != null) return type; }
            throw new InvalidOperationException(name);
        }
        private static Type X => T("IndicatorSystem.Integration.TrafficCueExtrapolator");
        private static object Get(object o, string name)
        {
            var f = o.GetType().GetField(name, Any); if (f != null) return f.GetValue(o);
            return o.GetType().GetProperty(name, Any).GetValue(o);
        }
        private static void Set(object o, string name, object value)
        {
            var f = o.GetType().GetField(name, Any); if (f != null) { f.SetValue(o, value); return; }
            o.GetType().GetProperty(name, Any).SetValue(o, value);
        }
        private static object Call(object o, string name, params object[] args) => o.GetType().GetMethod(name, Any).Invoke(o, args);

        private const double Lat = 47.4, Lon = -122.3;
        private static void Observe(object x, Vector3 rel, double lat, double lon, double tTarget, double tOwn, Vector3? vTarget, Vector3? vOwn, double now)
            => Call(x, "Observe", "T1", rel, lat, lon, 100f, tTarget, tOwn, vTarget, vOwn, now);
        private static Vector3 Eval(object x, double now)
        {
            object[] args = { "T1", now, null };
            Assert.That((bool)X.GetMethod("TryEvaluate").Invoke(x, args), Is.True);
            return (Vector3)args[2];
        }

        [Test]
        public void ReportedVelocityProjectsUpToTheHorizonAndThenHolds()
        {
            object x = Activator.CreateInstance(X);
            Assert.That((float)Get(x, "HorizonSeconds"), Is.EqualTo(.2f));
            Observe(x, new Vector3(0, 25, 400), Lat, Lon, 10, 10, new Vector3(-20, 0, 0), Vector3.zero, 10);
            Assert.That(Eval(x, 10.0).x, Is.EqualTo(0f).Within(1e-4));
            Assert.That(Eval(x, 10.1).x, Is.EqualTo(-2f).Within(1e-3));
            Assert.That(Eval(x, 10.2).x, Is.EqualTo(-4f).Within(1e-3));
            Assert.That(Eval(x, 11.0).x, Is.EqualTo(-4f).Within(1e-3), "After the horizon a lost target holds still.");
            Assert.That(Eval(x, 60.0), Is.EqualTo(new Vector3(-4, 25, 400)), "Projection never grows with a long data loss.");
            Assert.That((float)Call(x, "ProjectionSeconds", "T1", 30.0), Is.EqualTo(.2f).Within(1e-6));
        }

        [Test]
        public void HorizonCannotBeConfiguredBeyondAQuarterSecond()
        {
            object x = Activator.CreateInstance(X);
            Set(x, "HorizonSeconds", 3f);
            Assert.That((float)Get(x, "HorizonSeconds"), Is.EqualTo(.25f));
        }

        [Test]
        public void OwnshipMotionIsProjectedFromItsOwnSampleWhileAHeldTargetReportIsNotRestarted()
        {
            object x = Activator.CreateInstance(X);
            // Target report sampled at t=10 and then held (same position) while ownship samples keep arriving.
            Observe(x, new Vector3(0, 0, 400), Lat, Lon, 10, 10, new Vector3(-20, 0, 0), new Vector3(0, 0, 38), 10);
            Observe(x, new Vector3(0, 0, 398.7f), Lat, Lon, 10.033, 10.033, new Vector3(-20, 0, 0), new Vector3(0, 0, 38), 10.033);
            Assert.That((float)Call(x, "ProjectionSeconds", "T1", 10.1), Is.EqualTo(.1f).Within(1e-4),
                "A held report keeps its original sample time even though the row timestamp is new.");
            Vector3 at = Eval(x, 10.133);
            // Target part: 0.133 s at -20 m/s east. Ownship part: 0.1 s at 38 m/s north. Correction at t=10.033 eased.
            Assert.That(at.x, Is.EqualTo(-20f * .133f).Within(.05f));
            Assert.That(at.z, Is.EqualTo(398.7f - 3.8f).Within(.2f));
        }

        [Test]
        public void SteadyMotionIsShownWithoutLagAndCorrectionsEaseInsteadOfJumping()
        {
            object x = Activator.CreateInstance(X);
            var v = new Vector3(-20, 0, 0);
            double t = 0; Vector3 truth(double time) => new Vector3(-20f * (float)time, 25, 450);
            for (int i = 0; i < 30; i++, t += 1d / 30d)
            {
                Observe(x, truth(t), Lat, Lon - i * 1e-5, t, t, v, Vector3.zero, t);
                Assert.That(Vector3.Distance(Eval(x, t + .02), truth(t + .02)), Is.LessThan(1e-3f), "Easing must not lag steady motion.");
            }
            // A 2 m correction arrives: no jump at the sample instant, then it converges with tau = 0.1 s.
            Vector3 before = Eval(x, t);
            Observe(x, truth(t) + new Vector3(2, 0, 0), Lat, Lon - 1, t, t, v, Vector3.zero, t);
            Assert.That(Vector3.Distance(Eval(x, t), before), Is.LessThan(1e-3f));
            // The projection itself stops at the 0.2 s horizon; only the eased correction remains to decay.
            Vector3 target = truth(t + .2) + new Vector3(2, 0, 0);
            float remaining = Vector3.Distance(Eval(x, t + .3), target);
            Assert.That(remaining, Is.EqualTo(2f * Mathf.Exp(-3f)).Within(.02f));
        }

        [Test]
        public void NewRecoveredOrJumpedTracksAreShownAtOnce()
        {
            object x = Activator.CreateInstance(X);
            Observe(x, new Vector3(0, 0, 400), Lat, Lon, 0, 0, Vector3.zero, Vector3.zero, 0);
            Observe(x, new Vector3(100, 0, 400), Lat, Lon + .01, .05, .05, Vector3.zero, Vector3.zero, .05);
            Assert.That(Eval(x, .05).x, Is.EqualTo(100f).Within(1e-3), "A correction beyond the snap distance is not eased.");
            Observe(x, new Vector3(110, 0, 400), Lat, Lon + .02, 2, 2, Vector3.zero, Vector3.zero, 2);
            Assert.That(Eval(x, 2).x, Is.EqualTo(110f).Within(1e-3), "Recovery after a data gap is shown at once.");
        }

        [Test]
        public void WithoutReportedVelocityAVelocityIsFittedFromTheTargetsOwnSamples()
        {
            object x = Activator.CreateInstance(X);
            double metresPerDegLon = 6371008.8 * Math.PI / 180 * Math.Cos(Lat * Math.PI / 180);
            for (int i = 0; i <= 30; i++)
            {
                double t = i / 30d;
                double lon = Lon - 20 * t / metresPerDegLon; // 20 m/s west
                Observe(x, new Vector3(-20f * (float)t, 0, 400), Lat, lon, t, t, null, Vector3.zero, t);
            }
            Assert.That(Call(x, "SourceOf", "T1").ToString(), Is.EqualTo("Fitted"));
            double last = 30 / 30d;
            Assert.That(Eval(x, last + .1).x, Is.EqualTo(-20f * (float)(last + .1)).Within(.05f));
        }

        [Test]
        public void TooShortAHistoryIsNotProjected()
        {
            object x = Activator.CreateInstance(X);
            Observe(x, new Vector3(0, 0, 400), Lat, Lon, 0, 0, null, Vector3.zero, 0);
            Observe(x, new Vector3(-1, 0, 400), Lat, Lon - 1e-5, .05, .05, null, Vector3.zero, .05);
            Assert.That(Call(x, "SourceOf", "T1").ToString(), Is.EqualTo("None"));
            Assert.That(Eval(x, 2.0).x, Is.EqualTo(-1f).Within(.02f), "No velocity: the cue settles on the latest sample.");
        }

        [Test]
        public void RetainForgetsWithdrawnTargets()
        {
            object x = Activator.CreateInstance(X);
            Observe(x, new Vector3(0, 0, 400), Lat, Lon, 0, 0, null, null, 0);
            Call(x, "Retain", new List<string>());
            Assert.That((int)Get(x, "Count"), Is.EqualTo(0));
            object[] args = { "T1", 0d, null };
            Assert.That((bool)X.GetMethod("TryEvaluate").Invoke(x, args), Is.False);
        }

        [Test]
        public void ReportedVelocityUsesTrackAndNeverInflatesGroundSpeedWithClimb()
        {
            object[] args = { true, 270f, 20.6f, true, 0f, null };
            Assert.That((bool)X.GetMethod("TryReportedVelocity").Invoke(null, args), Is.True);
            var v = (Vector3)args[5];
            Assert.That(v.x, Is.EqualTo(-20.6f).Within(1e-3)); Assert.That(v.z, Is.EqualTo(0f).Within(1e-3));
            args = new object[] { true, 0f, 5f, true, 3f, null };
            X.GetMethod("TryReportedVelocity").Invoke(null, args); v = (Vector3)args[5];
            Assert.That(v.z, Is.EqualTo(4f).Within(1e-3)); Assert.That(v.y, Is.EqualTo(3f));
            args = new object[] { false, 0f, 5f, false, 0f, null };
            Assert.That((bool)X.GetMethod("TryReportedVelocity").Invoke(null, args), Is.False, "No direction, no reported velocity.");
        }

        [TestCase(true, false, "LIVE TRAFFIC", 1)]
        [TestCase(true, true, "LIVE TRAFFIC", 1)]
        [TestCase(false, false, "WAITING FOR DATA", 0)]
        public void BridgeKeepsWithdrawalRulesAndTracksOnlyLiveTargets(bool healthy, bool withStale, string status, int count)
        {
            var radarHost = new GameObject("Radar"); radarHost.SetActive(false);
            var bridgeHost = new GameObject("Traffic bridge"); bridgeHost.SetActive(false);
            var feedHost = new GameObject("Feed"); feedHost.SetActive(false);
            var ownerHost = new GameObject("Indicator controller"); ownerHost.SetActive(false);
            var settings = ScriptableObject.CreateInstance(T("IndicatorSystem.Core.IndicatorSettings"));
            try
            {
                Component controller = ownerHost.AddComponent(T("IndicatorSystem.Controller.IndicatorSystemController"));
                Set(controller, "settings", settings);
                Component radar = radarHost.AddComponent(T("TrafficRadar.Core.TrafficRadarController"));
                radarHost.SetActive(true);
                Call(radar, "SetOwnPosition", 47d, -122d, 1000f, 0f);
                Type stateType = T("TrafficRadar.Core.AircraftState");
                var states = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(stateType));
                states.Add(State(stateType, "NEW", 47.004, DateTime.UtcNow));
                if (withStale) states.Add(State(stateType, "OLD", 47.005, DateTime.UtcNow.AddSeconds(-11)));
                Set(radar, "_cachedAircraftStates", states);
                Component feed = feedHost.AddComponent(T("FAA.XPlaneIntegration.Runtime.XPlane12ApiHudBridge"));
                Set(feed, "<IsFeedHealthy>k__BackingField", healthy);
                Component bridge = bridgeHost.AddComponent(T("IndicatorSystem.Integration.TrafficIndicatorBridge"));
                Set(bridge, "trafficRadarController", radar); Set(bridge, "indicatorController", controller);
                Set(bridge, "positionReference", bridgeHost.transform); Set(bridge, "_feed", feed);
                Call(bridge, "RefreshTargets");
                Assert.That(Get(bridge, "SourceStatus"), Is.EqualTo(status));
                Assert.That(Get(bridge, "TargetCount"), Is.EqualTo(count));
                object extrapolator = Get(bridge, "Extrapolator");
                Assert.That((int)Get(extrapolator, "Count"), Is.EqualTo(count), "Only live, fresh targets are projected; stale ones are withdrawn as before.");
                if (count == 1)
                {
                    var converted = (IList)Get(bridge, "_convertedTargets");
                    object cue = converted[0];
                    Assert.That(Get(cue, "extrapolator"), Is.Not.Null);
                    Vector3 offset = (Vector3)Get(cue, "worldOffset");
                    Vector3 world = (Vector3)cue.GetType().GetProperty("WorldPosition").GetValue(cue);
                    // Right after the sample the projection horizon is ~0: the cue sits on the received sample.
                    Assert.That(Vector3.Distance(world, bridgeHost.transform.position + offset), Is.LessThan(.5f));
                    // Turning extrapolation off restores the plain sample-and-hold cue.
                    Set(bridge, "ExtrapolateBetweenSamples", false);
                    Call(bridge, "RefreshTargets");
                    Assert.That(Get(((IList)Get(bridge, "_convertedTargets"))[0], "extrapolator"), Is.Null);
                    Assert.That((int)Get(extrapolator, "Count"), Is.EqualTo(0));
                }
                // The feed going unhealthy withdraws every cue and forgets every track immediately.
                Set(feed, "<IsFeedHealthy>k__BackingField", false);
                Set(bridge, "ExtrapolateBetweenSamples", true);
                Call(bridge, "RefreshTargets");
                Assert.That(Get(bridge, "TargetCount"), Is.EqualTo(0));
                Assert.That((int)Get(extrapolator, "Count"), Is.EqualTo(0));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(bridgeHost); UnityEngine.Object.DestroyImmediate(radarHost);
                UnityEngine.Object.DestroyImmediate(feedHost); UnityEngine.Object.DestroyImmediate(ownerHost);
                UnityEngine.Object.DestroyImmediate(settings);
            }
        }

        private static object State(Type type, string id, double latitude, DateTime timestamp)
        {
            object value = Activator.CreateInstance(type);
            Set(value, "Icao24", id); Set(value, "Callsign", id); Set(value, "Latitude", latitude); Set(value, "Longitude", -122d);
            Set(value, "AltitudeMeters", 330f); Set(value, "LastUpdate", timestamp);
            Set(value, "Heading", 270f); Set(value, "HasHeading", true); Set(value, "VelocityMps", 20.6f);
            return value;
        }
    }
}
