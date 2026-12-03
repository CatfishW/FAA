using System.Collections.Generic;
using System.Globalization;
using AviationUI;
using FAA.XPlaneIntegration.Runtime;
using TMPro;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using WeatherRadar;

namespace FAA.Customization
{
    /// <summary>
    /// Research/simulator presentation, NOT certified weather-avoidance information.
    /// Conformal (3D) weather: it complements the 2D weather radar panel the way the 3D traffic cues complement the 2D scope.
    ///
    /// Cloud layers (X-Plane 12 regional layers, the simulator's own weather state): the base and, when X-Plane gives one, the top
    /// of up to three layers with coverage FEW or more are drawn as sparse earth-referenced surfaces (constant-range arcs: 1/2/4 NM
    /// for a base, dashed 2/4 NM for a top; no sheet), projected exactly like the horizon and pitch ladder (earth ray -> camera rotation ->
    /// unjittered projection, FaaRotorcraftCueMath.TryProjectLocal). Only surfaces within the vertical window of the ownship are drawn;
    /// each layer is labelled with its METAR coverage code and base/top in ft MSL; an amber caution appears near or inside a layer.
    ///
    /// Precipitation cells: exactly the cells the 2D panel shows. Each published radar picture is segmented
    /// (WeatherRadarCellExtractor) at the heading, position and range it was drawn for, fixed to the earth, and drawn as an outlined
    /// column (low-alpha fill) between the cloud base and tops in the WeatherRadarPalette colour. The X-Plane 12 feed carries no
    /// spatial reflectivity, so the picture's cell pattern is synthesized (SIM WX): cells are always labelled SIM and the legend says
    /// they are illustrative. Training (synthetic fallback) pictures are never placed in the scene.
    ///
    /// Shared HUD rules: fresh = feed healthy and packet age &lt;= a_max (1 s), otherwise everything is withdrawn and a boxed amber
    /// flag is shown; nothing is drawn before any X-Plane data has arrived (never invented weather); unusual attitude declutters the
    /// whole layer; lines break around FaaHudKeepOut rectangles and stay out of the attitude window (ladder, waterline, FPV: a cell
    /// straight ahead shows there as its low-alpha fill only);
    /// alpha follows FaaSpatialWorkspace.ForwardIntensityFor and strokes stay clear of an inspected side panel; text and lines are
    /// sized by visual angle (FaaRotorcraftCueMath.AngularSize) for desktop and native XR alike; Digital and Classic share it.
    /// One switch (FaaWeatherConformalToggle) defaults to the weather radar panel's DISPLAY state.
    /// </summary>
    [DefaultExecutionOrder(12110), DisallowMultipleComponent]
    [AddComponentMenu("FAA/HUD/Weather Conformal Layer")]
    public sealed class FaaWeatherConformalLayer : MonoBehaviour
    {
        private enum Zone { KeepOut, Flag }

        private struct FrameCell
        {
            public int Level;
            public Vector2 EastNorthNM;
            public float RangeNM, Bearing, RadiusNM;
        }

        [Header("References")]
        [SerializeField] private Camera view;
        [SerializeField] private Transform aircraft;
        [SerializeField] private XPlane12ApiHudBridge flightData;
        [Tooltip("Optional rotation from Unity world to the local earth frame (east X, up Y, north Z); none = world axes, as the rotorcraft layer.")]
        [SerializeField] private Transform earthFrame;
        [SerializeField] private XPlaneOriginalWeatherRadarProvider weatherProvider;

        [Header("Presentation")]
        [SerializeField, Min(10f)] private float angularDistanceMeters = 4000f;
        [SerializeField, Range(.1f, 2f)] private float maximumPacketAgeSeconds = FaaWeatherConformalMath.MaximumPacketAgeSeconds;
        [SerializeField, Range(500f, 10000f)] private float verticalWindowFeet = FaaWeatherConformalMath.DefaultVerticalWindowFeet;
        [SerializeField, Range(100f, 2000f)] private float nearLayerFeet = FaaWeatherConformalMath.NearLayerFeet;
        [SerializeField, Range(0, 12)] private int maximumCells = 6;
        [SerializeField, Range(5f, 80f)] private float maximumCellRangeNM = 40f;
        [Tooltip("Lowest palette level drawn as a 3D cell (2 = moderate cores). Light-rain areas stay on the 2D panel only.")]
        [SerializeField, Range(1, 4)] private int minimumCellLevel = 2;
        [SerializeField, Range(0f, .4f)] private float cellFillAlpha = .14f;
        [SerializeField, Range(0f, 40f)] private float keepOutPaddingReference = 8f;

        /// <summary>The published picture is current when it is no older than a_max plus its 1 s publication period, plus slack.</summary>
        public const float PictureMaximumAgeSeconds = 2.5f;
        public const string LegendText = "CELLS: SIM WX, ILLUSTRATIVE";
        private const string ProceduralPrefix = "FAAProceduralWeatherRadar";
        // Sparse by design: range arcs only (no radials, no sheet). Bases at 1/2/4 NM, the dashed tops at 2/4 NM.
        private static readonly float[] BaseArcRangesNM = { 1f, 2f, 4f };
        private static readonly float[] TopArcRangesNM = { 2f, 4f };
        private static readonly float[] LabelBearings = { 32f, -32f, 46f, -46f, 22f, -22f };
        private static readonly float[] LabelElevationsDegrees = { 5f, 10f, 15f };
        private const float ArcStepDegrees = 4f, MinimumSurfaceFeet = 50f;
        private const float MinimumCellRadiusNM = .25f, GlyphAdvanceEm = .70f, CapEm = .716f, HaloAlpha = .45f;
        private const float PrimaryArcmin = FaaRotorcraftCueMath.HudAlphanumericArcmin, SecondaryArcmin = 22f;
        private const int CellSegments = 24, LayerSlot = 0, CautionSlot = 3, FlagSlot = 4, LegendSlot = 5, CellSlot = 6, SlotCount = CellSlot + 12;
        private static readonly Vector2[] AnnunciationCandidates = { new(.5f, .165f), new(.5f, .125f), new(.16f, .42f), new(.84f, .42f), new(.16f, .62f), new(.84f, .62f) };

        private readonly FaaCloudLayer[] layers = new FaaCloudLayer[3];
        private readonly List<WeatherRadarCell> extracted = new(64);
        private readonly List<FaaWeatherGeoCell> pictureCells = new(64);
        private readonly FrameCell[] frameCells = new FrameCell[12];
        private readonly WeatherRadarCellExtractor extractor = new();
        private Color32[] pixelBuffer = new Color32[0];

        private readonly List<Vector3> vertices = new(4096);
        private readonly List<Color> colors = new(4096);
        private readonly List<int> triangles = new(6144), haloTriangles = new(6144), fillTriangles = new(2048);
        private readonly List<MeshRenderer> labelRenderers = new(SlotCount);
        private readonly TextMeshPro[] slots = new TextMeshPro[SlotCount];
        private readonly bool[] slotUsed = new bool[SlotCount], slotActive = new bool[SlotCount];
        private readonly string[] slotText = new string[SlotCount];
        private readonly Color[] slotColor = new Color[SlotCount];
        private static readonly string[] RollRegionIds =
            { "bank-end-left", "bank-end-right", "classic-roll-end-left", "classic-roll-end-right", "classic-roll-index", "classic-roll-pointer" };
        private readonly FaaHudKeepOut.IRegion[] rollRegions = new FaaHudKeepOut.IRegion[6];
        private int rollRegistryCount = -1;
        private readonly List<Rect> keepOuts = new(32), gridCuts = new(33), surfaceCuts = new(64), cellCuts = new(64), placed = new(16);
        private readonly List<CanvasGroup> visibilityGroups = new(4);
        private readonly float[] pieceStart = new float[40], pieceEnd = new float[40];
        private readonly float[] signature = new float[96], lastSignature = new float[96];
        private static string[] cellRangeText;

        private Mesh mesh;
        private MeshRenderer meshRenderer;
        private Material material, labelMaterial;
        private Transform geometryRoot, worldLabelRoot;
        private Canvas sourceCanvas;
        private Transform primaryHudRoot;
        private float radius, nextSourceSearch, intensity = 1f, worldTextLineHeight = 1f, capToLine = .64f;
        private float lineStroke, cellStroke, boxStroke, haloDegrees, haloPixels, primaryCapDegrees, secondaryCapDegrees;
        private bool frameVisible, warnedShader, nativeXr, classic, inspectionOcclusionActive, subscribed;
        private Matrix4x4 projection;
        private Quaternion viewRotation = Quaternion.identity, inverseViewRotation = Quaternion.identity;
        private Rect pixels, hudPixels, windowPx, inspectionOcclusion;
        private Vector2 focal = Vector2.one;
        private int signatureLength, lastSignatureLength = -1, lastRefreshFrame = -1, layerCount, frameCellCount;
        private Vector3 lastViewPosition;
        private Quaternion lastViewRotation;
        private bool lastHudVisible;
        private float ownFeet, ownHeading;
        private bool columnKnown, columnTopKnown;
        private float columnBaseFeet, columnTopFeet;
        private string cautionText, cachedCaution;
        private int cautionCode = -1, cautionHundreds;
        private FaaCloudProximity cautionProximity;
        private readonly string[] layerLabelText = new string[3];
        private readonly int[] layerLabelCode = new int[3], layerLabelBase = new int[3], layerLabelTop = new int[3];
        private bool pictureValid, pictureTraining;
        private float pictureRealtime = -1f, pictureHeading, pictureRangeNM;
        private double pictureLatitude, pictureLongitude;
        private XPlaneOriginalWeatherRadarProvider subscribedProvider;

        /// <summary>Qualification evaluated this frame (Off when the switch is off).</summary>
        public FaaWeatherDataState State { get; private set; }
        /// <summary>The amber flag shown while the picture is withdrawn (null when none).</summary>
        public string FlagText => frameVisible ? FaaWeatherConformalMath.FlagText(State) : null;
        /// <summary>Caution wording drawn this frame, or null.</summary>
        public string CautionText => cautionText;
        public int DrawnLayerSurfaces { get; private set; }
        public int DrawnCells { get; private set; }
        public int PictureCellCount => pictureCells.Count;
        /// <summary>True when the last picture received came from the synthetic training cells (never drawn here).</summary>
        public bool PictureIsTraining => pictureTraining;
        public bool LegendVisible { get; private set; }
        public bool Visible => frameVisible;

        public void Bind(Camera camera, Transform aircraftTransform, Canvas fixedFlightCanvas)
        {
            view = camera;
            aircraft = aircraftTransform;
            if (sourceCanvas == fixedFlightCanvas) return;
            sourceCanvas = fixedFlightCanvas;
            primaryHudRoot = sourceCanvas != null ? sourceCanvas.transform.Find("Second Interation GUI") : null;
            lastSignatureLength = -1;
        }

        private void OnEnable()
        {
            Application.onBeforeRender += RefreshBeforeRender;
            Camera.onPreCull += CameraReady;
            RenderPipelineManager.beginCameraRendering += PipelineCameraReady;
            lastSignatureLength = -1;
            Subscribe();
        }

        private void OnDisable()
        {
            Application.onBeforeRender -= RefreshBeforeRender;
            Camera.onPreCull -= CameraReady;
            RenderPipelineManager.beginCameraRendering -= PipelineCameraReady;
            Unsubscribe();
            SetRenderVisibility(false);
            frameVisible = false;
        }

        private void OnDestroy()
        {
            Unsubscribe();
            if (mesh != null) Destroy(mesh);
            if (material != null) Destroy(material);
            if (labelMaterial != null) Destroy(labelMaterial);
            if (geometryRoot != null) Destroy(geometryRoot.gameObject);
        }

        // ---- Sources ---------------------------------------------------------------------------------

        private void ResolveSources()
        {
            if ((flightData != null && weatherProvider != null) || Time.unscaledTime < nextSourceSearch) return;
            nextSourceSearch = Time.unscaledTime + 1f;
            if (flightData == null) flightData = FindFirstObjectByType<XPlane12ApiHudBridge>();
            if (weatherProvider == null)
            {
                // The provider that feeds the weather radar panel, so 2D and 3D always show the same picture.
                var panel = FaaRadarPresentation.ActiveWeather;
                var display = panel != null ? panel.GetComponentInChildren<XPlaneOriginalWeatherRadarDisplay>(true) : null;
                if (display != null) weatherProvider = display.GetComponentInParent<XPlaneOriginalWeatherRadarProvider>(true);
                if (weatherProvider == null && panel != null) weatherProvider = panel.GetComponentInChildren<XPlaneOriginalWeatherRadarProvider>(true);
                if (weatherProvider == null) weatherProvider = FindFirstObjectByType<XPlaneOriginalWeatherRadarProvider>(FindObjectsInactive.Include);
            }
            Subscribe();
        }

        private void Subscribe()
        {
            if (subscribed && subscribedProvider == weatherProvider) return;
            Unsubscribe();
            if (weatherProvider == null || !isActiveAndEnabled) return;
            weatherProvider.OnRadarDataUpdated += OnPicture;
            subscribedProvider = weatherProvider;
            subscribed = true;
        }

        private void Unsubscribe()
        {
            if (subscribedProvider != null) subscribedProvider.OnRadarDataUpdated -= OnPicture;
            subscribedProvider = null;
            subscribed = false;
        }

        /// <summary>
        /// A new radar picture was published (about 1 Hz). The provider's heading, position and range at this moment are the ones the
        /// picture was drawn for (the bridge sets them, then draws and publishes in the same call), so cells are fixed to the earth here.
        /// </summary>
        private void OnPicture(Texture2D texture)
        {
            pictureCells.Clear();
            pictureValid = false;
            if (texture == null || subscribedProvider == null) return;
            pictureRealtime = Time.realtimeSinceStartup;
            pictureTraining = texture.name.EndsWith(XPlaneOriginalWeatherRadarProvider.TrainingTextureSuffix, System.StringComparison.Ordinal);
            // Training cells are synthetic and not tied to X-Plane weather: never placed in the scene. A non-procedural raster has
            // unknown geometry and provenance: not placed either.
            if (pictureTraining || !texture.name.StartsWith(ProceduralPrefix, System.StringComparison.Ordinal) || !texture.isReadable) return;
            if (!ReadPixels(texture)) return;
            AcceptPicture(pixelBuffer, texture.width, texture.height, subscribedProvider.Heading, subscribedProvider.Latitude,
                subscribedProvider.Longitude, subscribedProvider.RangeNM);
        }

        private bool ReadPixels(Texture2D texture)
        {
            int n = texture.width * texture.height;
            if (n <= 0) return false;
            if (pixelBuffer.Length != n) pixelBuffer = new Color32[n];
            if (texture.format == TextureFormat.RGBA32)
            {
                NativeArray<Color32> data = texture.GetPixelData<Color32>(0);
                if (data.Length < n) return false;
                NativeArray<Color32>.Copy(data, pixelBuffer, n);
                return true;
            }
            var copy = texture.GetPixels32();
            if (copy.Length < n) return false;
            System.Array.Copy(copy, pixelBuffer, n);
            return true;
        }

        /// <summary>Segments one published picture into earth-fixed cells (also the entry point for fixtures and tests).</summary>
        public int AcceptPicture(Color32[] picture, int width, int height, float headingDegrees, double latitude, double longitude, float rangeNM)
        {
            pictureCells.Clear();
            pictureValid = false;
            if (picture == null || !FaaWeatherConformalMath.Finite(headingDegrees) || double.IsNaN(latitude) || double.IsNaN(longitude)) return 0;
            extractor.Extract(picture, width, height, rangeNM, extracted, 4, minimumCellLevel);
            for (int i = 0; i < extracted.Count; i++)
            {
                var cell = extracted[i];
                if (cell.RadiusNM < MinimumCellRadiusNM) continue;
                pictureCells.Add(new FaaWeatherGeoCell
                {
                    Level = cell.Level, RadiusNM = cell.RadiusNM,
                    EastNorthNM = FaaWeatherConformalMath.PictureToEarth(cell.OffsetNM, headingDegrees)
                });
            }
            pictureHeading = headingDegrees; pictureRangeNM = rangeNM;
            pictureLatitude = latitude; pictureLongitude = longitude;
            pictureValid = true;
            pictureRealtime = Time.realtimeSinceStartup;
            return pictureCells.Count;
        }

        // ---- Frame -----------------------------------------------------------------------------------

        private void LateUpdate()
        {
            ResolveSources();
            RefreshPresentation();
        }

        [BeforeRenderOrder(310)]
        private void RefreshBeforeRender()
        {
            bool hudVisible = IsSourceHudVisible();
            if (isActiveAndEnabled && view != null && (lastRefreshFrame != Time.frameCount ||
                lastViewPosition != view.transform.position || lastViewRotation != view.transform.rotation || lastHudVisible != hudVisible))
                RefreshPresentation();
        }
        private void PipelineCameraReady(ScriptableRenderContext context, Camera camera) => CameraReady(camera);
        private void CameraReady(Camera camera)
        {
            if (!isActiveAndEnabled) return;
            bool ours = camera == view || FAA.Headset.XR3DesktopHudPreview.IsPreviewCamera(camera);
            if (ours) RefreshBeforeRender();
            SetRenderVisibility(ours && frameVisible);
        }

        private void SetRenderVisibility(bool visible)
        {
            if (meshRenderer != null) meshRenderer.enabled = visible;
            for (int i = 0; i < labelRenderers.Count; i++) if (labelRenderers[i] != null) labelRenderers[i].enabled = visible;
        }

        private bool IsSourceHudVisible()
        {
            if (sourceCanvas == null || !sourceCanvas.isActiveAndEnabled) return false;
            if (primaryHudRoot == null) primaryHudRoot = sourceCanvas.transform.Find("Second Interation GUI");
            Transform node = primaryHudRoot != null ? primaryHudRoot : sourceCanvas.transform;
            if (!node.gameObject.activeInHierarchy) return false;
            float alpha = 1f;
            for (; node != null; node = node.parent)
            {
                node.GetComponents(visibilityGroups);
                bool ignoreParents = false;
                foreach (CanvasGroup group in visibilityGroups)
                {
                    if (group == null || !group.isActiveAndEnabled) continue;
                    alpha *= group.alpha;
                    ignoreParents |= group.ignoreParentGroups;
                }
                if (alpha <= .001f) return false;
                if (ignoreParents) break;
            }
            return true;
        }

        public void RefreshPresentation()
        {
            var data = flightData != null ? flightData.LatestFlightData : null;
            var snapshot = flightData != null ? flightData.LatestSnapshot : null;
            var weather = snapshot != null ? snapshot.Weather : null;
            bool fresh = flightData != null && FaaRotorcraftCueMath.Fresh(flightData.IsFeedHealthy, flightData.LastPacketAgeSeconds, maximumPacketAgeSeconds);
            bool liveAttitude = fresh && data != null && data.attitudeValid && FaaRotorcraftCueMath.Finite(data.pitch) &&
                FaaRotorcraftCueMath.Finite(data.roll) && FaaRotorcraftCueMath.Finite(data.heading);
            bool layersValid = FaaWeatherConformalMath.TryReadLayers(weather, layers, out layerCount);
            bool altitudeValid = data != null && FaaRotorcraftCueMath.Finite(data.altitudeMSL);
            State = FaaWeatherConformalMath.Qualify(FaaWeatherConformalToggle.IsOn, data != null,
                flightData != null && flightData.IsFeedHealthy, flightData != null ? flightData.LastPacketAgeSeconds : float.PositiveInfinity,
                // Without X-Plane cloud coverage an empty scene would read as "clear": that is flagged (WX 3D NO DATA), not drawn.
                liveAttitude, FaaWeatherConformalMath.HasCloudValues(weather), layersValid && altitudeValid, maximumPacketAgeSeconds);
            bool drawState = State == FaaWeatherDataState.Live || FaaWeatherConformalMath.FlagText(State) != null;
            lastHudVisible = IsSourceHudVisible();
            // Unusual attitude keeps only what recognition and recovery need: the whole weather layer is decluttered.
            frameVisible = drawState && !FaaRotorcraftConformalLayer.UnusualAttitudeActive && view != null && !view.orthographic &&
                aircraft != null && lastHudVisible;
            if (!frameVisible || !EnsureBuilt())
            {
                frameVisible = false;
                SetRenderVisibility(false);
                lastSignatureLength = -1;
                DrawnLayerSurfaces = DrawnCells = 0; LegendVisible = false; cautionText = null;
                return;
            }
            Vector3 eye = view.transform.position;
            lastRefreshFrame = Time.frameCount;
            lastViewPosition = eye;
            lastViewRotation = view.transform.rotation;
            geometryRoot.SetPositionAndRotation(eye, Quaternion.identity);
            geometryRoot.localScale = Vector3.one;
            radius = Mathf.Min(Mathf.Max(10f, angularDistanceMeters), view.farClipPlane * .75f);
            if (radius <= view.nearClipPlane * 2f)
            {
                frameVisible = false;
                SetRenderVisibility(false);
                lastSignatureLength = -1;
                return;
            }
            var workspace = FaaSpatialWorkspace.Current;
            nativeXr = workspace != null && workspace.NativeXr;
            classic = workspace != null && workspace.UsesClassicAttitude;
            intensity = Mathf.Clamp01(FaaSpatialWorkspace.ForwardIntensityFor(transform));
            CacheView();
            ComputeSizes();
            RefreshZones(workspace);
            ownFeet = altitudeValid ? data.altitudeMSL : float.NaN;
            ownHeading = data != null && FaaRotorcraftCueMath.Finite(data.heading) ? data.heading : 0f;
            columnKnown = FaaWeatherConformalMath.CellColumn(layers, layerCount, out columnBaseFeet, out columnTopFeet, out columnTopKnown);
            SelectFrameCells(snapshot);
            BuildSignature();
            if (SignatureChanged()) Rebuild();
            SetRenderVisibility(true);
        }

        /// <summary>The cells of the current picture, relative to the ownship now (earth-fixed), heaviest and nearest first.</summary>
        private void SelectFrameCells(XPlane12ApiSnapshot snapshot)
        {
            frameCellCount = 0;
            if (State != FaaWeatherDataState.Live || !pictureValid || pictureTraining || maximumCells <= 0) return;
            if (Time.realtimeSinceStartup - pictureRealtime > PictureMaximumAgeSeconds) return;
            // The 2D panel is the reference: cells appear only while its weather data is live (not stale, standby, power off or
            // training), whatever its own DISPLAY selector shows.
            var panel = FaaRadarPresentation.ActiveWeather;
            if (panel != null && panel.DataStateIgnoringDisplay != FaaRadarPresentation.DataState.Live) return;
            var aircraftValues = snapshot != null ? snapshot.Aircraft : null;
            if (aircraftValues == null || !aircraftValues.TryGetValue("sim/flightmodel/position/latitude", out float lat) ||
                !aircraftValues.TryGetValue("sim/flightmodel/position/longitude", out float lon) ||
                !FaaWeatherConformalMath.Finite(lat) || !FaaWeatherConformalMath.Finite(lon)) return;
            int limit = Mathf.Min(maximumCells, frameCells.Length);
            for (int i = 0; i < pictureCells.Count; i++)
            {
                var geo = pictureCells[i];
                Vector2 en = FaaWeatherConformalMath.CellFromOwnship(geo.EastNorthNM, pictureLatitude, pictureLongitude, lat, lon);
                float range = en.magnitude;
                if (range > maximumCellRangeNM || !FaaWeatherConformalMath.Finite(range)) continue;
                var cell = new FrameCell { Level = geo.Level, EastNorthNM = en, RangeNM = range, RadiusNM = geo.RadiusNM, Bearing = FaaWeatherConformalMath.TrueBearing(en) };
                // Insertion into the bounded, ordered set (heavier first, then nearer).
                int at = frameCellCount;
                while (at > 0 && FaaWeatherConformalMath.CompareCells(cell.Level, cell.RangeNM, frameCells[at - 1].Level, frameCells[at - 1].RangeNM) < 0) at--;
                if (at >= limit) continue;
                for (int j = Mathf.Min(frameCellCount, limit - 1); j > at; j--) frameCells[j] = frameCells[j - 1];
                frameCells[at] = cell;
                if (frameCellCount < limit) frameCellCount++;
            }
        }

        private bool EnsureBuilt()
        {
            if (mesh != null) return true;
            Shader shader = Resources.Load<Shader>("Shaders/FaaRotorcraftConformal");
            if (shader == null || !shader.isSupported)
            {
                if (!warnedShader) Debug.LogError("[FAA weather 3D] Conformal line shader unavailable; weather layer suppressed.");
                warnedShader = true;
                return false;
            }
            var go = new GameObject("FAA Weather World Cues", typeof(MeshFilter), typeof(MeshRenderer));
            go.layer = FAA.Headset.XR3MixedRealityPresentation.HudLayer;
            geometryRoot = go.transform;
            geometryRoot.SetParent(transform, false);
            mesh = new Mesh { name = "FAA weather cue mesh", indexFormat = IndexFormat.UInt32 };
            mesh.MarkDynamic();
            go.GetComponent<MeshFilter>().sharedMesh = mesh;
            material = new Material(shader) { name = "FAA weather lines (runtime)", enableInstancing = true };
            meshRenderer = go.GetComponent<MeshRenderer>();
            // Submeshes: 0 dark halo, 1 low-alpha cell fill, 2 lines. Drawn under the flight symbology (5040).
            meshRenderer.sharedMaterials = new[] { material, material, material };
            meshRenderer.shadowCastingMode = ShadowCastingMode.Off;
            meshRenderer.receiveShadows = false;
            meshRenderer.allowOcclusionWhenDynamic = false;
            meshRenderer.sortingOrder = 5030;
            var labelRoot = new GameObject("FAA Weather Labels");
            labelRoot.transform.SetParent(geometryRoot, false);
            worldLabelRoot = labelRoot.transform;
            var font = TMP_Settings.defaultFontAsset;
            if (font != null)
            {
                labelMaterial = new Material(font.material) { name = "FAA weather text (runtime)", enableInstancing = true };
                var overlayTemplate = Resources.Load<Material>("Shaders/FaaRotorcraftText");
                if (overlayTemplate != null) labelMaterial.shader = overlayTemplate.shader;
                if (labelMaterial.HasProperty("_UnderlayColor"))
                {
                    labelMaterial.EnableKeyword("UNDERLAY_ON");
                    labelMaterial.SetColor("_UnderlayColor", new Color(0f, 0f, 0f, .75f));
                    if (labelMaterial.HasProperty("_UnderlayDilate")) labelMaterial.SetFloat("_UnderlayDilate", .35f);
                    if (labelMaterial.HasProperty("_UnderlaySoftness")) labelMaterial.SetFloat("_UnderlaySoftness", .3f);
                }
                var face = font.faceInfo;
                float line = face.ascentLine - face.descentLine;
                capToLine = line > 0f && face.capLine > 0f ? Mathf.Clamp(face.capLine / line, .45f, .85f) : .64f;
            }
            return true;
        }

        private void CacheView()
        {
            projection = view.nonJitteredProjectionMatrix;
            viewRotation = view.transform.rotation;
            inverseViewRotation = Quaternion.Inverse(viewRotation);
            pixels = view.pixelRect;
            focal = new Vector2(Mathf.Abs(projection.m00) * pixels.width * .5f, Mathf.Abs(projection.m11) * pixels.height * .5f);
            if (!FaaRotorcraftCueMath.Finite(focal.x) || !FaaRotorcraftCueMath.Finite(focal.y) || focal.x < 1f || focal.y < 1f)
            {
                float f = pixels.height * .5f / Mathf.Tan(Mathf.Clamp(view.fieldOfView, 5f, 170f) * .5f * Mathf.Deg2Rad);
                focal = new Vector2(f, f);
            }
        }

        private void ComputeSizes()
        {
            float fov = view.fieldOfView, h = pixels.height, mrad = FaaRotorcraftCueMath.ArcminPerMilliradian;
            lineStroke = Mathf.Max(.04f, FaaRotorcraftCueMath.AngularSize(.8f * mrad, fov, h, nativeXr));
            cellStroke = Mathf.Max(.05f, FaaRotorcraftCueMath.AngularSize(1.1f * mrad, fov, h, nativeXr));
            boxStroke = Mathf.Max(.05f, FaaRotorcraftCueMath.AngularSize(1.2f * mrad, fov, h, nativeXr));
            haloDegrees = FaaRotorcraftCueMath.AngularSize(.5f * mrad, fov, h, nativeXr);
            primaryCapDegrees = FaaRotorcraftCueMath.AngularSize(PrimaryArcmin, fov, h, nativeXr);
            secondaryCapDegrees = FaaRotorcraftCueMath.AngularSize(SecondaryArcmin, fov, h, nativeXr);
            haloPixels = focal.y * Mathf.Tan(haloDegrees * Mathf.Deg2Rad);
        }

        private void RefreshZones(FaaSpatialWorkspace workspace)
        {
            Rect panel = default;
            inspectionOcclusionActive = !nativeXr && workspace != null && workspace.TryGetInspectedPanelRect(out panel) &&
                FaaRotorcraftCueMath.FiniteRect(panel) && panel.width > 0f && panel.height > 0f;
            inspectionOcclusion = inspectionOcclusionActive ? panel : default;
            bool angularHud = nativeXr && sourceCanvas != null && sourceCanvas.rootCanvas.renderMode == RenderMode.WorldSpace;
            hudPixels = angularHud ? FaaRotorcraftConformalLayer.ProjectHudViewport(sourceCanvas, view, new Rect(0, 0, 1, 1)) : pixels;
            if (!FaaRotorcraftCueMath.FiniteRect(hudPixels) || hudPixels.width < 1f || hudPixels.height < 1f) hudPixels = pixels;
            float pad = keepOutPaddingReference * hudPixels.height / FaaRotorcraftCueMath.ReferenceCanvasHeight;
            keepOuts.Clear();
            FaaHudKeepOut.Collect(keepOuts, true);
            if (TryRollScaleBox(out Rect roll)) keepOuts.Add(roll);
            for (int i = 0; i < keepOuts.Count; i++)
            {
                Rect r = keepOuts[i];
                keepOuts[i] = Rect.MinMaxRect(r.xMin - pad, r.yMin - pad, r.xMax + pad, r.yMax + pad);
            }
            windowPx = angularHud ? FaaRotorcraftConformalLayer.ProjectHudViewport(sourceCanvas, view, FaaHudKeepOut.DefaultAttitudeViewport)
                : FaaHudKeepOut.AttitudeWindow(pixels.width, pixels.height);
            // The cloud grid never enters the attitude window (pitch ladder, waterline, FPV) nor a protected area.
            gridCuts.Clear();
            gridCuts.AddRange(keepOuts);
            gridCuts.Add(Rect.MinMaxRect(windowPx.xMin - pad, windowPx.yMin - pad, windowPx.xMax + pad, windowPx.yMax + pad));
        }

        /// <summary>
        /// The roll scale above the attitude field registers only its end marks (Classic: also its index and pointer); the arc
        /// between them is not a keep-out. Weather lines, fills and labels stay off the whole arc: the box spanning both end marks,
        /// raised by 0.75 of their half-span (a +/-60 deg arc rises 0.58 half-spans above its ends, plus the tick marks).
        /// Region references are cached and re-resolved only when the registry changes (no per-frame string work).
        /// </summary>
        private bool TryRollScaleBox(out Rect box)
        {
            box = default;
            var regions = FaaHudKeepOut.Regions;
            bool stale = regions.Count != rollRegistryCount;
            for (int i = 0; !stale && i < rollRegions.Length; i++) stale = rollRegions[i] is Object o && o == null;
            if (stale)
            {
                rollRegistryCount = regions.Count;
                System.Array.Clear(rollRegions, 0, rollRegions.Length);
                for (int i = 0; i < regions.Count; i++)
                {
                    var r = regions[i];
                    if (r == null || r is Object o && o == null || r.Kind != FaaKeepOutKind.Symbology) continue;
                    int k = System.Array.IndexOf(RollRegionIds, r.Id);
                    if (k >= 0) rollRegions[k] = r;
                }
            }
            // Digital end marks (0, 1), else Classic end marks (2, 3) with index and pointer (4, 5).
            for (int family = 0; family < 2; family++)
            {
                int first = family == 0 ? 0 : 2, last = family == 0 ? 1 : 5;
                if (rollRegions[first] == null || rollRegions[first + 1] == null ||
                    !rollRegions[first].TryGetScreenRect(out Rect a) || !rollRegions[first + 1].TryGetScreenRect(out Rect b)) continue;
                float x0 = Mathf.Min(a.xMin, b.xMin), x1 = Mathf.Max(a.xMax, b.xMax);
                float y0 = Mathf.Min(a.yMin, b.yMin), y1 = Mathf.Max(a.yMax, b.yMax) + .75f * (x1 - x0) * .5f;
                for (int k = first + 2; k <= last; k++)
                    if (rollRegions[k] != null && rollRegions[k].TryGetScreenRect(out Rect extra)) y1 = Mathf.Max(y1, extra.yMax);
                box = Rect.MinMaxRect(x0, y0, x1, y1);
                if (FaaRotorcraftCueMath.FiniteRect(box) && box.width > 1f && box.height > 1f) return true;
            }
            return false;
        }

        // ---- Signature -------------------------------------------------------------------------------

        private void Sig(float value) { if (signatureLength < signature.Length) signature[signatureLength++] = value; }
        private void Sig(bool value) => Sig(value ? 1f : 0f);
        private void Sig(Rect r) { Sig(r.x); Sig(r.y); Sig(r.width); Sig(r.height); }

        private void BuildSignature()
        {
            signatureLength = 0;
            Sig(viewRotation.x); Sig(viewRotation.y); Sig(viewRotation.z); Sig(viewRotation.w);
            Sig(view.fieldOfView); Sig(pixels); Sig(projection.m00); Sig(projection.m11); Sig(projection.m02); Sig(projection.m12);
            Sig(radius); Sig(intensity); Sig(primaryCapDegrees); Sig(windowPx); Sig(hudPixels);
            Sig(inspectionOcclusionActive); Sig(inspectionOcclusion); Sig(nativeXr); Sig(classic);
            float x0 = 0f, y0 = 0f, x1 = 0f, y1 = 0f;
            for (int i = 0; i < keepOuts.Count; i++) { Rect r = keepOuts[i]; x0 += r.xMin; y0 += r.yMin; x1 += r.xMax; y1 += r.yMax; }
            Sig(keepOuts.Count); Sig(x0); Sig(y0); Sig(x1); Sig(y1);
            Sig((float)State); Sig(ownFeet); Sig(ownHeading); Sig(verticalWindowFeet); Sig(nearLayerFeet); Sig(cellFillAlpha);
            if (earthFrame != null) { Quaternion q = earthFrame.rotation; Sig(q.x); Sig(q.y); Sig(q.z); Sig(q.w); }
            for (int i = 0; i < layerCount; i++)
            {
                var l = layers[i];
                Sig((float)l.Code + (l.BaseKnown ? 8f : 0f) + (l.TopKnown ? 16f : 0f)); Sig(l.BaseFeet); Sig(l.TopFeet);
            }
            Sig(frameCellCount);
            for (int i = 0; i < frameCellCount; i++)
            {
                var c = frameCells[i];
                Sig(c.Level + c.RadiusNM * .001f); Sig(c.EastNorthNM.x); Sig(c.EastNorthNM.y);
            }
        }

        private bool SignatureChanged()
        {
            bool changed = signatureLength != lastSignatureLength;
            for (int i = 0; !changed && i < signatureLength; i++) changed = !signature[i].Equals(lastSignature[i]);
            if (!changed) return false;
            System.Array.Copy(signature, lastSignature, signatureLength);
            lastSignatureLength = signatureLength;
            return true;
        }

        // ---- Rebuild ---------------------------------------------------------------------------------

        private void Rebuild()
        {
            vertices.Clear(); colors.Clear(); triangles.Clear(); haloTriangles.Clear(); fillTriangles.Clear(); placed.Clear();
            System.Array.Clear(slotUsed, 0, SlotCount);
            DrawnLayerSurfaces = DrawnCells = 0;
            LegendVisible = false;
            cautionText = null;
            string flag = FaaWeatherConformalMath.FlagText(State);
            if (flag != null)
            {
                // Withdrawn: no layers, no cells, only the flag where weather annunciations live.
                Annunciate(FlagSlot, flag, FaaHudStyle.Amber, true);
            }
            else if (State == FaaWeatherDataState.Live)
            {
                // Text is placed first, in priority order (caution, legend, cell labels, layer labels); every line then breaks
                // around all placed text, so nothing is drawn through a label.
                ComputeCaution();
                if (cautionText != null) Annunciate(CautionSlot, cautionText, FaaHudStyle.Amber, false);
                bool legend = frameCellCount > 0 && Annunciate(LegendSlot, LegendText, FaaHudStyle.White, false, SecondaryArcmin);
                ColumnHeights(out float dhBase, out float dhTop);
                PlaceCellLabels(dhBase, dhTop);
                DrawLayers();
                DrawCells(dhBase, dhTop);
                LegendVisible = legend && DrawnCells > 0;
                if (legend && !LegendVisible) slotUsed[LegendSlot] = false;
            }
            for (int i = 0; i < SlotCount; i++)
                if (slotActive[i] && !slotUsed[i] && slots[i] != null) { slots[i].gameObject.SetActive(false); slotActive[i] = false; }
            mesh.Clear();
            mesh.SetVertices(vertices); mesh.SetColors(colors);
            mesh.subMeshCount = 3;
            mesh.SetTriangles(haloTriangles, 0, false);
            mesh.SetTriangles(fillTriangles, 1, false);
            mesh.SetTriangles(triangles, 2, false);
            mesh.RecalculateBounds();
        }

        private Vector3 EarthVector(Vector3 direction) => earthFrame != null ? earthFrame.rotation * direction : direction;

        /// <summary>Unit direction to a point at east/north offset <paramref name="eastNorthNM"/> on the surface <paramref name="deltaHeightMeters"/> above the eye.</summary>
        private Vector3 PointDirection(Vector2 eastNorthNM, float deltaHeightMeters)
        {
            float range = eastNorthNM.magnitude * FaaWeatherConformalMath.MetersPerNauticalMile;
            return EarthVector(FaaWeatherConformalMath.SurfaceDirection(deltaHeightMeters, range, FaaWeatherConformalMath.TrueBearing(eastNorthNM)));
        }

        private Vector3 SurfaceDirection(float deltaHeightMeters, float rangeNM, float bearing) =>
            EarthVector(FaaWeatherConformalMath.SurfaceDirection(deltaHeightMeters, rangeNM * FaaWeatherConformalMath.MetersPerNauticalMile, bearing));

        // ---- Cloud layers ----------------------------------------------------------------------------

        /// <summary>Caution for the nearest meaningful layer the ownship is in or within <see cref="nearLayerFeet"/> of.</summary>
        private void ComputeCaution()
        {
            FaaCloudProximity worst = FaaCloudProximity.Clear;
            float worstDistance = float.PositiveInfinity;
            int worstLayer = -1;
            for (int i = 0; i < layerCount; i++)
            {
                var layer = layers[i];
                if (!layer.Meaningful || !layer.BaseKnown) continue;
                var proximity = FaaWeatherConformalMath.Proximity(layer, ownFeet, nearLayerFeet, out float distance);
                if (proximity != FaaCloudProximity.Clear && (worstLayer < 0 || Severity(proximity) > Severity(worst) ||
                    Severity(proximity) == Severity(worst) && distance < worstDistance))
                { worst = proximity; worstDistance = distance; worstLayer = i; }
            }
            if (worstLayer < 0) return;
            // Rebuilt every time the view moves: the string is cached by its content, not rebuilt.
            int code = (int)layers[worstLayer].Code, hundreds = FaaWeatherConformalMath.RoundHundreds(worstDistance);
            if (code != cautionCode || worst != cautionProximity || hundreds != cautionHundreds || cachedCaution == null)
            {
                cautionCode = code; cautionProximity = worst; cautionHundreds = hundreds;
                cachedCaution = FaaWeatherConformalMath.CautionText(layers[worstLayer], worst, worstDistance);
            }
            cautionText = cachedCaution;
        }

        private void DrawLayers()
        {
            // Labels first (on the base; on the top when only the top is in the vertical window or the base has no clear spot),
            // then the arcs around them. Inside a layer the base lies below the horizon, where the lower instruments (torque,
            // rotor, heading) can take every label slot, so the label moves to the top instead of disappearing.
            for (int i = 0; i < layerCount; i++)
            {
                var layer = layers[i];
                if (!layer.Meaningful || !layer.BaseKnown) continue;
                bool baseShown = SurfaceShown(layer.BaseFeet), topShown = layer.TopKnown && SurfaceShown(layer.TopFeet);
                bool labelled = baseShown && LabelLayer(i, layer, (layer.BaseFeet - ownFeet) * FaaWeatherConformalMath.FeetToMeters);
                if (!labelled && topShown) LabelLayer(i, layer, (layer.TopFeet - ownFeet) * FaaWeatherConformalMath.FeetToMeters);
            }
            surfaceCuts.Clear(); surfaceCuts.AddRange(gridCuts); surfaceCuts.AddRange(placed);
            for (int i = 0; i < layerCount; i++)
            {
                var layer = layers[i];
                if (!layer.Meaningful || !layer.BaseKnown) continue;
                DrawSurface(layer.BaseFeet, false);
                if (layer.TopKnown) DrawSurface(layer.TopFeet, true);
            }
        }

        /// <summary>
        /// A surface is drawn when it is inside the vertical window and not within <see cref="MinimumSurfaceFeet"/> of the eye
        /// (there it lies on the horizon line: the caution text carries it, no second horizon is drawn).
        /// </summary>
        private bool SurfaceShown(float surfaceFeet) =>
            FaaWeatherConformalMath.SurfaceInWindow(surfaceFeet, ownFeet, verticalWindowFeet) && Mathf.Abs(surfaceFeet - ownFeet) >= MinimumSurfaceFeet;

        private static int Severity(FaaCloudProximity p) => p == FaaCloudProximity.Inside ? 3 : p == FaaCloudProximity.AboveBaseTopUnknown ? 2 :
            p == FaaCloudProximity.Clear ? 0 : 1;

        /// <summary>Sparse earth-referenced surface: constant-range arcs (1/2/4 NM base, 2/4 NM top). Tops are dashed, bases solid.</summary>
        private bool DrawSurface(float surfaceFeet, bool top)
        {
            if (!SurfaceShown(surfaceFeet)) return false;
            float dh = (surfaceFeet - ownFeet) * FaaWeatherConformalMath.FeetToMeters;
            Color tint = FaaHudStyle.WithAlpha(FaaHudStyle.Cyan, top ? FaaHudStyle.MinQuietAlpha : .85f);
            Rect area = Expanded(pixels, .08f);
            float[] ranges = top ? TopArcRangesNM : BaseArcRangesNM;
            for (int r = 0; r < ranges.Length; r++)
            {
                float range = ranges[r];
                Vector3 previous = SurfaceDirection(dh, range, 0f);
                bool previousOk = ToPixel(previous, out Vector2 pp);
                int steps = Mathf.RoundToInt(360f / ArcStepDegrees);
                for (int s = 1; s <= steps; s++)
                {
                    Vector3 next = SurfaceDirection(dh, range, s * ArcStepDegrees);
                    bool nextOk = ToPixel(next, out Vector2 np);
                    if (previousOk && nextOk && (!top || (s & 1) == 0) && (area.Contains(pp) || area.Contains(np)))
                        Segment(previous, next, pp, np, tint, lineStroke, surfaceCuts);
                    previous = next; pp = np; previousOk = nextOk;
                }
            }
            DrawnLayerSurfaces++;
            return true;
        }

        /// <summary>Places the layer's label on the surface <paramref name="deltaHeightMeters"/> from the ownship; false when no slot is clear.</summary>
        private bool LabelLayer(int index, in FaaCloudLayer layer, float deltaHeightMeters)
        {
            int baseKey = layer.BaseKnown ? FaaWeatherConformalMath.RoundHundreds(layer.BaseFeet) : int.MinValue;
            int topKey = layer.TopKnown ? FaaWeatherConformalMath.RoundHundreds(layer.TopFeet) : int.MinValue;
            if (layerLabelText[index] == null || layerLabelCode[index] != (int)layer.Code || layerLabelBase[index] != baseKey || layerLabelTop[index] != topKey)
            {
                layerLabelCode[index] = (int)layer.Code; layerLabelBase[index] = baseKey; layerLabelTop[index] = topKey;
                layerLabelText[index] = FaaWeatherConformalMath.LayerLabel(layer);
            }
            string text = layerLabelText[index];
            // On the surface 5 deg from the horizon, then 10 and 15 deg (nearer on the same surface) when the band is taken.
            for (int e = 0; e < LabelElevationsDegrees.Length; e++)
            {
                float range = FaaWeatherConformalMath.RangeForElevation(deltaHeightMeters, LabelElevationsDegrees[e]) / FaaWeatherConformalMath.MetersPerNauticalMile;
                for (int attempt = 0; attempt < LabelBearings.Length; attempt++)
                {
                    float bearing = ownHeading + LabelBearings[(index * 2 + attempt) % LabelBearings.Length];
                    Vector3 direction = SurfaceDirection(deltaHeightMeters, range, bearing);
                    if (direction == Vector3.zero) continue;
                    if (Label(LayerSlot + index, text, direction * radius, FaaHudStyle.WithAlpha(FaaHudStyle.Cyan, .95f), Zone.KeepOut, SecondaryArcmin)) return true;
                }
            }
            return false;
        }

        // ---- Precipitation cells ---------------------------------------------------------------------

        private void ColumnHeights(out float dhBase, out float dhTop)
        {
            dhBase = columnKnown ? (columnBaseFeet - ownFeet) * FaaWeatherConformalMath.FeetToMeters : 0f;
            dhTop = columnKnown ? (columnTopFeet - ownFeet) * FaaWeatherConformalMath.FeetToMeters : 0f;
        }

        /// <summary>
        /// One label per cell above its column (centre, then either silhouette edge), heaviest and nearest first: always "SIM",
        /// never a measured return.
        /// </summary>
        private void PlaceCellLabels(float dhBase, float dhTop)
        {
            float em = focal.y * Mathf.Tan(secondaryCapDegrees * Mathf.Deg2Rad) / CapEm;
            for (int i = 0; i < frameCellCount; i++)
            {
                var cell = frameCells[i];
                Color color = WeatherRadarPalette.ForLevel(cell.Level);
                color.a = 1f;
                float half = cell.RangeNM > cell.RadiusNM ? Mathf.Asin(Mathf.Clamp01(cell.RadiusNM / cell.RangeNM)) * Mathf.Rad2Deg : 0f;
                // Just above the column top (centre, right edge, left edge), then one line higher.
                bool placedLabel = false;
                for (int attempt = 0; attempt < 6 && !placedLabel; attempt++)
                {
                    int k = attempt % 3;
                    float lift = attempt < 3 ? 1.3f : 2.6f;
                    float bearing = cell.Bearing + (k == 0 ? 0f : k == 1 ? half : -half);
                    Vector3 anchor = SurfaceDirection(columnKnown ? Mathf.Max(dhBase, dhTop) : 0f, cell.RangeNM, bearing);
                    if (anchor == Vector3.zero || !ToPixel(anchor, out Vector2 p) || !FromPixel(p + new Vector2(0f, lift * em), out Vector3 up)) continue;
                    placedLabel = Label(CellSlot + i, CellText(cell.RangeNM), up * radius, color, Zone.KeepOut, SecondaryArcmin);
                }
            }
        }

        private void DrawCells(float dhBase, float dhTop)
        {
            // Outlines stay out of protected areas, the attitude window (ladder, waterline, FPV: a cell ahead shows there as its
            // low-alpha fill only) and every placed label.
            cellCuts.Clear(); cellCuts.AddRange(gridCuts); cellCuts.AddRange(placed);
            for (int i = 0; i < frameCellCount; i++)
            {
                var cell = frameCells[i];
                Color outline = WeatherRadarPalette.ForLevel(cell.Level);
                outline.a = .92f;
                Color fill = outline; fill.a = cellFillAlpha;
                bool drawn = columnKnown ? DrawColumn(cell, dhBase, dhTop, outline, fill) : DrawBearingMarks(cell, outline);
                if (drawn) DrawnCells++;
                else slotUsed[CellSlot + i] = false; // no orphan label
            }
        }

        private static string CellText(float rangeNM)
        {
            int nm = Mathf.Clamp(Mathf.RoundToInt(rangeNM), 0, 99);
            cellRangeText ??= new string[100];
            return cellRangeText[nm] ??= "SIM " + nm.ToString(CultureInfo.InvariantCulture) + " NM";
        }

        /// <summary>
        /// Outlined column: the near half of the base ring, the full top ring, the two silhouette edges (tangent bearings from the eye)
        /// and a low-alpha fill on the near face. The far half of the base ring is hidden behind the column.
        /// </summary>
        private bool DrawColumn(in FrameCell cell, float dhBase, float dhTop, Color outline, Color fill)
        {
            Vector2 c = cell.EastNorthNM;
            float rc = cell.RadiusNM, rangeNM = cell.RangeNM;
            bool outside = rangeNM > rc * 1.05f;
            bool hasHeight = Mathf.Abs(dhTop - dhBase) > 1f;
            float nearAngle = Mathf.Atan2(-c.x, -c.y); // direction from the cell centre toward the eye (compass, radians)
            float span = outside ? Mathf.Acos(Mathf.Clamp(rc / rangeNM, -1f, 1f)) : Mathf.PI;
            int before = triangles.Count;
            // Top ring (full) and base ring (near half when the column has height; full otherwise).
            Ring(c, rc, dhTop, -Mathf.PI, Mathf.PI, outline);
            if (hasHeight) Ring(c, rc, dhBase, nearAngle - span, nearAngle + span, outline);
            if (!hasHeight || !outside) return triangles.Count > before;
            // Silhouette edges at the tangent points: same bearing, two heights -> a vertical great circle (an exact chord).
            for (int side = -1; side <= 1; side += 2)
            {
                float a = nearAngle + side * span;
                Vector2 t = c + new Vector2(Mathf.Sin(a), Mathf.Cos(a)) * rc;
                Vector3 lo = PointDirection(t, dhBase), hi = PointDirection(t, dhTop);
                if (ToPixel(lo, out Vector2 pl) && ToPixel(hi, out Vector2 ph)) Segment(lo, hi, pl, ph, outline, cellStroke, cellCuts);
            }
            // Near-face fill, skipped where it would cover a protected area or an inspected panel. With the Classic attitude
            // instrument the attitude window is an instrument face (ADI), not the outside view: no fill there either.
            // About 1.5 deg per piece, so a skipped piece leaves only a narrow gap beside a protected area.
            int pieces = Mathf.Clamp(Mathf.CeilToInt(2f * Mathf.Asin(Mathf.Clamp01(rc / rangeNM)) * Mathf.Rad2Deg / 1.5f), 6, 40);
            for (int k = 0; k < pieces; k++)
            {
                float a0 = nearAngle - span + 2f * span * k / pieces, a1 = nearAngle - span + 2f * span * (k + 1) / pieces;
                Vector2 e0 = c + new Vector2(Mathf.Sin(a0), Mathf.Cos(a0)) * rc, e1 = c + new Vector2(Mathf.Sin(a1), Mathf.Cos(a1)) * rc;
                Vector3 b0 = PointDirection(e0, dhBase), b1 = PointDirection(e1, dhBase), t0 = PointDirection(e0, dhTop), t1 = PointDirection(e1, dhTop);
                if (!ToPixel(b0, out Vector2 q0) || !ToPixel(b1, out Vector2 q1) || !ToPixel(t0, out Vector2 q2) || !ToPixel(t1, out Vector2 q3)) continue;
                Rect box = Rect.MinMaxRect(Mathf.Min(Mathf.Min(q0.x, q1.x), Mathf.Min(q2.x, q3.x)), Mathf.Min(Mathf.Min(q0.y, q1.y), Mathf.Min(q2.y, q3.y)),
                    Mathf.Max(Mathf.Max(q0.x, q1.x), Mathf.Max(q2.x, q3.x)), Mathf.Max(Mathf.Max(q0.y, q1.y), Mathf.Max(q2.y, q3.y)));
                if (FaaRotorcraftCueMath.Overlaps(box, keepOuts) || (inspectionOcclusionActive && box.Overlaps(inspectionOcclusion)) ||
                    (classic && box.Overlaps(windowPx))) continue;
                Fill(b0 * radius, b1 * radius, t1 * radius, t0 * radius, fill);
            }
            return true;
        }

        private void Ring(Vector2 centre, float radiusNM, float deltaHeightMeters, float from, float to, Color tint)
        {
            int segments = Mathf.Max(4, Mathf.RoundToInt(CellSegments * (to - from) / (2f * Mathf.PI)));
            Vector3 previous = default;
            Vector2 pp = default;
            bool previousOk = false;
            for (int k = 0; k <= segments; k++)
            {
                float a = from + (to - from) * k / segments;
                Vector3 next = PointDirection(centre + new Vector2(Mathf.Sin(a), Mathf.Cos(a)) * radiusNM, deltaHeightMeters);
                bool nextOk = ToPixel(next, out Vector2 np);
                if (previousOk && nextOk) Segment(previous, next, pp, np, tint, cellStroke, cellCuts);
                previous = next; pp = np; previousOk = nextOk;
            }
        }

        /// <summary>No cloud base known: the cell's bearing and angular width only (two short vertical marks about the horizon).</summary>
        private bool DrawBearingMarks(in FrameCell cell, Color outline)
        {
            float rangeNM = cell.RangeNM, rc = cell.RadiusNM;
            if (rangeNM <= rc * 1.05f) return false;
            float half = Mathf.Asin(Mathf.Clamp(rc / rangeNM, 0f, 1f)) * Mathf.Rad2Deg;
            bool any = false;
            for (int side = -1; side <= 1; side += 2)
            {
                Vector3 lo = EarthVector(FaaRotorcraftCueMath.EarthRay(-.6f, cell.Bearing + side * half));
                Vector3 hi = EarthVector(FaaRotorcraftCueMath.EarthRay(.6f, cell.Bearing + side * half));
                if (ToPixel(lo, out Vector2 pl) && ToPixel(hi, out Vector2 ph)) { Segment(lo, hi, pl, ph, outline, cellStroke, cellCuts); any = true; }
            }
            return any;
        }

        // ---- Annunciations ---------------------------------------------------------------------------

        /// <summary>
        /// Weather caution, flag and legend share fixed candidate slots in the HUD's free bands (under the heading scale, then beside
        /// the side columns), each clear of protected areas and of each other.
        /// </summary>
        private bool Annunciate(int slot, string text, Color color, bool boxed, float arcmin = PrimaryArcmin)
        {
            for (int i = 0; i < AnnunciationCandidates.Length; i++)
            {
                Vector2 v = AnnunciationCandidates[i];
                Vector2 pixel = new Vector2(hudPixels.x + v.x * hudPixels.width, hudPixels.y + v.y * hudPixels.height);
                if (!FromPixel(pixel, out Vector3 direction)) continue;
                if (!LabelBox(text, direction * radius, Zone.KeepOut, arcmin, out Rect box)) continue;
                if (boxed)
                {
                    Rect frame = Rect.MinMaxRect(box.xMin - .25f * box.height, box.yMin - .1f * box.height, box.xMax + .25f * box.height, box.yMax + .1f * box.height);
                    if (FaaRotorcraftCueMath.Overlaps(frame, keepOuts)) continue;
                    BoxOutline(frame, color);
                    box = frame;
                }
                CommitLabel(slot, text, direction * radius, color, box, arcmin);
                return true;
            }
            return false;
        }

        private void BoxOutline(Rect r, Color color)
        {
            if (!FromPixel(new Vector2(r.xMin, r.yMin), out Vector3 a) || !FromPixel(new Vector2(r.xMax, r.yMin), out Vector3 b) ||
                !FromPixel(new Vector2(r.xMax, r.yMax), out Vector3 c) || !FromPixel(new Vector2(r.xMin, r.yMax), out Vector3 d)) return;
            EmitQuad(a * radius, b * radius, color, color, boxStroke, true); EmitQuad(b * radius, c * radius, color, color, boxStroke, true);
            EmitQuad(c * radius, d * radius, color, color, boxStroke, true); EmitQuad(d * radius, a * radius, color, color, boxStroke, true);
        }

        // ---- Projection and primitives -------------------------------------------------------------------

        private bool ToPixel(Vector3 direction, out Vector2 pixel)
        {
            pixel = default;
            if (direction == Vector3.zero || !FaaRotorcraftCueMath.TryProjectLocal(projection, inverseViewRotation * direction, out Vector2 viewport)) return false;
            pixel = new Vector2(pixels.x + viewport.x * pixels.width, pixels.y + viewport.y * pixels.height);
            return true;
        }

        private bool FromPixel(Vector2 pixel, out Vector3 direction)
        {
            direction = Vector3.forward;
            if (pixels.width <= 0f || pixels.height <= 0f) return false;
            var viewport = new Vector2((pixel.x - pixels.x) / pixels.width, (pixel.y - pixels.y) / pixels.height);
            if (!FaaRotorcraftCueMath.TryUnprojectLocal(projection, viewport, out Vector3 local)) return false;
            direction = (viewRotation * local).normalized;
            return FaaRotorcraftCueMath.Finite(direction);
        }

        private static Rect Expanded(Rect r, float fraction) =>
            Rect.MinMaxRect(r.xMin - r.width * fraction, r.yMin - r.height * fraction, r.xMax + r.width * fraction, r.yMax + r.height * fraction);

        private static float Param(Vector2 p, Vector2 a, Vector2 ab, float ab2) => Vector2.Dot(p - a, ab) / ab2;

        /// <summary>Chord a-b on the angular shell, split around <paramref name="cuts"/> and the inspected panel; pieces unprojected exactly.</summary>
        private void Segment(Vector3 a, Vector3 b, Vector2 pa, Vector2 pb, Color tint, float width, List<Rect> cuts)
        {
            Vector2 d = pb - pa;
            float d2 = d.sqrMagnitude;
            if (!(d2 > 1e-4f) || !FaaRotorcraftCueMath.Finite(d2)) return;
            int count = 1;
            pieceStart[0] = 0f; pieceEnd[0] = 1f;
            for (int i = 0; cuts != null && i < cuts.Count && count > 0; i++) count = Cut(cuts[i], pa, pb, d, d2, count);
            if (inspectionOcclusionActive && !nativeXr && count > 0)
            {
                float m = Mathf.Max(1f, haloPixels) + 2f;
                count = Cut(Rect.MinMaxRect(inspectionOcclusion.xMin - m, inspectionOcclusion.yMin - m, inspectionOcclusion.xMax + m, inspectionOcclusion.yMax + m), pa, pb, d, d2, count);
            }
            float crumb = 1.5f / Mathf.Sqrt(d2);
            for (int i = 0; i < count; i++)
            {
                float s = pieceStart[i], e = pieceEnd[i];
                if (e - s < crumb) continue;
                Vector3 da = a, db = b;
                if (s > 1e-4f && !FromPixel(pa + d * s, out da)) continue;
                if (e < 1f - 1e-4f && !FromPixel(pa + d * e, out db)) continue;
                EmitQuad(da * radius, db * radius, tint, tint, width, true);
            }
        }

        private int Cut(Rect rect, Vector2 pa, Vector2 pb, Vector2 d, float d2, int count)
        {
            Vector2 ca = pa, cb = pb;
            if (!FaaHudKeepOut.ClipSegment(rect, ref ca, ref cb)) return count;
            return FaaRotorcraftCueMath.SubtractInterval(pieceStart, pieceEnd, count, Param(ca, pa, d, d2), Param(cb, pa, d, d2));
        }

        private void EmitQuad(Vector3 a, Vector3 b, Color ta, Color tb, float widthDegrees, bool halo)
        {
            if (!FaaRotorcraftCueMath.Finite(a) || !FaaRotorcraftCueMath.Finite(b)) return;
            Vector3 segment = b - a;
            if (segment.sqrMagnitude < .000001f) return;
            Vector3 side = Vector3.Cross(segment, (a + b) * .5f);
            if (side.sqrMagnitude < 1e-12f) return;
            side.Normalize();
            ta.a *= intensity; tb.a *= intensity;
            if (ta.a <= .002f && tb.a <= .002f) return;
            float near = view.nearClipPlane, da = Mathf.Max(near, a.magnitude), db = Mathf.Max(near, b.magnitude);
            if (halo && haloDegrees > 0f)
            {
                float k = Mathf.Tan((widthDegrees * .5f + haloDegrees) * Mathf.Deg2Rad);
                Emit(a, b, side * (da * k), side * (db * k), new Color(0f, 0f, 0f, ta.a * HaloAlpha), new Color(0f, 0f, 0f, tb.a * HaloAlpha), haloTriangles);
            }
            float w = Mathf.Tan(widthDegrees * .5f * Mathf.Deg2Rad);
            Emit(a, b, side * (da * w), side * (db * w), ta, tb, triangles);
        }

        private void Emit(Vector3 a, Vector3 b, Vector3 na, Vector3 nb, Color ca, Color cb, List<int> target)
        {
            int start = vertices.Count;
            vertices.Add(a - na); vertices.Add(a + na); vertices.Add(b + nb); vertices.Add(b - nb);
            colors.Add(ca); colors.Add(ca); colors.Add(cb); colors.Add(cb);
            target.Add(start); target.Add(start + 1); target.Add(start + 2);
            target.Add(start); target.Add(start + 2); target.Add(start + 3);
        }

        private void Fill(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Color tint)
        {
            tint.a *= intensity;
            if (tint.a <= .002f) return;
            int start = vertices.Count;
            vertices.Add(a); vertices.Add(b); vertices.Add(c); vertices.Add(d);
            colors.Add(tint); colors.Add(tint); colors.Add(tint); colors.Add(tint);
            fillTriangles.Add(start); fillTriangles.Add(start + 1); fillTriangles.Add(start + 2);
            fillTriangles.Add(start); fillTriangles.Add(start + 2); fillTriangles.Add(start + 3);
        }

        // ---- Labels ----------------------------------------------------------------------------------

        /// <summary>Places a label only when it is fully on screen, clear of protected areas, the attitude window and other labels.</summary>
        private bool Label(int slot, string text, Vector3 relative, Color color, Zone zone, float arcmin)
        {
            if (slot < 0 || slot >= SlotCount || !LabelBox(text, relative, zone, arcmin, out Rect box)) return false;
            CommitLabel(slot, text, relative, color, box, arcmin);
            return true;
        }

        private bool LabelBox(string text, Vector3 relative, Zone zone, float arcmin, out Rect box)
        {
            box = default;
            if (string.IsNullOrEmpty(text) || worldLabelRoot == null || !ToPixel(relative, out Vector2 p) || relative.magnitude <= view.nearClipPlane) return false;
            float cap = arcmin >= PrimaryArcmin ? primaryCapDegrees : secondaryCapDegrees;
            float em = focal.y * Mathf.Tan(cap * Mathf.Deg2Rad) / CapEm, w = (text.Length * GlyphAdvanceEm + .3f) * em, h = em * 1.15f;
            box = new Rect(p.x - w * .5f, p.y - h * .5f, w, h);
            if (!pixels.Overlaps(box) || box.xMin < pixels.xMin || box.xMax > pixels.xMax || box.yMin < pixels.yMin || box.yMax > pixels.yMax) return false;
            if (inspectionOcclusionActive && !nativeXr)
            {
                float margin = Mathf.Max(1f, haloPixels);
                Rect cut = Rect.MinMaxRect(inspectionOcclusion.xMin - margin, inspectionOcclusion.yMin - margin,
                    inspectionOcclusion.xMax + margin, inspectionOcclusion.yMax + margin);
                if (cut.Overlaps(box)) return false;
            }
            if (zone == Zone.KeepOut && (FaaRotorcraftCueMath.Overlaps(box, keepOuts) || box.Overlaps(windowPx))) return false;
            // Labels keep a gap of about half a glyph between them, so two never read as one ("SIM 33 NMSIM 23 NM").
            Rect spaced = Rect.MinMaxRect(box.xMin - .5f * em, box.yMin - .1f * em, box.xMax + .5f * em, box.yMax + .1f * em);
            for (int i = 0; i < placed.Count; i++) if (placed[i].Overlaps(spaced)) return false;
            return true;
        }

        private void CommitLabel(int slot, string text, Vector3 relative, Color color, Rect box, float arcmin)
        {
            if (slot < 0 || slot >= SlotCount) return;
            placed.Add(box);
            var label = Slot(slot);
            slotUsed[slot] = true;
            if (!slotActive[slot]) { label.gameObject.SetActive(true); slotActive[slot] = true; }
            if (!ReferenceEquals(slotText[slot], text)) { label.text = text; slotText[slot] = text; }
            Color c = FaaHudStyle.WithAlpha(color, Mathf.Max(FaaHudStyle.MinQuietAlpha, color.a) * intensity);
            if (c != slotColor[slot]) { label.color = c; slotColor[slot] = c; }
            label.rectTransform.localPosition = relative;
            label.rectTransform.rotation = viewRotation;
            float cap = arcmin >= PrimaryArcmin ? primaryCapDegrees : secondaryCapDegrees;
            float lineDegrees = Mathf.Min(30f, cap / Mathf.Max(.3f, capToLine));
            label.rectTransform.localScale = Vector3.one * (relative.magnitude * Mathf.Tan(lineDegrees * Mathf.Deg2Rad) / worldTextLineHeight);
        }

        private TextMeshPro Slot(int slot)
        {
            var existing = slots[slot];
            if (existing != null) return existing;
            var go = new GameObject("FAA Weather Label " + slot, typeof(RectTransform));
            go.layer = FAA.Headset.XR3MixedRealityPresentation.HudLayer;
            go.transform.SetParent(worldLabelRoot, false);
            var text = go.AddComponent<TextMeshPro>();
            text.font = TMP_Settings.defaultFontAsset;
            if (labelMaterial != null) text.fontSharedMaterial = labelMaterial;
            text.fontSize = 16f; text.alignment = TextAlignmentOptions.Center;
            text.textWrappingMode = TextWrappingModes.NoWrap;
            text.richText = false;
            text.rectTransform.sizeDelta = new Vector2(600f, 24f);
            worldTextLineHeight = Mathf.Max(.01f, text.GetPreferredValues("0").y);
            var renderer = go.GetComponent<MeshRenderer>();
            renderer.sortingOrder = 5031;
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.enabled = meshRenderer != null && meshRenderer.enabled;
            labelRenderers.Add(renderer);
            slots[slot] = text; slotActive[slot] = true; slotText[slot] = null; slotColor[slot] = new Color(0f, 0f, 0f, -1f);
            return text;
        }
    }
}
