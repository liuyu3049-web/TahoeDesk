using TahoeDesk.Core.Config;
using TahoeDesk.Core.Diagnostics;
using Xunit;

namespace TahoeDesk.Core.Tests.Diagnostics;

public sealed class WeatherLocationServiceTests
{
    [Theory]
    [InlineData("上海", "上海", 31.2304, 121.4737)]
    [InlineData("上海市", "上海", 31.2304, 121.4737)]
    [InlineData("Chengdu", "成都", 30.5728, 104.0668)]
    [InlineData("  杭州  ", "杭州", 30.2741, 120.1551)]
    public void TryResolveBuiltIn_MatchesChineseEnglishAndCitySuffix(
        string query, string expectedName, double expectedLat, double expectedLon)
    {
        Assert.True(WeatherLocationService.TryResolveBuiltIn(query, out var match));
        Assert.NotNull(match);
        Assert.Equal(expectedName, match!.DisplayName);
        Assert.Equal(expectedLat, match.Latitude, precision: 3);
        Assert.Equal(expectedLon, match.Longitude, precision: 3);
    }

    [Fact]
    public void TryResolveBuiltIn_ReturnsFalseForUnknownOrEmptyQuery()
    {
        Assert.False(WeatherLocationService.TryResolveBuiltIn("", out _));
        Assert.False(WeatherLocationService.TryResolveBuiltIn("   ", out _));
        Assert.False(WeatherLocationService.TryResolveBuiltIn("AtlantisUnknownCity", out _));
    }

    [Fact]
    public void ParseOpenMeteoGeocodingJson_ParsesValidResultsAndIgnoresMalformed()
    {
        const string sampleJson = """
        {
          "results": [
            { "name": "昆山", "latitude": 31.3856, "longitude": 120.9807, "admin1": "江苏省", "country": "中国" },
            { "name": "大理", "latitude": 25.6065, "longitude": 100.2676, "country": "中国" }
          ]
        }
        """;

        var parsed = WeatherLocationService.ParseOpenMeteoGeocodingJson(sampleJson);
        Assert.Equal(2, parsed.Count);
        Assert.Equal("昆山", parsed[0].DisplayName);
        Assert.Equal("江苏省", parsed[0].Region);
        Assert.Equal(31.3856, parsed[0].Latitude, precision: 4);
        Assert.Equal("大理", parsed[1].DisplayName);
        Assert.Equal("中国", parsed[1].Region);

        Assert.Empty(WeatherLocationService.ParseOpenMeteoGeocodingJson("{}"));
        Assert.Empty(WeatherLocationService.ParseOpenMeteoGeocodingJson("not-json"));
    }

    [Fact]
    public void GlassSettings_PreservesCustomWeatherLocationFields()
    {
        var s = GlassSettings.Default with
        {
            WidgetWeatherEnabled = true,
            WidgetWeatherCity = "成都",
            WidgetWeatherLatitude = 30.5728,
            WidgetWeatherLongitude = 104.0668
        };

        Assert.True(s.WidgetWeatherEnabled);
        Assert.Equal("成都", s.WidgetWeatherCity);
        Assert.Equal(30.5728, s.WidgetWeatherLatitude);
        Assert.Equal(104.0668, s.WidgetWeatherLongitude);
    }
}
