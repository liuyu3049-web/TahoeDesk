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
    public void ParseNominatimJson_ResolvesChineseCountyAccuratelyAndDeduplicates()
    {
        const string nominatimJson = """
        [
          {
            "name": "太和县",
            "display_name": "太和县, 阜阳市, 安徽省, 236600, 中国",
            "lat": "33.3345163",
            "lon": "115.6446639",
            "address": { "county": "太和县", "city": "阜阳市", "state": "安徽省", "country": "中国" }
          },
          {
            "name": "太和县",
            "display_name": "太和县, 阜阳市, 安徽省, 236600, 中国",
            "lat": "33.1673007",
            "lon": "115.6180556",
            "address": { "county": "太和县", "city": "阜阳市", "state": "安徽省", "country": "中国" }
          },
          {
            "name": "泰和县",
            "display_name": "泰和县, 吉安市, 江西省, 中国",
            "lat": "26.7912",
            "lon": "114.9015",
            "address": { "county": "泰和县", "city": "吉安市", "state": "江西省", "country": "中国" }
          }
        ]
        """;

        var list = WeatherLocationService.ParseNominatimJson(nominatimJson);
        Assert.Equal(2, list.Count);
        Assert.Equal("太和县", list[0].DisplayName);
        Assert.Equal("安徽省 阜阳市", list[0].Region);
        Assert.Equal("太和县 · 安徽省 阜阳市", list[0].FullLabel);
        Assert.Equal("泰和县", list[1].DisplayName);
        Assert.Equal("江西省 吉安市", list[1].Region);
    }

    [Fact]
    public void SearchOfflineChinaRegions_ResolvesTaiheCountyAndAmbiguousDistrictsOffline()
    {
        // Exact county match -> single accurate Anhui Fuyang Taihe County (0 network calls!)
        var taiheCounty = WeatherLocationService.SearchOfflineChinaRegions("太和县");
        Assert.Single(taiheCounty);
        Assert.Equal("太和县", taiheCounty[0].DisplayName);
        Assert.Equal("安徽省 阜阳市", taiheCounty[0].Region);
        Assert.InRange(taiheCounty[0].Latitude, 33.0, 33.4);
        Assert.InRange(taiheCounty[0].Longitude, 115.4, 115.8);

        // Short stem "太和" -> returns both Anhui 太和县 and Liaoning 太和区 so user can pick!
        var taiheStem = WeatherLocationService.SearchOfflineChinaRegions("太和");
        Assert.True(taiheStem.Count >= 2);
        Assert.Contains(taiheStem, c => c.DisplayName == "太和县" && c.Region == "安徽省 阜阳市");
        Assert.Contains(taiheStem, c => c.DisplayName == "太和区" && c.Region == "辽宁省 锦州市");

        // Prefecture city stem "阜阳" -> returns Anhui Fuyang City (NOT Jiangsu Yancheng!)
        var fuyang = WeatherLocationService.SearchOfflineChinaRegions("阜阳");
        Assert.NotEmpty(fuyang);
        Assert.Equal("阜阳市", fuyang[0].DisplayName);
        Assert.Equal("安徽省", fuyang[0].Region);

        // Composite province + county query "安徽太和" / "安徽 太和县"
        var composite1 = WeatherLocationService.SearchOfflineChinaRegions("安徽太和");
        Assert.Single(composite1);
        Assert.Equal("太和县", composite1[0].DisplayName);

        var composite2 = WeatherLocationService.SearchOfflineChinaRegions("安徽 太和县");
        Assert.Single(composite2);
        Assert.Equal("太和县", composite2[0].DisplayName);

        // Ambiguous district "朝阳区" -> returns both Beijing and Changchun candidates
        var chaoyang = WeatherLocationService.SearchOfflineChinaRegions("朝阳区");
        Assert.True(chaoyang.Count >= 2);
        Assert.Contains(chaoyang, c => c.Region == "北京市");
        Assert.Contains(chaoyang, c => c.Region == "吉林省 长春市");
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

    [Fact]
    public void WeatherForecastParser_ParsesCurrentHourlyAndDailyPayload()
    {
        const string payload = """
        {
          "current": {
            "time": "2026-12-10T09:00",
            "temperature_2m": 6.4,
            "apparent_temperature": 4.2,
            "relative_humidity_2m": 74,
            "weather_code": 2,
            "wind_speed_10m": 8.5,
            "wind_direction_10m": 135,
            "is_day": 1
          },
          "hourly": {
            "time": ["2026-12-10T08:00","2026-12-10T09:00","2026-12-10T10:00","2026-12-10T11:00","2026-12-10T12:00","2026-12-10T13:00"],
            "temperature_2m": [5.1, 6.4, 8.2, 10.0, 11.8, 12.6],
            "weather_code": [2, 2, 1, 0, 61, 3],
            "precipitation_probability": [5, 10, 15, 20, 45, 30]
          },
          "daily": {
            "time": ["2026-12-10","2026-12-11","2026-12-12"],
            "weather_code": [2, 61, 0],
            "temperature_2m_max": [13.2, 11.4, 15.0],
            "temperature_2m_min": [4.1, 5.2, 3.0],
            "sunset": ["2026-12-10T18:04","2026-12-11T18:04","2026-12-12T18:05"],
            "uv_index_max": [3.4, 2.1, 4.8]
          }
        }
        """;

        var snap = WeatherForecastParser.Parse("成都", payload);
        Assert.NotNull(snap);
        Assert.Equal("成都", snap!.CityName);
        Assert.Equal(6, snap.CurrentTempC);
        Assert.Equal(4, snap.ApparentTempC);
        Assert.Equal(4, snap.TodayMinC);
        Assert.Equal(13, snap.TodayMaxC);
        Assert.Equal(74, snap.HumidityPercent);
        Assert.Equal(10, snap.PrecipProbabilityPercent);
        Assert.Equal("东南风2级", snap.WindSummary);
        Assert.Equal("18:04", snap.SunsetTime);
        Assert.Equal("多云", snap.ConditionText);
        Assert.Equal(WeatherConditionKind.PartlyCloudyDay, snap.ConditionKind);
        Assert.Equal(5, snap.Hourly.Count);
        Assert.Equal("现在", snap.Hourly[0].HourLabel);
        Assert.Equal("10时", snap.Hourly[1].HourLabel);
        Assert.Equal(3, snap.Daily.Count);
        Assert.Equal("今天", snap.Daily[0].DayLabel);
        Assert.Equal("明天", snap.Daily[1].DayLabel);
    }

    [Fact]
    public void WeatherForecastParser_UsesCmaGrapesDualModelInChinaAndBlendsUvAndPrecip()
    {
        Assert.Contains("models=cma_grapes_global,best_match", WeatherForecastParser.BuildOpenMeteoUrl(33.17, 115.62));
        Assert.DoesNotContain("cma_grapes_global", WeatherForecastParser.BuildOpenMeteoUrl(51.5074, -0.1278));

        const string dualPayload = """
        {
          "current": {
            "time": "2026-12-10T12:00",
            "temperature_2m": 6.0,
            "apparent_temperature": 1.9,
            "relative_humidity_2m": 46,
            "weather_code": 0,
            "wind_speed_10m": 9.7,
            "wind_direction_10m": 228,
            "is_day": 1
          },
          "hourly": {
            "time": ["2026-12-10T12:00","2026-12-10T13:00"],
            "temperature_2m_cma_grapes_global": [6.0, 7.1],
            "temperature_2m_best_match": [6.6, 7.6],
            "weather_code_cma_grapes_global": [0, 1],
            "precipitation_probability_cma_grapes_global": [null, null],
            "precipitation_probability_best_match": [15, 25]
          },
          "daily": {
            "time": ["2026-12-10","2026-12-11"],
            "weather_code_cma_grapes_global": [1, 3],
            "temperature_2m_max_cma_grapes_global": [7.6, 7.4],
            "temperature_2m_min_cma_grapes_global": [-0.4, 0.8],
            "temperature_2m_min_best_match": [-3.5, -0.9],
            "sunset_cma_grapes_global": ["2026-12-10T17:10","2026-12-11T17:10"],
            "uv_index_max_cma_grapes_global": [null, null],
            "uv_index_max_best_match": [3.4, 2.7]
          }
        }
        """;

        var snap = WeatherForecastParser.Parse("太和县", dualPayload);
        Assert.NotNull(snap);
        Assert.Equal(6, snap!.CurrentTempC);
        Assert.Equal(0, snap.TodayMinC);   // -0.4 rounds to 0 (CMA GRAPES, not -3.5 best_match!)
        Assert.Equal(8, snap.TodayMaxC);   // 7.6 rounds to 8
        Assert.Equal(15, snap.PrecipProbabilityPercent); // Blended from best_match because CMA was null!
        Assert.Equal(3.4, snap.UvIndexMax);              // Blended from best_match because CMA was null!
        Assert.Equal("17:10", snap.SunsetTime);
    }
}
