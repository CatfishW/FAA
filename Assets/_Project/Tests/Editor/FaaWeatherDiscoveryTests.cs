using System;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
namespace FAA.Customization.Tests
{
    /// <summary>
    /// X-Plane 12 weather subscriptions. The pre-12 names left the weather snapshot with two values, so the weather panel never
    /// drew from X-Plane; the 3-D cloud layers also need every base and top.
    /// </summary>
    public sealed class FaaWeatherDiscoveryTests
    {
        private static string[] Subscriptions()=>(string[])Type.GetType("FAA.XPlaneIntegration.Runtime.XPlaneDiscoveryData, Assembly-CSharp",true)
            .GetField("Subscriptions",BindingFlags.Public|BindingFlags.Static).GetValue(null);

        [Test]
        public void DiscoverySubscribesToTheXPlane12WeatherDatarefsTheBridgeReads()
        {
            var subscriptions=Subscriptions();
            foreach(string name in new[]{"sim/weather/aircraft/wind_now_speed_msc","sim/weather/aircraft/wind_now_direction_degt",
                "sim/weather/barometer_sealevel_inhg","sim/weather/aircraft/temperature_ambient_deg_c","sim/weather/region/rain_percent",
                "sim/weather/region/cloud_coverage_percent[0]","sim/weather/region/turbulence[0]","sim/weather/region/turbulence[12]"})
                Assert.That(subscriptions,Does.Contain(name),name);
            foreach(string name in new[]{"sim/weather/aircraft/wind_speed_kt","sim/weather/aircraft/wind_direction_deg",
                "sim/weather/aircraft/barometer_sealevel_inhg","sim/weather/aircraft/ambient_temperature_c"})
                Assert.That(subscriptions,Does.Not.Contain(name),name);
            Assert.That(subscriptions.Count(s=>s.StartsWith("sim/weather/",StringComparison.Ordinal)),Is.GreaterThanOrEqualTo(3));
        }

        [Test]
        public void DiscoverySubscribesToEveryCloudLayerBaseTopAndCoverage()
        {
            var subscriptions=Subscriptions();
            for(int i=0;i<3;i++)
            {
                Assert.That(subscriptions,Does.Contain("sim/weather/region/cloud_base_msl_m["+i+"]"));
                Assert.That(subscriptions,Does.Contain("sim/weather/region/cloud_tops_msl_m["+i+"]"));
                Assert.That(subscriptions,Does.Contain("sim/weather/region/cloud_coverage_percent["+i+"]"));
            }
            Assert.That(subscriptions.Distinct().Count(),Is.EqualTo(subscriptions.Length));
        }
    }
}
