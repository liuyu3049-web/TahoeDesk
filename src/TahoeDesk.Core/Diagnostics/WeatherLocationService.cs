using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TahoeDesk.Core.Diagnostics;

public sealed record WeatherLocationCandidate(string DisplayName, double Latitude, double Longitude, string? Region = null)
{
    public string FullLabel => string.IsNullOrWhiteSpace(Region)
        ? DisplayName
        : $"{DisplayName} · {Region}";
}

/// <summary>
/// Resolves user-entered city/county/district names (Chinese or English) to accurate geographic coordinates.
/// Priority:
/// 1) Instant built-in table for unambiguous major cities (0ms).
/// 2) OpenStreetMap Nominatim (accurate coverage of all Chinese counties/districts like "太和县 · 安徽省 阜阳市").
/// 3) Open-Meteo Geocoding API fallback (returns full province/city candidates so ambiguous names are never guessed blindly).
/// </summary>
public static class WeatherLocationService
{
    private const string NominatimUserAgent = "TahoeDesk/1.2.3 (https://github.com/liuyu3049-web/TahoeDesk)";

    private static readonly Dictionary<string, WeatherLocationCandidate> BuiltInCities = new(StringComparer.OrdinalIgnoreCase)
    {
        ["北京"] = new("北京", 39.9042, 116.4074, "中国"),
        ["beijing"] = new("北京", 39.9042, 116.4074, "中国"),
        ["上海"] = new("上海", 31.2304, 121.4737, "中国"),
        ["shanghai"] = new("上海", 31.2304, 121.4737, "中国"),
        ["广州"] = new("广州", 23.1291, 113.2644, "广东省"),
        ["guangzhou"] = new("广州", 23.1291, 113.2644, "广东省"),
        ["深圳"] = new("深圳", 22.5431, 114.0579, "广东省"),
        ["shenzhen"] = new("深圳", 22.5431, 114.0579, "广东省"),
        ["杭州"] = new("杭州", 30.2741, 120.1551, "浙江省"),
        ["hangzhou"] = new("杭州", 30.2741, 120.1551, "浙江省"),
        ["成都"] = new("成都", 30.5728, 104.0668, "四川省"),
        ["chengdu"] = new("成都", 30.5728, 104.0668, "四川省"),
        ["重庆"] = new("重庆", 29.5630, 106.5516, "中国"),
        ["chongqing"] = new("重庆", 29.5630, 106.5516, "中国"),
        ["武汉"] = new("武汉", 30.5928, 114.3055, "湖北省"),
        ["wuhan"] = new("武汉", 30.5928, 114.3055, "湖北省"),
        ["南京"] = new("南京", 32.0603, 118.7969, "江苏省"),
        ["nanjing"] = new("南京", 32.0603, 118.7969, "江苏省"),
        ["西安"] = new("西安", 34.3416, 108.9398, "陕西省"),
        ["xian"] = new("西安", 34.3416, 108.9398, "陕西省"),
        ["苏州"] = new("苏州", 31.2989, 120.5853, "江苏省"),
        ["suzhou"] = new("苏州", 31.2989, 120.5853, "江苏省"),
        ["天津"] = new("天津", 39.3434, 117.3616, "中国"),
        ["长沙"] = new("长沙", 28.2282, 112.9388, "湖南省"),
        ["郑州"] = new("郑州", 34.7466, 113.6253, "河南省"),
        ["青岛"] = new("青岛", 36.0671, 120.3826, "山东省"),
        ["厦门"] = new("厦门", 24.4798, 118.0894, "福建省"),
        ["大连"] = new("大连", 38.9140, 121.6147, "辽宁省"),
        ["宁波"] = new("宁波", 29.8683, 121.5440, "浙江省"),
        ["合肥"] = new("合肥", 31.8206, 117.2272, "安徽省"),
        ["福州"] = new("福州", 26.0745, 119.2965, "福建省"),
        ["济南"] = new("济南", 36.6512, 117.1201, "山东省"),
        ["沈阳"] = new("沈阳", 41.8057, 123.4315, "辽宁省"),
        ["哈尔滨"] = new("哈尔滨", 45.8038, 126.5350, "黑龙江省"),
        ["长春"] = new("长春", 43.8171, 125.3235, "吉林省"),
        ["昆明"] = new("昆明", 24.8801, 102.8329, "云南省"),
        ["贵阳"] = new("贵阳", 26.6470, 106.6302, "贵州省"),
        ["南宁"] = new("南宁", 22.8170, 108.3665, "广西"),
        ["海口"] = new("海口", 20.0440, 110.1999, "海南省"),
        ["三亚"] = new("三亚", 18.2528, 109.5119, "海南省"),
        ["石家庄"] = new("石家庄", 38.0428, 114.5149, "河北省"),
        ["太原"] = new("太原", 37.8706, 112.5489, "山西省"),
        ["南昌"] = new("南昌", 28.6820, 115.8579, "江西省"),
        ["兰州"] = new("兰州", 36.0611, 103.8343, "甘肃省"),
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

    public static IReadOnlyList<WeatherLocationCandidate> ParseNominatimJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];

            var raw = new List<WeatherLocationCandidate>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                string? latStr = item.TryGetProperty("lat", out var la) ? la.GetString() : null;
                string? lonStr = item.TryGetProperty("lon", out var lo) ? lo.GetString() : null;
                if (!double.TryParse(latStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double lat)
                    || !double.TryParse(lonStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double lon))
                {
                    continue;
                }

                string name = item.TryGetProperty("name", out var nEl) ? (nEl.GetString()?.Trim() ?? string.Empty) : string.Empty;
                string displayName = item.TryGetProperty("display_name", out var dEl) ? (dEl.GetString()?.Trim() ?? string.Empty) : string.Empty;
                if (string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(displayName))
                {
                    int comma = displayName.IndexOf(',');
                    name = comma > 0 ? displayName[..comma].Trim() : displayName;
                }
                if (string.IsNullOrEmpty(name)) continue;

                string? region = BuildNominatimRegion(item, name, displayName);
                raw.Add(new WeatherLocationCandidate(name, lat, lon, region));
            }

            return DeduplicateCandidates(raw, maxCount: 6);
        }
        catch
        {
            return [];
        }
    }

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

            var raw = new List<WeatherLocationCandidate>();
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
                string? admin2 = item.TryGetProperty("admin2", out var a2) ? a2.GetString()?.Trim() : null;
                string? country = item.TryGetProperty("country", out var co) ? co.GetString()?.Trim() : null;

                var parts = new List<string>(2);
                if (!string.IsNullOrWhiteSpace(admin1) && !string.Equals(admin1, name, StringComparison.OrdinalIgnoreCase))
                {
                    parts.Add(admin1);
                }
                if (!string.IsNullOrWhiteSpace(admin2)
                    && !string.Equals(admin2, name, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(admin2, admin1, StringComparison.OrdinalIgnoreCase))
                {
                    parts.Add(admin2);
                }
                if (parts.Count == 0 && !string.IsNullOrWhiteSpace(country))
                {
                    parts.Add(country);
                }

                string? region = parts.Count > 0 ? string.Join(" ", parts) : null;
                raw.Add(new WeatherLocationCandidate(name, latEl.GetDouble(), lonEl.GetDouble(), region));
            }
            return DeduplicateCandidates(raw, maxCount: 6);
        }
        catch
        {
            return [];
        }
    }

    /// <summary>
    /// Searches for matching cities/counties/districts and returns up to 6 deduplicated candidates with province/city context.
    /// </summary>
    public static async Task<IReadOnlyList<WeatherLocationCandidate>> SearchCitiesAsync(
        HttpClient http,
        string query,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];

        if (TryResolveBuiltIn(query, out var builtIn) && builtIn is not null)
        {
            return [builtIn];
        }

        string normalized = NormalizeCityQuery(query);

        // Tier 1: OpenStreetMap Nominatim (far better coverage of Chinese counties, districts, and towns!)
        try
        {
            string nomUrl = $"https://nominatim.openstreetmap.org/search?q={Uri.EscapeDataString(normalized)}&format=json&accept-language=zh-CN&addressdetails=1&limit=8";
            using var req = new HttpRequestMessage(HttpMethod.Get, nomUrl);
            req.Headers.UserAgent.ParseAdd(NominatimUserAgent);
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                string nomJson = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var nomResults = ParseNominatimJson(nomJson);
                if (nomResults.Count > 0)
                {
                    return nomResults;
                }
            }
        }
        catch
        {
            // Fall through gracefully to Open-Meteo geocoding
        }

        // Tier 2: Open-Meteo Geocoding API fallback
        string url = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(normalized)}&count=8&language=zh&format=json";
        string json = await http.GetStringAsync(url, ct).ConfigureAwait(false);
        var results = ParseOpenMeteoGeocodingJson(json);
        if (results.Count > 0) return results;

        if (normalized.Length >= 3 && (normalized.EndsWith("市", StringComparison.Ordinal)
            || normalized.EndsWith("区", StringComparison.Ordinal)
            || normalized.EndsWith("县", StringComparison.Ordinal)))
        {
            string stripped = normalized[..^1];
            string retryUrl = $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(stripped)}&count=8&language=zh&format=json";
            string retryJson = await http.GetStringAsync(retryUrl, ct).ConfigureAwait(false);
            return ParseOpenMeteoGeocodingJson(retryJson);
        }

        return [];
    }

    public static async Task<WeatherLocationCandidate?> ResolveCityAsync(HttpClient http, string query, CancellationToken ct)
    {
        var list = await SearchCitiesAsync(http, query, ct).ConfigureAwait(false);
        return list.Count > 0 ? list[0] : null;
    }

    private static string? BuildNominatimRegion(JsonElement item, string name, string displayName)
    {
        if (item.TryGetProperty("address", out var addr) && addr.ValueKind == JsonValueKind.Object)
        {
            string? state = ReadAddressField(addr, "state", "province", "region");
            string? city = ReadAddressField(addr, "city", "state_district", "municipality");
            string? country = ReadAddressField(addr, "country");

            var parts = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(state) && !string.Equals(state, name, StringComparison.OrdinalIgnoreCase))
            {
                parts.Add(state);
            }
            if (!string.IsNullOrWhiteSpace(city)
                && !string.Equals(city, name, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(city, state, StringComparison.OrdinalIgnoreCase))
            {
                parts.Add(city);
            }
            if (parts.Count == 0 && !string.IsNullOrWhiteSpace(country) && !string.Equals(country, name, StringComparison.OrdinalIgnoreCase))
            {
                parts.Add(country);
            }
            if (parts.Count > 0) return string.Join(" ", parts);
        }

        if (!string.IsNullOrWhiteSpace(displayName))
        {
            var segments = displayName.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var clean = new List<string>(2);
            for (int i = 1; i < segments.Length && clean.Count < 2; i++)
            {
                string seg = segments[i];
                if (seg.All(char.IsDigit) || string.Equals(seg, name, StringComparison.OrdinalIgnoreCase)) continue;
                clean.Add(seg);
            }
            if (clean.Count > 0) return string.Join(" ", clean);
        }

        return null;
    }

    private static string? ReadAddressField(JsonElement addr, params string[] keys)
    {
        foreach (string k in keys)
        {
            if (addr.TryGetProperty(k, out var el) && el.ValueKind == JsonValueKind.String)
            {
                string? val = el.GetString()?.Trim();
                if (!string.IsNullOrWhiteSpace(val)) return val;
            }
        }
        return null;
    }

    private static List<WeatherLocationCandidate> DeduplicateCandidates(List<WeatherLocationCandidate> raw, int maxCount)
    {
        var result = new List<WeatherLocationCandidate>(Math.Min(raw.Count, maxCount));
        foreach (var cand in raw)
        {
            bool dup = false;
            foreach (var existing in result)
            {
                bool sameLabel = string.Equals(existing.DisplayName, cand.DisplayName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(existing.Region ?? string.Empty, cand.Region ?? string.Empty, StringComparison.OrdinalIgnoreCase);
                bool veryClose = Math.Abs(existing.Latitude - cand.Latitude) < 0.25
                    && Math.Abs(existing.Longitude - cand.Longitude) < 0.25
                    && string.Equals(existing.DisplayName, cand.DisplayName, StringComparison.OrdinalIgnoreCase);
                if (sameLabel || veryClose)
                {
                    dup = true;
                    break;
                }
            }
            if (!dup)
            {
                result.Add(cand);
                if (result.Count >= maxCount) break;
            }
        }
        return result;
    }
}
