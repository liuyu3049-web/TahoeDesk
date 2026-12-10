using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TahoeDesk.Core.Diagnostics;

public sealed record WeatherLocationCandidate(string DisplayName, double Latitude, double Longitude, string? Region = null);

/// <summary>
/// Resolves user-entered city names (Chinese or English) to geographic coordinates for Open-Meteo weather queries.
/// Includes an instant offline table of major cities plus Open-Meteo's free zero-key geocoding API for any town/district.
/// </summary>
public static class WeatherLocationService
{
    private static readonly Dictionary<string, WeatherLocationCandidate> BuiltInCities = new(StringComparer.OrdinalIgnoreCase)
    {
        ["北京"] = new("北京", 39.9042, 116.4074, "中国"),
        ["beijing"] = new("北京", 39.9042, 116.4074, "中国"),
        ["上海"] = new("上海", 31.2304, 121.4737, "中国"),
        ["shanghai"] = new("上海", 31.2304, 121.4737, "中国"),
        ["广州"] = new("广州", 23.1291, 113.2644, "广东"),
        ["guangzhou"] = new("广州", 23.1291, 113.2644, "广东"),
        ["深圳"] = new("深圳", 22.5431, 114.0579, "广东"),
        ["shenzhen"] = new("深圳", 22.5431, 114.0579, "广东"),
        ["杭州"] = new("杭州", 30.2741, 120.1551, "浙江"),
        ["hangzhou"] = new("杭州", 30.2741, 120.1551, "浙江"),
        ["成都"] = new("成都", 30.5728, 104.0668, "四川"),
        ["chengdu"] = new("成都", 30.5728, 104.0668, "四川"),
        ["重庆"] = new("重庆", 29.5630, 106.5516, "中国"),
        ["chongqing"] = new("重庆", 29.5630, 106.5516, "中国"),
        ["武汉"] = new("武汉", 30.5928, 114.3055, "湖北"),
        ["wuhan"] = new("武汉", 30.5928, 114.3055, "湖北"),
        ["南京"] = new("南京", 32.0603, 118.7969, "江苏"),
        ["nanjing"] = new("南京", 32.0603, 118.7969, "江苏"),
        ["西安"] = new("西安", 34.3416, 108.9398, "陕西"),
        ["xian"] = new("西安", 34.3416, 108.9398, "陕西"),
        ["苏州"] = new("苏州", 31.2989, 120.5853, "江苏"),
        ["suzhou"] = new("苏州", 31.2989, 120.5853, "江苏"),
        ["天津"] = new("天津", 39.3434, 117.3616, "中国"),
        ["长沙"] = new("长沙", 28.2282, 112.9388, "湖南"),
        ["郑州"] = new("郑州", 34.7466, 113.6253, "河南"),
        ["青岛"] = new("青岛", 36.0671, 120.3826, "山东"),
        ["厦门"] = new("厦门", 24.4798, 118.0894, "福建"),
        ["大连"] = new("大连", 38.9140, 121.6147, "辽宁"),
        ["宁波"] = new("宁波", 29.8683, 121.5440, "浙江"),
        ["合肥"] = new("合肥", 31.8206, 117.2272, "安徽"),
        ["福州"] = new("福州", 26.0745, 119.2965, "福建"),
        ["济南"] = new("济南", 36.6512, 117.1201, "山东"),
        ["沈阳"] = new("沈阳", 41.8057, 123.4315, "辽宁"),
        ["哈尔滨"] = new("哈尔滨", 45.8038, 126.5350, "黑龙江"),
        ["长春"] = new("长春", 43.8171, 125.3235, "吉林"),
        ["昆明"] = new("昆明", 24.8801, 102.8329, "云南"),
        ["贵阳"] = new("贵阳", 26.6470, 106.6302, "贵州"),
        ["南宁"] = new("南宁", 22.8170, 108.3665, "广西"),
        ["海口"] = new("海口", 20.0440, 110.1999, "海南"),
        ["三亚"] = new("三亚", 18.2528, 109.5119, "海南"),
        ["石家庄"] = new("石家庄", 38.0428, 114.5149, "河北"),
        ["太原"] = new("太原", 37.8706, 112.5489, "山西"),
        ["南昌"] = new("南昌", 28.6820, 115.8579, "江西"),
        ["兰州"] = new("兰州", 36.0611, 103.8343, "甘肃"),
        ["乌鲁木齐"] = new("乌鲁木齐", 43.8256, 87.6168, "新疆"),
        ["拉萨"] = new("拉萨", 29.6500, 91.1000, "西藏"),
        ["香港"] = new("香港", 22.3193, 114.1694, "中国"),
        ["澳门"] = new("澳门", 22.1987, 113.5439, "中国"),
        ["台北"] = new("台北", 25.0330, 121.5654, "台湾"),
        ["东京"] = new("东京", 35.6762, 139.6503, "日本"),
        ["tokyo"] = new("东京", 35.6762, 139.6503, "日本"),
        ["新加坡"] = new("新加坡", 1.3521, 103.8198, "新加坡"),
        ["singapore"] = new("新加坡", 1.3521, 103.8198, "新加坡"),
        ["首尔"] = new("首尔", 37.5665, 126.9780, "韩国"),
        ["seoul"] = new("首尔", 37.5665, 126.9780, "韩国"),
        ["伦敦"] = new("伦敦", 51.5074, -0.1278, "英国"),
        ["london"] = new("伦敦", 51.5074, -0.1278, "英国"),
        ["纽约"] = new("纽约", 40.7128, -74.0060, "美国"),
        ["new york"] = new("纽约", 40.7128, -74.0060, "美国"),
        ["旧金山"] = new("旧金山", 37.7749, -122.4194, "美国"),
        ["洛杉矶"] = new("洛杉矶", 34.0522, -118.2437, "美国"),
        ["悉尼"] = new("悉尼", -33.8688, 151.2093, "澳大利亚"),
        ["巴黎"] = new("巴黎", 48.8566, 2.3522, "法国")
    };

    public static bool TryResolveBuiltIn(string? query, out WeatherLocationCandidate? match)
    {
        match = null;
        if (string.IsNullOrWhiteSpace(query)) return false;

        string normalized = NormalizeCityQuery(query);
        if (BuiltInCities.TryGetValue(normalized, out var direct))
        {
            match = direct;
            return true;
        }

        if (normalized.EndsWith("市", StringComparison.Ordinal) && normalized.Length >= 3)
        {
            string trimmed = normalized[..^1];
            if (BuiltInCities.TryGetValue(trimmed, out var stripped))
            {
                match = stripped;
                return true;
            }
        }

        return false;
    }

    public static string NormalizeCityQuery(string query) => query.Trim();

    public static IReadOnlyList<WeatherLocationCandidate> ParseOpenMeteoGeocodingJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var list = new List<WeatherLocationCandidate>();
            foreach (var item in results.EnumerateArray())
            {
                if (!item.TryGetProperty("name", out var nameEl)
                    || !item.TryGetProperty("latitude", out var latEl)
                    || !item.TryGetProperty("longitude", out var lonEl))
                {
                    continue;
                }

                string name = nameEl.GetString()?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(name)) continue;

                string? admin1 = item.TryGetProperty("admin1", out var a1) ? a1.GetString()?.Trim() : null;
                string? country = item.TryGetProperty("country", out var co) ? co.GetString()?.Trim() : null;
                string? region = !string.IsNullOrWhiteSpace(admin1) && !string.Equals(admin1, name, StringComparison.OrdinalIgnoreCase)
                    ? admin1
                    : country;

                list.Add(new WeatherLocationCandidate(name, latEl.GetDouble(), lonEl.GetDouble(), region));
            }
            return list;
        }
        catch
        {
            return [];
        }
    }

    public static async Task<WeatherLocationCandidate?> ResolveCityAsync(HttpClient http, string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;

        if (TryResolveBuiltIn(query, out var builtIn) && builtIn is not null)
        {
            return builtIn;
        }

        string normalized = NormalizeCityQuery(query);
        string url = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(normalized)}&count=5&language=zh&format=json";
        string json = await http.GetStringAsync(url, ct).ConfigureAwait(false);
        var results = ParseOpenMeteoGeocodingJson(json);
        if (results.Count > 0) return results[0];

        // Retry without trailing "市"/"区"/"县" if Chinese suffix missed
        if (normalized.Length >= 3 && (normalized.EndsWith("市", StringComparison.Ordinal)
            || normalized.EndsWith("区", StringComparison.Ordinal)
            || normalized.EndsWith("县", StringComparison.Ordinal)))
        {
            string stripped = normalized[..^1];
            string retryUrl = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(stripped)}&count=5&language=zh&format=json";
            string retryJson = await http.GetStringAsync(retryUrl, ct).ConfigureAwait(false);
            var retryResults = ParseOpenMeteoGeocodingJson(retryJson);
            if (retryResults.Count > 0) return retryResults[0];
        }

        return null;
    }
}
