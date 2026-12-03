using System.Collections.Generic;
using UnityEngine;
using IndicatorSystem.Core;
using IndicatorSystem.Controller;
using TrafficRadar.Core;
using TrafficRadar;

namespace IndicatorSystem.Integration
{
    /// <summary>
    /// Bridge component connecting TrafficRadarController to the indicator system.
    /// Converts RadarTarget data to IIndicatorTarget for display.
    /// 
    /// Low Coupling: Listens to events, no modification to TrafficRadar code.
    /// </summary>
    [AddComponentMenu("Indicator System/Traffic Indicator Bridge")]
    public class TrafficIndicatorBridge : MonoBehaviour
    {
        #region Inspector Fields
        
        [Header("References")]
        [Tooltip("Traffic radar controller to get targets from. Auto-finds if null.")]
        [SerializeField] private TrafficRadarController trafficRadarController;
        
        [Tooltip("Indicator system controller. Auto-finds if null.")]
        [SerializeField] private IndicatorSystemController indicatorController;
        
        [Header("Position Reference")]
        [Tooltip("Reference latitude for world position conversion")]
        [SerializeField] private double referenceLatitude = 33.6407;
        [Tooltip("Reference longitude for world position conversion")]
        [SerializeField] private double referenceLongitude = -84.4277;
        [Tooltip("Reference altitude in meters")]
        [SerializeField] private float referenceAltitude = 313f;
        
        [Header("Settings")]
        [Tooltip("Update position reference from traffic radar controller")]
        [SerializeField] private bool syncPositionFromRadar = true;

        [Header("Screen Projection")]
        [Tooltip("Headset/camera reference used to convert X-Plane bearing/range into screen indicator positions.")]
        [SerializeField] private Transform positionReference;

        [Tooltip("Use X-Plane ownship heading plus target bearing/range for screen cues. Keeps edge indicators aligned with the traffic radar.")]
        [SerializeField] private bool useRadarRelativeScreenProjection = true;

        [Tooltip("Between traffic samples, project each cue forward with the target's velocity (at most 0.2 s past its sample) and ease corrections. Withdrawal of stale or lost targets is unchanged.")]
        [SerializeField] private bool extrapolateBetweenSamples = true;

        [Tooltip("Desktop cockpit view: show traffic as seen from the simulator pilot's eye (sim/graphics/view/pilots_head_x/y/z), not from the aircraft reference point. Tracked XR heads and other views are unchanged.")]
        [SerializeField] private bool correctForPilotEye = true;
        
        [Header("Debug")]
        [SerializeField] private bool verboseLogging = false;
        
        #endregion
        
        #region Private Fields
        
        private readonly List<TrafficIndicatorTarget> _convertedTargets = new List<TrafficIndicatorTarget>();
        private bool _isConnected;
        private float _ownHeadingDegrees;
        private float _nextRefresh;
        private FAA.XPlaneIntegration.Runtime.XPlane12ApiHudBridge _feed;
        private readonly TrafficCueExtrapolator _extrapolator = new TrafficCueExtrapolator();
        private readonly List<string> _observedIds = new List<string>();
        private OwnShipPosition _ownSample;
        private double _ownSampleTime = double.NegativeInfinity;
        private bool _hasOwnSample;
        private const float KnotsToMetersPerSecond = 0.514444f, FeetPerMinuteToMetersPerSecond = 0.00508f;
        public bool ExtrapolateBetweenSamples { get => extrapolateBetweenSamples; set { extrapolateBetweenSamples = value; if (!value) _extrapolator.Clear(); } }
        public TrafficCueExtrapolator Extrapolator => _extrapolator;
        public bool CorrectForPilotEye { get => correctForPilotEye; set => correctForPilotEye = value; }
        /// <summary>Pilot-eye offset from the aircraft reference point (Unity world axes, metres) applied at the last refresh; zero when not applied.</summary>
        public Vector3 AppliedPilotEyeOffset { get; private set; }
        private const string PilotHeadX = "sim/graphics/view/pilots_head_x", PilotHeadY = "sim/graphics/view/pilots_head_y", PilotHeadZ = "sim/graphics/view/pilots_head_z";
        public string SourceStatus { get; private set; } = "WAITING FOR DATA";
        public int TargetCount => _convertedTargets.Count;
        
        #endregion
        
        #region Unity Lifecycle
        
        private void Awake()
        {
            AutoFindComponents();
        }
        
        private void OnEnable()
        {
            AutoFindComponents();
            Connect();
        }

        private void Update()
        {
            if (Time.unscaledTime < _nextRefresh) return;
            _nextRefresh = Time.unscaledTime + 0.2f;
            if (!_isConnected || trafficRadarController == null || !trafficRadarController.isActiveAndEnabled || indicatorController == null)
            {
                AutoFindComponents();
                Connect();
            }
            RefreshTargets();
        }
        
        private void OnDisable()
        {
            Disconnect();
        }
        
        #endregion
        
        #region Public Methods
        
        /// <summary>
        /// Manually set the reference position.
        /// </summary>
        public void SetReferencePosition(double lat, double lon, float altMeters)
        {
            referenceLatitude = lat;
            referenceLongitude = lon;
            referenceAltitude = altMeters;
            
            if (indicatorController != null)
            {
                indicatorController.SetReferencePosition(lat, lon, altMeters);
            }
        }
        
        /// <summary>
        /// Force reconnection to the traffic radar controller.
        /// </summary>
        public void Reconnect()
        {
            Disconnect();
            AutoFindComponents();
            Connect();
        }
        
        #endregion
        
        #region Private Methods
        
        private void AutoFindComponents()
        {
            if (_feed == null)
                _feed = FindAnyObjectByType<FAA.XPlaneIntegration.Runtime.XPlane12ApiHudBridge>();
            if (trafficRadarController == null || !trafficRadarController.isActiveAndEnabled)
            {
                // Scenes can contain an inactive prefab copy with the same name.
                // Never bind the live cues to that dormant controller.
                if (_isConnected && trafficRadarController != null)
                    trafficRadarController.OnTargetsUpdated.RemoveListener(OnTrafficTargetsUpdated);
                _isConnected = false;
                trafficRadarController = null;
                foreach (var candidate in FindObjectsByType<TrafficRadarController>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
                    if (candidate.isActiveAndEnabled) { trafficRadarController = candidate; break; }
            }
            
            if (indicatorController == null)
            {
                indicatorController = FindObjectOfType<IndicatorSystemController>();
            }

            if (positionReference == null && Camera.main != null)
            {
                positionReference = Camera.main.transform;
            }
            
            Log($"Found TrafficRadarController: {trafficRadarController != null}, IndicatorController: {indicatorController != null}");
        }
        
        private void Connect()
        {
            if (_isConnected || trafficRadarController == null)
                return;
            
            trafficRadarController.OnTargetsUpdated.AddListener(OnTrafficTargetsUpdated);
            _isConnected = true;
            
            Log("Connected to TrafficRadarController");
        }
        
        private void Disconnect()
        {
            if (_isConnected && trafficRadarController != null)
                trafficRadarController.OnTargetsUpdated.RemoveListener(OnTrafficTargetsUpdated);
            _isConnected = false;
            _convertedTargets.Clear();
            _extrapolator.Clear();
            indicatorController?.SetTargetsForType(IndicatorType.Traffic, _convertedTargets);
            SourceStatus = "DISCONNECTED";
            
            Log("Disconnected from TrafficRadarController");
        }
        
        private void OnTrafficTargetsUpdated(IReadOnlyList<RadarTarget> targets)
        {
            RefreshTargets();
        }

        private void RefreshTargets()
        {
            if (indicatorController == null)
                return;

            if (trafficRadarController == null || !trafficRadarController.isActiveAndEnabled || (_feed != null && !_feed.IsFeedHealthy))
            {
                _convertedTargets.Clear();
                _extrapolator.Clear();
                indicatorController.SetTargetsForType(IndicatorType.Traffic, _convertedTargets);
                SourceStatus = "WAITING FOR DATA";
                return;
            }

            var targets = trafficRadarController.GetIndicatorTargets(
                indicatorController.Settings != null ? indicatorController.Settings.maxDisplayDistance : 80f);
            
            // Update reference position from radar if enabled
            if (syncPositionFromRadar && trafficRadarController != null)
            {
                var ownPos = trafficRadarController.TargetReferencePosition;
                if (ownPos.Latitude != 0 || ownPos.Longitude != 0)
                {
                    referenceLatitude = ownPos.Latitude;
                    referenceLongitude = ownPos.Longitude;
                    referenceAltitude = ownPos.AltitudeMeters;
                    _ownHeadingDegrees = ownPos.HeadingDegrees;
                    indicatorController.SetReferencePosition(referenceLatitude, referenceLongitude, referenceAltitude);
                }
            }
            
            // Convert targets
            _convertedTargets.Clear();
            _observedIds.Clear();
            int staleTargets = 0;
            double now = Time.realtimeSinceStartupAsDouble;
            bool extrapolate = extrapolateBetweenSamples && useRadarRelativeScreenProjection;
            Vector3? ownVelocity = null;
            if (extrapolate)
            {
                // The relative sample pairs each target report with this ownship reference; note when the reference changed.
                var reference = trafficRadarController.TargetReferencePosition;
                if (!_hasOwnSample || reference.Latitude != _ownSample.Latitude || reference.Longitude != _ownSample.Longitude ||
                    reference.AltitudeMeters != _ownSample.AltitudeMeters)
                { _ownSample = reference; _ownSampleTime = now; _hasOwnSample = true; }
                ownVelocity = OwnVelocity();
                var settings = indicatorController.Settings;
                _extrapolator.EaseSeconds = settings == null || !settings.smoothMovement ? 0f : 1f / Mathf.Max(1f, settings.smoothSpeed);
            }
            // Range and bearing are from the aircraft reference point; the desktop cockpit camera stands for the pilot's eye.
            Vector3 eye = Vector3.zero;
            bool fromEye = useRadarRelativeScreenProjection && correctForPilotEye && DesktopCockpitView() && TryPilotEyeOffset(out eye);
            AppliedPilotEyeOffset = fromEye ? eye : Vector3.zero;
            foreach (var target in targets)
            {
                // A healthy transport does not make an old individual track current.
                if (target.TimeSinceUpdate <= 10f)
                {
                    var converted = ConvertToIndicatorTarget(target);
                    if (fromEye) { converted.worldOffset -= eye; converted.worldPosition -= eye; }
                    if (extrapolate && converted.projectionOrigin != null)
                    {
                        Vector3? reported = TrafficCueExtrapolator.TryReportedVelocity(target.HasHeading, target.Heading,
                            target.GroundSpeedKnots * KnotsToMetersPerSecond, target.HasVerticalSpeed,
                            target.VerticalRateFpm * FeetPerMinuteToMetersPerSecond, out Vector3 v) ? v : (Vector3?)null;
                        _extrapolator.Observe(converted.id, converted.worldOffset, target.Latitude, target.Longitude,
                            target.AltitudeFeet * 0.3048f, now - Mathf.Max(0f, target.TimeSinceUpdate), _ownSampleTime, reported, ownVelocity, now);
                        converted.extrapolator = _extrapolator;
                        _observedIds.Add(converted.id);
                    }
                    _convertedTargets.Add(converted);
                }
                else staleTargets++;
            }
            // Withdrawn, lost or stale targets lose their track at once; nothing is carried forward for them.
            if (extrapolate) _extrapolator.Retain(_observedIds); else _extrapolator.Clear();
            SourceStatus = _convertedTargets.Count > 0 ? "LIVE TRAFFIC" : staleTargets > 0 ? "TRAFFIC DATA STALE" : "NO TRAFFIC IN RANGE";
            
            // Update only traffic targets so weather indicators can coexist.
            indicatorController.SetTargetsForType(IndicatorType.Traffic, _convertedTargets);
            
            Log($"Updated {_convertedTargets.Count} traffic indicators");
        }
        
        private TrafficIndicatorTarget ConvertToIndicatorTarget(RadarTarget radarTarget)
        {
            Vector3 worldPos;
            if (useRadarRelativeScreenProjection)
            {
                // X-Plane world north is Unity +Z. Do not rotate world targets with
                // the pilot's head: only the viewing camera should affect projection.
                worldPos = ScreenIndicatorCalculator.RadarBearingToWorldPosition(
                    radarTarget.DistanceNM,
                    radarTarget.BearingDegrees,
                    radarTarget.RelativeAltitudeFeet,
                    GetPositionReference().position);
            }
            else
            {
                worldPos = ScreenIndicatorCalculator.GeoToWorldPosition(
                    radarTarget.Latitude,
                    radarTarget.Longitude,
                    radarTarget.AltitudeFeet * 0.3048f,
                    referenceLatitude,
                    referenceLongitude,
                    referenceAltitude
                );
            }
            
            // Get color based on threat level
            Color color = GetColorForThreatLevel(radarTarget.ThreatLevel);
            
            // Create indicator target
            return new TrafficIndicatorTarget
            {
                id = radarTarget.Icao24,
                worldPosition = worldPos,
                projectionOrigin = useRadarRelativeScreenProjection ? GetPositionReference() : null,
                worldOffset = useRadarRelativeScreenProjection ? worldPos - GetPositionReference().position : Vector3.zero,
                displayColor = color,
                priority = GetPriorityForThreatLevel(radarTarget.ThreatLevel),
                label = !string.IsNullOrEmpty(radarTarget.Callsign) ? radarTarget.Callsign : radarTarget.Icao24,
                distanceNM = radarTarget.DistanceNM,
                relativeAltitudeFeet = radarTarget.RelativeAltitudeFeet,
                threatLevel = radarTarget.ThreatLevel,
                aircraftType = radarTarget.AircraftType,
                heading = radarTarget.Heading,
                hasHeading = radarTarget.HasHeading && radarTarget.TimeSinceUpdate <= 10f,
                hasPitch = radarTarget.HasPitch && radarTarget.TimeSinceUpdate <= 10f,
                hasRoll = radarTarget.HasRoll && radarTarget.TimeSinceUpdate <= 10f,
                hasVerticalSpeed = radarTarget.HasVerticalSpeed && radarTarget.TimeSinceUpdate <= 10f,
                pitchDegrees = radarTarget.PitchDegrees, rollDegrees = radarTarget.RollDegrees,
                verticalSpeedFpm = radarTarget.VerticalRateFpm,
                bearingFromOwn = radarTarget.BearingDegrees
            };
        }

        /// <summary>Ownship ground velocity (east, up, north) from the live feed, if it is valid.</summary>
        private Vector3? OwnVelocity()
        {
            var data = _feed != null ? _feed.LatestRawFlightData : null;
            if (data == null || !data.groundVelocityValid || float.IsNaN(data.track) || float.IsInfinity(data.track) ||
                float.IsNaN(data.groundSpeed) || float.IsInfinity(data.groundSpeed)) return null;
            return TrafficCueExtrapolator.TryReportedVelocity(true, data.track, data.groundSpeed * KnotsToMetersPerSecond, true,
                data.verticalSpeed * FeetPerMinuteToMetersPerSecond, out Vector3 v) ? v :
                data.groundSpeed <= .1f ? Vector3.zero : (Vector3?)null;
        }

        /// <summary>
        /// Where the simulator's pilot eye is relative to the aircraft reference point, in Unity world axes (east, up, north).
        /// X-Plane reports the head position in aircraft axes (x right, y up, z aft; metres); in its 3-D cockpit view the
        /// out-the-window camera is exactly there. False when the feed does not carry it.
        /// </summary>
        private bool TryPilotEyeOffset(out Vector3 eye)
        {
            eye = Vector3.zero;
            var snapshot = _feed != null ? _feed.LatestSnapshot : null;
            var data = _feed != null ? _feed.LatestRawFlightData : null;
            if (snapshot == null || data == null || !data.attitudeValid) return false;
            var values = snapshot.Systems;
            if (!values.TryGetValue(PilotHeadX, out float x) || !values.TryGetValue(PilotHeadY, out float y) || !values.TryGetValue(PilotHeadZ, out float z))
                return false;
            return TryPilotEyeOffsetWorld(new Vector3(x, y, z), data.heading, data.pitch, data.roll, out eye);
        }

        /// <summary>Rotates an X-Plane aircraft-axes head position (x right, y up, z aft) by true heading, pitch (nose up +) and
        /// roll (right wing down +) into Unity world axes (x east, y up, z north).</summary>
        public static bool TryPilotEyeOffsetWorld(Vector3 pilotHead, float headingDegrees, float pitchDegrees, float rollDegrees, out Vector3 eye)
        {
            eye = Vector3.zero;
            if (!Finite(pilotHead.x) || !Finite(pilotHead.y) || !Finite(pilotHead.z) || !Finite(headingDegrees) || !Finite(pitchDegrees) ||
                !Finite(rollDegrees) || pilotHead.sqrMagnitude > 50f * 50f) return false;
            eye = Quaternion.Euler(-pitchDegrees, headingDegrees, -rollDegrees) * new Vector3(pilotHead.x, pilotHead.y, -pilotHead.z);
            return true;
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        private static bool DesktopCockpitView()
        {
            var view = Camera.main != null ? Camera.main.GetComponent<AircraftControl.Camera.AircraftCameraController>() : null;
            return view != null && view.AircraftTransform != null && UsesSmoothedCockpitRig(view);
        }

        private Transform GetPositionReference()
        {
            var view = Camera.main != null ? Camera.main.GetComponent<AircraftControl.Camera.AircraftCameraController>() : null;
            if (view != null && view.AircraftTransform != null)
                return UsesSmoothedCockpitRig(view) ? view.transform : view.AircraftTransform;
            if (positionReference != null)
            {
                return positionReference;
            }

            Camera camera = Camera.main ?? FindAnyObjectByType<Camera>();
            if (camera != null)
            {
                positionReference = camera.transform;
                return positionReference;
            }

            return transform;
        }
        
        /// <summary>
        /// The desktop cockpit camera follows the aircraft with position smoothing (cockpitPositionSmoothing), so in flight
        /// it trails the aircraft by about ground speed x 0.17 s. A traffic cue is a relative vector from ownship, so it
        /// must be anchored to the point the view is rendered from, or every target is shown as seen from that trailing
        /// point. A tracked XR head follows the aircraft directly, and chase/free views are not ownship views; those keep
        /// the aircraft transform.
        /// </summary>
        private static bool UsesSmoothedCockpitRig(AircraftControl.Camera.AircraftCameraController view)
        {
            if (view == null || view.Mode != AircraftControl.Camera.AircraftCameraController.CameraMode.Cockpit) return false;
            if (UnityEngine.XR.XRSettings.isDeviceActive) return false;
#if ENABLE_INPUT_SYSTEM
            var tracked = view.GetComponent<UnityEngine.InputSystem.XR.TrackedPoseDriver>();
            if (tracked != null && tracked.isActiveAndEnabled) return false;
#endif
            return true;
        }

        private Color GetColorForThreatLevel(ThreatLevel level)
        {
            if (indicatorController?.Settings != null)
            {
                return indicatorController.Settings.GetColorForTraffic(level);
            }
            
            return ThreatLevelConfig.GetColor(level);
        }
        
        private int GetPriorityForThreatLevel(ThreatLevel level)
        {
            switch (level)
            {
                case ThreatLevel.ResolutionAdvisory:
                    return 3;
                case ThreatLevel.TrafficAdvisory:
                    return 2;
                case ThreatLevel.Proximate:
                    return 1;
                default:
                    return 0;
            }
        }
        
        private void Log(string message)
        {
            if (verboseLogging)
            {
                Debug.Log($"[TrafficIndicatorBridge] {message}");
            }
        }
        
        #endregion
    }
    
    /// <summary>
    /// Implementation of IIndicatorTarget for traffic radar targets.
    /// </summary>
    public class TrafficIndicatorTarget : IIndicatorTarget, ITrafficIndicatorKinematics
    {
        public string id;
        public Vector3 worldPosition;
        public Transform projectionOrigin;
        public Vector3 worldOffset;
        public Color displayColor;
        public int priority;
        public string label;
        public float distanceNM;
        public float relativeAltitudeFeet;
        public ThreatLevel threatLevel;
        public TrafficRadarDataManager.AircraftType aircraftType;
        public float heading;
        public bool hasHeading, hasPitch, hasRoll, hasVerticalSpeed;
        public float pitchDegrees, rollDegrees, verticalSpeedFpm;
        public bool HasHeading => hasHeading;
        public bool HasPitch => hasPitch;
        public bool HasRoll => hasRoll;
        public bool HasVerticalSpeed => hasVerticalSpeed;
        public float PitchDegrees => pitchDegrees;
        public float RollDegrees => rollDegrees;
        public float VerticalSpeedFpm => verticalSpeedFpm;
        public float bearingFromOwn;
        /// <summary>Bounded projection between samples; null shows the latest sample (worldOffset) as received.</summary>
        public TrafficCueExtrapolator extrapolator;
        
        // IIndicatorTarget implementation
        public string Id => id;
        // Relative bearing is already in world-north axes. Only translate with
        // ownship; never rotate a target when the aircraft or pilot turns.
        public Vector3 WorldPosition
        {
            get
            {
                if (projectionOrigin == null) return worldPosition;
                Vector3 offset = worldOffset;
                if (extrapolator != null && extrapolator.TryEvaluate(id, Time.realtimeSinceStartupAsDouble, out Vector3 projected)) offset = projected;
                return projectionOrigin.position + offset;
            }
        }
        public Color DisplayColor => displayColor;
        public int Priority => priority;
        public IndicatorType Type => IndicatorType.Traffic;
        public string Label => label;
        public float DistanceNM => distanceNM;
        public float RelativeAltitudeFeet => relativeAltitudeFeet;
        public TrafficRadarDataManager.AircraftType AircraftType => aircraftType;
        public float Heading => heading;
    }
}
