using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace TahoeDesk.Core.Diagnostics;

public enum WeatherConditionKind
{
    ClearDay,
    ClearNight,
    PartlyCloudyDay,
    PartlyCloudyNight,
    Cloudy,
    Fog,
    Rain,
    Snow,
    Thunderstorm
}

public sealed record HourlyWeatherPoint(string HourLabel, int TempC, WeatherConditionKind Kind, int PrecipProbability);

public sealed record DailyWeatherPoint(string DayLabel, int MinTempC, int MaxTempC, WeatherConditionKind Kind);

public sealed record WeatherForecastSnapshot(
    string CityName,
    int CurrentTempC,
    int ApparentTempC,
    int TodayMinC,
    int TodayMaxC,
    int HumidityPercent,
    int PrecipProbabilityPercent,
    string WindSummary,
    double UvIndexMax,
    string SunsetTime,
    string ConditionText,
    WeatherConditionKind ConditionKind,
    IReadOnlyList<HourlyWeatherPoint> Hourly,
    IReadOnlyList<DailyWeatherPoint> Daily,
    bool IsDay = true,
    int WmoCode = 0);

/// <summary>
/// Pure, testable Open-Meteo weather payload parser & Chinese meteorological formatter
/// (wind compass direction, Beaufort level, WMO condition mapping, hourly & multi-day slicing).
/// </summary>
public static class WeatherForecastParser
{
    public static bool IsChinaCoordinate(double lat, double lon)
        => lat is >= 17.5 and <= 54.5 && lon is >= 73.0 and <= 135.5;

    public static string BuildOpenMeteoUrl(double lat, double lon)
    {
        string baseUrl =
            $"https://api.open-meteo.com/v1/forecast?latitude={lat.ToString("0.####", CultureInfo.InvariantCulture)}&longitude={lon.ToString("0.####", CultureInfo.InvariantCulture)}" +
            "&current=temperature_2m,apparent_temperature,relative_humidity_2m,weather_code,wind_speed_10m,wind_direction_10m,is_day" +
            "&hourly=temperature_2m,weather_code,precipitation_probability" +
            "&daily=weather_code,temperature_2m_max,temperature_2m_min,sunset,uv_index_max" +
            "&forecast_days=4&timezone=auto";

        // For coordinates in China, blend China Meteorological Administration's CMA GRAPES model
        // (far closer to official China Weather / NMC temperatures) with best_match for precip probability & UV!
        return IsChinaCoordinate(lat, lon)
            ? baseUrl + "&models=cma_grapes_global,best_match"
            : baseUrl;
    }

    public static WeatherForecastSnapshot? Parse(string cityName, string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("current", out var cur)) return null;

            int tempC = (int)Math.Round(GetDouble(cur, "temperature_2m", 0));
            int apparentC = (int)Math.Round(GetDouble(cur, "apparent_temperature", tempC));
            int humidity = Math.Clamp((int)Math.Round(GetDouble(cur, "relative_humidity_2m", 0)), 0, 100);
            int wmoCode = GetInt(cur, "weather_code", 0);
            double windKmh = GetDouble(cur, "wind_speed_10m", 0);
            double windDeg = GetDouble(cur, "wind_direction_10m", 0);
            bool isDay = GetInt(cur, "is_day", 1) != 0;
            string currentIsoTime = cur.TryGetProperty("time", out var tEl) ? (tEl.GetString() ?? string.Empty) : string.Empty;

            var (condKind, condText) = MapWmoCode(wmoCode, isDay);
            string windSummary = FormatWindZh(windDeg, windKmh);

            int todayMin = tempC;
            int todayMax = tempC;
            double uvMax = 0;
            string sunset = string.Empty;
            var dailyList = new List<DailyWeatherPoint>(3);

            if (root.TryGetProperty("daily", out var daily))
            {
                var dTimes = ReadStringArray(daily, "time");
                var dMax = ReadPreferredDoubleArray(daily, "temperature_2m_max_cma_grapes_global", "temperature_2m_max", "temperature_2m_max_best_match");
                var dMin = ReadPreferredDoubleArray(daily, "temperature_2m_min_cma_grapes_global", "temperature_2m_min", "temperature_2m_min_best_match");
                var dCodes = ReadPreferredIntArray(daily, "weather_code_cma_grapes_global", "weather_code", "weather_code_best_match");
                var dUv = ReadPreferredDoubleArray(daily, "uv_index_max_cma_grapes_global", "uv_index_max", "uv_index_max_best_match");
                var dSunset = ReadPreferredStringArray(daily, "sunset_cma_grapes_global", "sunset", "sunset_best_match");

                if (dMin.Count > 0) todayMin = (int)Math.Round(dMin[0]);
                if (dMax.Count > 0) todayMax = (int)Math.Round(dMax[0]);
                if (dUv.Count > 0) uvMax = Math.Round(dUv[0], 1);
                if (dSunset.Count > 0)
                {
                    int tIdx = dSunset[0].IndexOf('T');
                    sunset = tIdx >= 0 && tIdx + 6 <= dSunset[0].Length ? dSunset[0].Substring(tIdx + 1, 5) : string.Empty;
                }

                int dayCount = Math.Min(3, Math.Min(dTimes.Count, Math.Min(dMin.Count, dMax.Count)));
                for (int i = 0; i < dayCount; i++)
                {
                    string label = i switch
                    {
                        0 => "今天",
                        1 => "明天",
                        _ => FormatWeekdayZh(dTimes[i])
                    };
                    int code = i < dCodes.Count ? dCodes[i] : wmoCode;
                    var (dk, _) = MapWmoCode(code, isDay: true);
                    dailyList.Add(new DailyWeatherPoint(label, (int)Math.Round(dMin[i]), (int)Math.Round(dMax[i]), dk));
                }
            }

            int currentPrecipProb = 0;
            var hourlyList = new List<HourlyWeatherPoint>(5);
            if (root.TryGetProperty("hourly", out var hourly))
            {
                var hTimes = ReadStringArray(hourly, "time");
                var hTemps = ReadPreferredDoubleArray(hourly, "temperature_2m_cma_grapes_global", "temperature_2m", "temperature_2m_best_match");
                var hCodes = ReadPreferredIntArray(hourly, "weather_code_cma_grapes_global", "weather_code", "weather_code_best_match");
                var hPrecips = ReadPreferredIntArray(hourly, "precipitation_probability_cma_grapes_global", "precipitation_probability", "precipitation_probability_best_match");

                int startIdx = FindCurrentHourIndex(hTimes, currentIsoTime);
                if (startIdx >= 0 && startIdx < hPrecips.Count)
                {
                    currentPrecipProb = Math.Clamp(hPrecips[startIdx], 0, 100);
                }

                // Sample 5 upcoming hourly points (Now, +2h, +4h, +6h, +8h or +1h..+4h -> 1h intervals feel super clear!)
                for (int offset = 0; offset < 5; offset++)
                {
                    int idx = startIdx + offset;
                    if (idx < 0 || idx >= hTimes.Count || idx >= hTemps.Count) break;
                    int hour = ExtractHour(hTimes[idx]);
                    string hLabel = offset == 0 ? "现在" : $"{hour:00}时";
                    bool slotIsDay = hour is >= 6 and < 19;
                    int hCode = idx < hCodes.Count ? hCodes[idx] : wmoCode;
                    int hPrecip = idx < hPrecips.Count ? Math.Clamp(hPrecips[idx], 0, 100) : 0;
                    var (hk, _) = MapWmoCode(hCode, slotIsDay);
                    hourlyList.Add(new HourlyWeatherPoint(hLabel, (int)Math.Round(hTemps[idx]), hk, hPrecip));
                }
            }

            return new WeatherForecastSnapshot(
                CityName: string.IsNullOrWhiteSpace(cityName) ? "本地" : cityName,
                CurrentTempC: tempC,
                ApparentTempC: apparentC,
                TodayMinC: Math.Min(todayMin, tempC),
                TodayMaxC: Math.Max(todayMax, tempC),
                HumidityPercent: humidity,
                PrecipProbabilityPercent: currentPrecipProb,
                WindSummary: windSummary,
                UvIndexMax: uvMax,
                SunsetTime: sunset,
                ConditionText: condText,
                ConditionKind: condKind,
                Hourly: hourlyList,
                Daily: dailyList,
                IsDay: isDay,
                WmoCode: wmoCode);
        }
        catch
        {
            return null;
        }
    }

    public static (WeatherConditionKind Kind, string Desc) MapWmoCode(int code, bool isDay) => code switch
    {
        0 => (isDay ? WeatherConditionKind.ClearDay : WeatherConditionKind.ClearNight, isDay ? "晴朗" : "晴夜"),
        1 => (isDay ? WeatherConditionKind.PartlyCloudyDay : WeatherConditionKind.PartlyCloudyNight, "大部晴朗"),
        2 => (isDay ? WeatherConditionKind.PartlyCloudyDay : WeatherConditionKind.PartlyCloudyNight, "多云"),
        3 => (WeatherConditionKind.Cloudy, "阴天"),
        45 or 48 => (WeatherConditionKind.Fog, "有雾"),
        51 or 53 or 55 => (WeatherConditionKind.Rain, "毛毛雨"),
        56 or 57 => (WeatherConditionKind.Rain, "冻毛毛雨"),
        61 or 80 => (WeatherConditionKind.Rain, "小雨"),
        63 or 81 => (WeatherConditionKind.Rain, "中雨"),
        65 or 82 => (WeatherConditionKind.Rain, "大雨"),
        66 or 67 => (WeatherConditionKind.Rain, "冻雨"),
        71 or 85 => (WeatherConditionKind.Snow, "小雪"),
        73 => (WeatherConditionKind.Snow, "中雪"),
        75 or 77 or 86 => (WeatherConditionKind.Snow, "大雪"),
        95 => (WeatherConditionKind.Thunderstorm, "雷阵雨"),
        96 or 99 => (WeatherConditionKind.Thunderstorm, "雷雨冰雹"),
        _ => (isDay ? WeatherConditionKind.PartlyCloudyDay : WeatherConditionKind.PartlyCloudyNight, "多云")
    };

    public static string FormatWindZh(double degrees, double kmPerHour)
    {
        string[] dirs = ["北风", "东北风", "东风", "东南风", "南风", "西南风", "西风", "西北风"];
        double norm = ((degrees % 360) + 360) % 360;
        string dir = dirs[(int)Math.Round(norm / 45.0) % 8];
        int beaufort = kmPerHour switch
        {
            < 1 => 0,
            < 6 => 1,
            < 12 => 2,
            < 20 => 3,
            < 29 => 4,
            < 39 => 5,
            < 50 => 6,
            < 62 => 7,
            < 75 => 8,
            < 89 => 9,
            < 103 => 10,
            < 118 => 11,
            _ => 12
        };
        return beaufort == 0 ? "微风" : $"{dir}{beaufort}级";
    }

    private static int FindCurrentHourIndex(List<string> hourlyTimes, string currentIsoTime)
    {
        if (hourlyTimes.Count == 0) return 0;
        if (currentIsoTime.Length >= 13)
        {
            string hourPrefix = currentIsoTime[..13]; // yyyy-MM-ddTHH
            for (int i = 0; i < hourlyTimes.Count; i++)
            {
                if (hourlyTimes[i].StartsWith(hourPrefix, StringComparison.Ordinal))
                {
                    return i;
                }
            }
        }
        return 0;
    }

    private static int ExtractHour(string isoTime)
    {
        int t = isoTime.IndexOf('T');
        if (t >= 0 && t + 3 <= isoTime.Length && int.TryParse(isoTime.AsSpan(t + 1, 2), out int h))
        {
            return h;
        }
        return 12;
    }

    private static string FormatWeekdayZh(string isoDate)
    {
        if (DateTime.TryParseExact(isoDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            return dt.DayOfWeek switch
            {
                DayOfWeek.Monday => "周一",
                DayOfWeek.Tuesday => "周二",
                DayOfWeek.Wednesday => "周三",
                DayOfWeek.Thursday => "周四",
                DayOfWeek.Friday => "周五",
                DayOfWeek.Saturday => "周六",
                _ => "周日"
            };
        }
        return "后天";
    }

    private static double GetDouble(JsonElement el, string prop, double fallback)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;

    private static int GetInt(JsonElement el, string prop, int fallback)
        => el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : fallback;

    private static List<string> ReadPreferredStringArray(JsonElement parent, params string[] props)
    {
        foreach (string p in props)
        {
            var list = ReadStringArray(parent, p);
            if (list.Count > 0 && list.Exists(s => !string.IsNullOrEmpty(s))) return list;
        }
        return [];
    }

    private static List<double> ReadPreferredDoubleArray(JsonElement parent, params string[] props)
    {
        foreach (string p in props)
        {
            if (!parent.TryGetProperty(p, out var arr) || arr.ValueKind != JsonValueKind.Array) continue;
            bool hasNumber = false;
            var list = new List<double>();
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number)
                {
                    hasNumber = true;
                    list.Add(item.GetDouble());
                }
                else
                {
                    list.Add(0);
                }
            }
            if (hasNumber) return list;
        }
        return [];
    }

    private static List<int> ReadPreferredIntArray(JsonElement parent, params string[] props)
    {
        foreach (string p in props)
        {
            if (!parent.TryGetProperty(p, out var arr) || arr.ValueKind != JsonValueKind.Array) continue;
            bool hasNumber = false;
            var list = new List<int>();
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number)
                {
                    hasNumber = true;
                    list.Add(item.GetInt32());
                }
                else
                {
                    list.Add(0);
                }
            }
            if (hasNumber) return list;
        }
        return [];
    }

    private static List<string> ReadStringArray(JsonElement parent, string prop)
    {
        var list = new List<string>();
        if (parent.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray()) list.Add(item.GetString() ?? string.Empty);
        }
        return list;
    }

    private static List<double> ReadDoubleArray(JsonElement parent, string prop)
    {
        var list = new List<double>();
        if (parent.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                list.Add(item.ValueKind == JsonValueKind.Number ? item.GetDouble() : 0);
            }
        }
        return list;
    }

    private static List<int> ReadIntArray(JsonElement parent, string prop)
    {
        var list = new List<int>();
        if (parent.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                list.Add(item.ValueKind == JsonValueKind.Number ? item.GetInt32() : 0);
            }
        }
        return list;
    }
}
