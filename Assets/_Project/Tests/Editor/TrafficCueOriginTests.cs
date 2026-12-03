using System;
using System.Reflection;
using NUnit.Framework;
using UnityEngine;

namespace FAA.Customization.Tests
{
    /// <summary>
    /// The desktop cockpit camera follows the aircraft with position smoothing, so a traffic cue (a relative vector from
    /// ownship) must be anchored to that camera rig; tracked XR heads and chase/free views keep the aircraft transform.
    /// In that view the camera stands for the simulator pilot's eye, so the vector is taken from the eye, not from the
    /// aircraft reference point the traffic range and bearing are measured from.
    /// </summary>
    public sealed class TrafficCueOriginTests
    {
        private const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        private static Type T(string name)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies()) { var type = assembly.GetType(name); if (type != null) return type; }
            throw new InvalidOperationException(name);
        }

        private static bool UsesRig(Component view) =>
            (bool)T("IndicatorSystem.Integration.TrafficIndicatorBridge").GetMethod("UsesSmoothedCockpitRig", Any).Invoke(null, new object[] { view });

        [Test]
        public void DesktopCockpitViewAnchorsTrafficToTheCameraRigOtherViewsToTheAircraft()
        {
            var host = new GameObject("Cockpit camera"); host.SetActive(false);
            try
            {
                Type viewType = T("AircraftControl.Camera.AircraftCameraController");
                Component view = host.AddComponent(viewType);
                FieldInfo mode = viewType.GetField("cameraMode", Any);
                mode.SetValue(view, Enum.Parse(mode.FieldType, "Cockpit"));
                Assert.That(UsesRig(view), Is.True, "A smoothed desktop cockpit rig trails the aircraft; cues must follow the rig.");
                mode.SetValue(view, Enum.Parse(mode.FieldType, "Chase"));
                Assert.That(UsesRig(view), Is.False, "A chase view is not an ownship view.");
                mode.SetValue(view, Enum.Parse(mode.FieldType, "Free"));
                Assert.That(UsesRig(view), Is.False);
                Assert.That(UsesRig(null), Is.False);
            }
            finally { UnityEngine.Object.DestroyImmediate(host); }
        }

        [Test]
        public void ARigAnchoredCueKeepsItsRelativeVectorWhileTheRigTrailsTheAircraft()
        {
            var aircraft = new GameObject("Aircraft"); var rig = new GameObject("Smoothed cockpit rig");
            try
            {
                aircraft.transform.position = new Vector3(0, 300, 1000);
                rig.transform.position = new Vector3(0, 300, 1000 - 6.3f); // 38 m/s x ~0.17 s behind
                var target = Activator.CreateInstance(T("IndicatorSystem.Integration.TrafficIndicatorTarget"));
                target.GetType().GetField("worldOffset").SetValue(target, new Vector3(39.7f, 25f, 377.9f));
                target.GetType().GetField("projectionOrigin").SetValue(target, rig.transform);
                var world = (Vector3)target.GetType().GetProperty("WorldPosition").GetValue(target);
                Vector3 seen = world - rig.transform.position;
                Assert.That(Vector3.Distance(seen, new Vector3(39.7f, 25f, 377.9f)), Is.LessThan(.01f),
                    "From the camera the target is in the direction of its current relative vector.");
                Vector3 fromAircraftOrigin = aircraft.transform.position + new Vector3(39.7f, 25f, 377.9f) - rig.transform.position;
                Assert.That(Vector3.Angle(fromAircraftOrigin, new Vector3(39.7f, 25f, 377.9f)), Is.GreaterThan(.05f),
                    "Anchoring to the aircraft transform would show it from the trailing point (the error this avoids).");
            }
            finally { UnityEngine.Object.DestroyImmediate(aircraft); UnityEngine.Object.DestroyImmediate(rig); }
        }

        private static Vector3? Eye(Vector3 head, float heading, float pitch, float roll)
        {
            object[] args = { head, heading, pitch, roll, null };
            bool ok = (bool)T("IndicatorSystem.Integration.TrafficIndicatorBridge").GetMethod("TryPilotEyeOffsetWorld", Any).Invoke(null, args);
            return ok ? (Vector3)args[4] : (Vector3?)null;
        }

        [Test]
        public void PilotEyeOffsetMatchesTheSimulatorCockpitCamera()
        {
            // Read from X-Plane 12 (S-76C, 3-D cockpit view, 2026-12-03): pilots_head = (0.48768, 0.03048, -2.49936) m in aircraft
            // axes, true heading 0.0433 deg, pitch 1.5 deg, roll 0; view_xyz - local_xyz = 0.4896 m east, 0.0959 m up, 2.4973 m north.
            Vector3? eye = Eye(new Vector3(0.48768f, 0.03048f, -2.49936f), 0.043288f, 1.5f, 0f);
            Assert.That(eye.HasValue, Is.True);
            Assert.That(Vector3.Distance(eye.Value, new Vector3(0.4896f, 0.0959f, 2.4973f)), Is.LessThan(.003f), eye.Value.ToString("F4"));
            Assert.That(Vector3.Distance(Eye(new Vector3(.5f, 0f, -2.5f), 90f, 0f, 0f).Value, new Vector3(2.5f, 0f, -.5f)), Is.LessThan(1e-4f),
                "Heading 090: forward is east and the right seat is to the south.");
            Assert.That(Vector3.Distance(Eye(new Vector3(1f, 0f, 0f), 0f, 0f, 90f).Value, new Vector3(0f, -1f, 0f)), Is.LessThan(1e-4f),
                "Right wing down: an offset to the right points down.");
            Assert.That(Eye(new Vector3(float.NaN, 0f, 0f), 0f, 0f, 0f).HasValue, Is.False);
            Assert.That(Eye(new Vector3(0f, 0f, -500f), 0f, 0f, 0f).HasValue, Is.False, "Not a head position.");
        }

        [Test]
        public void ParallaxFromTheEyeOffsetIsWhatTheCorrectionRemoves()
        {
            // 2.5 m forward of the reference point, a target 100 m away 60 deg right is seen about 1.3 deg further right.
            Vector3 eye = Eye(new Vector3(0f, 0f, -2.5f), 0f, 0f, 0f).Value;
            Vector3 fromReference = Quaternion.Euler(0f, 60f, 0f) * Vector3.forward * 100f;
            float parallax = Vector3.Angle(fromReference, fromReference - eye);
            Assert.That(parallax, Is.InRange(1.2f, 1.35f));
            Assert.That(Vector3.Angle(fromReference - eye, Quaternion.Euler(0f, 60f, 0f) * Vector3.forward), Is.GreaterThan(1.2f));
        }

        [Test]
        public void DiscoverySubscribesThePilotHeadPosition()
        {
            var subscriptions = (string[])T("FAA.XPlaneIntegration.Runtime.XPlaneDiscoveryData").GetField("Subscriptions", Any).GetValue(null);
            foreach (string name in new[] { "sim/graphics/view/pilots_head_x", "sim/graphics/view/pilots_head_y", "sim/graphics/view/pilots_head_z" })
                Assert.That(subscriptions, Does.Contain(name), name);
            Assert.That(subscriptions.Length, Is.EqualTo(new System.Collections.Generic.HashSet<string>(subscriptions).Count));
        }
    }
}
