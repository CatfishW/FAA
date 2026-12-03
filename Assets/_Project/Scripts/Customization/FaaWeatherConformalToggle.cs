using System;
using UnityEngine;

namespace FAA.Customization
{
    /// <summary>
    /// The one switch for the conformal (3D) weather layer. Until the pilot sets it, it follows the weather radar panel's
    /// DISPLAY selector (panel ON = 3D weather on); once set from the radar's Scene settings or the Settings menu, the explicit
    /// choice holds for the session until "Follow radar display" is selected again. It is a local presentation choice only:
    /// it never changes the radar, its picture or the simulator.
    /// </summary>
    public static class FaaWeatherConformalToggle
    {
        private static bool? explicitState;

        /// <summary>Raised with the effective state whenever the switch is set or returned to following the radar display.</summary>
        public static event Action<bool> Changed;

        /// <summary>True once the pilot has chosen ON or OFF explicitly; false while the layer follows the radar panel.</summary>
        public static bool HasExplicitState => explicitState.HasValue;

        /// <summary>The effective state for a given radar-panel DISPLAY state (pure; used by the layer, the menus and the tests).</summary>
        public static bool Resolve(bool radarDisplayOn) => explicitState ?? radarDisplayOn;

        /// <summary>The radar panel's DISPLAY selector, or false when no weather radar panel exists.</summary>
        public static bool RadarDisplayOn
        {
            get
            {
                var panel = FaaRadarPresentation.ActiveWeather;
                return panel != null && panel.IsDisplayOn;
            }
        }

        /// <summary>Effective state now.</summary>
        public static bool IsOn => Resolve(RadarDisplayOn);

        public static void Set(bool on)
        {
            if (explicitState.HasValue && explicitState.Value == on) return;
            explicitState = on;
            Changed?.Invoke(on);
        }

        public static void Toggle() => Set(!IsOn);

        /// <summary>Drops the explicit choice: the layer follows the radar panel's DISPLAY selector again.</summary>
        public static void FollowRadarDisplay()
        {
            if (!explicitState.HasValue) return;
            explicitState = null;
            Changed?.Invoke(IsOn);
        }

        /// <summary>Short state wording for menus: "ON", "OFF", with "(RADAR)" while it follows the panel.</summary>
        public static string StateText(bool radarDisplayOn) =>
            (Resolve(radarDisplayOn) ? "ON" : "OFF") + (HasExplicitState ? string.Empty : " (RADAR)");

        // Enter Play Mode without a domain reload must not carry the previous session's choice.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        internal static void ResetForNewSession()
        {
            explicitState = null;
            Changed = null;
        }
    }
}
