using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace TahoeDesk.Core.Search;

/// <summary>
/// Fast offline unit, base (hex/bin), CSS (px/rem), temperature, data-size, and reference currency converter for Spotlight 2.0.
/// </summary>
public static partial class UnitConverter
{
    private static readonly Dictionary<string, double> LengthMeters = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mm"] = 0.001, ["cm"] = 0.01, ["m"] = 1.0, ["km"] = 1000.0,
        ["in"] = 0.0254, ["inch"] = 0.0254, ["ft"] = 0.3048, ["yd"] = 0.9144, ["mi"] = 1609.344,
        ["毫米"] = 0.001, ["厘米"] = 0.01, ["米"] = 1.0, ["千米"] = 1000.0, ["公里"] = 1000.0, ["英寸"] = 0.0254, ["英尺"] = 0.3048, ["英里"] = 1609.344
    };

    private static readonly Dictionary<string, double> WeightGrams = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mg"] = 0.001, ["g"] = 1.0, ["kg"] = 1000.0, ["t"] = 1_000_000.0,
        ["oz"] = 28.349523125, ["lb"] = 453.59237, ["lbs"] = 453.59237,
        ["克"] = 1.0, ["千克"] = 1000.0, ["公斤"] = 1000.0, ["斤"] = 500.0, ["磅"] = 453.59237, ["盎司"] = 28.349523125
    };

    private static readonly Dictionary<string, double> DataBytes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["b"] = 1.0, ["kb"] = 1024.0, ["mb"] = 1048576.0, ["gb"] = 1073741824.0, ["tb"] = 1099511627776.0
    };

    private static readonly Dictionary<string, double> CssPixels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["px"] = 1.0, ["rem"] = 16.0, ["em"] = 16.0, ["pt"] = 4.0 / 3.0
    };

    // Approximate reference rates vs CNY (offline-safe instant estimate)
    private static readonly Dictionary<string, (double PerUnitInCny, string Label)> CurrencyToCny = new(StringComparer.OrdinalIgnoreCase)
    {
        ["cny"] = (1.0, "CNY"), ["rmb"] = (1.0, "CNY"), ["元"] = (1.0, "CNY"),
        ["usd"] = (7.24, "USD"), ["美元"] = (7.24, "USD"),
        ["eur"] = (7.85, "EUR"), ["欧元"] = (7.85, "EUR"),
        ["gbp"] = (9.22, "GBP"), ["英镑"] = (9.22, "GBP"),
        ["jpy"] = (0.048, "JPY"), ["日元"] = (0.048, "JPY"),
        ["hkd"] = (0.93, "HKD"), ["港币"] = (0.93, "HKD"),
        ["krw"] = (0.0052, "KRW"), ["韩元"] = (0.0052, "KRW"),
        ["twd"] = (0.224, "TWD")
    };

    [GeneratedRegex(@"^\s*(-?\d+(?:\.\d+)?)\s*([a-zA-Z\u4e00-\u9fa5]+)\s*(?:to|in|->|=>|=|转)\s*([a-zA-Z\u4e00-\u9fa5]+)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ConversionRegex();

    [GeneratedRegex(@"^\s*(-?\d+(?:\.\d+)?)\s*(usd|eur|gbp|jpy|hkd|krw|美元|欧元|英镑|日元|港币)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex QuickCurrencyRegex();

    public static bool TryConvert(string query, out string resultText, out string subtitle)
    {
        resultText = string.Empty;
        subtitle = string.Empty;
        if (string.IsNullOrWhiteSpace(query) || query.Length > 80) return false;

        string q = query.Trim();

        // 1. Hex / Binary literals (e.g. 0xff, 0b101010)
        if (q.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && q.Length > 2 && q.Length <= 18)
        {
            if (long.TryParse(q[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long val))
            {
                resultText = val.ToString(CultureInfo.InvariantCulture);
                subtitle = $"{q} = 十进制 {resultText} · 二进制 0b{Convert.ToString(val, 2)}（按 Enter 复制）";
                return true;
            }
        }
        else if (q.StartsWith("0b", StringComparison.OrdinalIgnoreCase) && q.Length > 2 && q.Length <= 66)
        {
            try
            {
                long val = Convert.ToInt64(q[2..], 2);
                resultText = val.ToString(CultureInfo.InvariantCulture);
                subtitle = $"{q} = 十进制 {resultText} · 十六进制 0x{val:X}（按 Enter 复制）";
                return true;
            }
            catch { }
        }

        // 2. Quick currency shorthand (e.g. "50 usd" -> CNY)
        var quickCur = QuickCurrencyRegex().Match(q);
        if (quickCur.Success
            && double.TryParse(quickCur.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double curVal)
            && CurrencyToCny.TryGetValue(quickCur.Groups[2].Value, out var srcCur))
        {
            double cny = curVal * srcCur.PerUnitInCny;
            resultText = $"¥{FormatNum(cny, 2)}";
            subtitle = $"{FormatNum(curVal, 4)} {srcCur.Label} ≈ {resultText} CNY（参考汇率 · 按 Enter 复制）";
            return true;
        }

        // 3. Explicit "value unitA to unitB"
        var m = ConversionRegex().Match(q);
        if (!m.Success) return false;
        if (!double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double amount))
        {
            return false;
        }

        string from = m.Groups[2].Value;
        string to = m.Groups[3].Value;

        if (TryTemperature(amount, from, to, out double tempOut, out string toSym))
        {
            resultText = $"{FormatNum(tempOut, 2)} {toSym}";
            subtitle = $"{FormatNum(amount, 2)} {from} = {resultText}（按 Enter 复制）";
            return true;
        }

        if (TryLinearTable(LengthMeters, amount, from, to, out double lenOut))
        {
            resultText = $"{FormatNum(lenOut, 4)} {to}";
            subtitle = $"{FormatNum(amount, 4)} {from} = {resultText}（按 Enter 复制）";
            return true;
        }

        if (TryLinearTable(WeightGrams, amount, from, to, out double wtOut))
        {
            resultText = $"{FormatNum(wtOut, 4)} {to}";
            subtitle = $"{FormatNum(amount, 4)} {from} = {resultText}（按 Enter 复制）";
            return true;
        }

        if (TryLinearTable(DataBytes, amount, from, to, out double dataOut))
        {
            resultText = $"{FormatNum(dataOut, 4)} {to.ToUpperInvariant()}";
            subtitle = $"{FormatNum(amount, 4)} {from.ToUpperInvariant()} = {resultText}（按 Enter 复制）";
            return true;
        }

        if (TryLinearTable(CssPixels, amount, from, to, out double cssOut))
        {
            resultText = $"{FormatNum(cssOut, 4)}{to.ToLowerInvariant()}";
            subtitle = $"{FormatNum(amount, 4)}{from.ToLowerInvariant()} = {resultText}（基准 16px · 按 Enter 复制）";
            return true;
        }

        if (CurrencyToCny.TryGetValue(from, out var cFrom) && CurrencyToCny.TryGetValue(to, out var cTo))
        {
            double converted = (amount * cFrom.PerUnitInCny) / cTo.PerUnitInCny;
            resultText = $"{FormatNum(converted, 2)} {cTo.Label}";
            subtitle = $"{FormatNum(amount, 4)} {cFrom.Label} ≈ {resultText}（参考汇率 · 按 Enter 复制）";
            return true;
        }

        return false;
    }

    private static bool TryLinearTable(Dictionary<string, double> table, double amount, string from, string to, out double result)
    {
        result = 0;
        if (table.TryGetValue(from, out double f) && table.TryGetValue(to, out double t))
        {
            result = amount * f / t;
            return true;
        }
        return false;
    }

    private static bool TryTemperature(double value, string from, string to, out double output, out string toSymbol)
    {
        output = 0;
        toSymbol = string.Empty;
        string f = NormalizeTemp(from);
        string t = NormalizeTemp(to);
        if (f.Length == 0 || t.Length == 0) return false;

        double c = f switch
        {
            "C" => value,
            "F" => (value - 32.0) * 5.0 / 9.0,
            "K" => value - 273.15,
            _ => value
        };

        (output, toSymbol) = t switch
        {
            "C" => (c, "°C"),
            "F" => (c * 9.0 / 5.0 + 32.0, "°F"),
            "K" => (c + 273.15, "K"),
            _ => (c, "°C")
        };
        return true;
    }

    private static string NormalizeTemp(string u) => u.ToLowerInvariant() switch
    {
        "c" or "°c" or "celsius" or "摄氏度" => "C",
        "f" or "°f" or "fahrenheit" or "华氏度" => "F",
        "k" or "kelvin" or "开尔文" => "K",
        _ => string.Empty
    };

    private static string FormatNum(double v, int maxDecimals)
    {
        double rounded = Math.Round(v, maxDecimals);
        if (Math.Abs(rounded - Math.Truncate(rounded)) < 1e-9 && Math.Abs(rounded) < 1e15)
        {
            return ((long)Math.Truncate(rounded)).ToString(CultureInfo.InvariantCulture);
        }
        return rounded.ToString($"0.{new string('#', maxDecimals)}", CultureInfo.InvariantCulture);
    }
}
