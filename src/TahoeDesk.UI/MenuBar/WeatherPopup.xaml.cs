using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Diagnostics;
using TahoeDesk.UI.Glass;
using TahoeDesk.UI.Widgets;

namespace TahoeDesk.UI.MenuBar;

public partial class WeatherPopup : Popup
{
    private static readonly HttpClient WeatherHttp = new() { Timeout = TimeSpan.FromSeconds(10) };

    private readonly OutsideClickDismissHook _dismissHook;
    private GlassSettings _settings = GlassSettings.Default;
    private WeatherForecastSnapshot? _lastSnapshot;
    private DateTimeOffset _lastFetchUtc = DateTimeOffset.MinValue;
    private bool _fetchInFlight;

    public WeatherPopup()
    {
        InitializeComponent();
        HeroIconHost.Content = WeatherIconBuilder.Create(WeatherConditionKind.PartlyCloudyDay, 40);
        _dismissHook = new OutsideClickDismissHook(
            CollectOpenHwnds,
            () => Dispatcher.BeginInvoke(() => IsOpen = false));

        Opened += (_, _) =>
        {
            GlassSurface.NotifyMoved();
            _dismissHook.Start();
            CityEditorPanel.Visibility = Visibility.Collapsed;
            if (_lastSnapshot is null || (DateTimeOffset.UtcNow - _lastFetchUtc) >= TimeSpan.FromMinutes(20))
            {
                _ = RefreshWeatherAsync(force: _lastSnapshot is null);
            }
        };
        Closed += (_, _) => _dismissHook.Stop();
    }

    public nint OwnerAnchorHwnd { get; set; }

    public event Action<WeatherForecastSnapshot>? WeatherSnapshotUpdated;
    public event Action<string, double?, double?>? CitySelectionChanged;

    private IEnumerable<nint> CollectOpenHwnds()
    {
        if (OwnerAnchorHwnd != 0) yield return OwnerAnchorHwnd;
        if (Child is not null && PresentationSource.FromVisual(Child) is HwndSource src && src.Handle != 0)
        {
            yield return src.Handle;
        }
    }

    public void ConfigureVisuals(DxgiBackdropSampler? sampler, GlassSettings settings, bool isDarkMode)
    {
        bool locationChanged = !string.Equals(_settings.WidgetWeatherCity ?? string.Empty, settings.WidgetWeatherCity ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            || _settings.WidgetWeatherLatitude != settings.WidgetWeatherLatitude
            || _settings.WidgetWeatherLongitude != settings.WidgetWeatherLongitude;

        _settings = settings;
        if (sampler is not null)
        {
            GlassSurface.AttachSampler(sampler);
        }
        GlassSurface.OpacityPreset = settings.OpacityPreset;
        GlassSurface.IsDarkMode = isDarkMode;
        GlassSurface.NotifyMoved();

        static SolidColorBrush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
        Resources["WpFgBrush"] = Frozen(isDarkMode ? Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF5, 0x10, 0x12, 0x18));
        Resources["WpSubtleBrush"] = Frozen(isDarkMode ? Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xA8, 0x14, 0x18, 0x22));
        Resources["WpDividerBrush"] = Frozen(isDarkMode ? Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x22, 0x00, 0x00, 0x00));
        Resources["WpPillBgBrush"] = Frozen(isDarkMode ? Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x18, 0x00, 0x00, 0x00));
        Resources["WpHoverBrush"] = Frozen(isDarkMode ? Color.FromArgb(0x3C, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x26, 0x00, 0x00, 0x00));
        Resources["WpInnerCardBrush"] = Frozen(isDarkMode ? Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x16, 0x00, 0x00, 0x00));
        Resources["WpTrackBrush"] = Frozen(isDarkMode ? Color.FromArgb(0x3A, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x26, 0x00, 0x00, 0x00));

        if (locationChanged)
        {
            _lastFetchUtc = DateTimeOffset.MinValue;
            if (IsOpen)
            {
                _ = RefreshWeatherAsync(force: true);
            }
        }
    }

    public void ApplyExternalSnapshot(WeatherForecastSnapshot snapshot)
    {
        Dispatcher.InvokeAsync(() =>
        {
            _lastFetchUtc = DateTimeOffset.UtcNow;
            RenderSnapshot(snapshot, notify: false);
        });
    }

    public async Task RefreshWeatherAsync(bool force = false)
    {
        if (_fetchInFlight) return;
        if (!force && _lastSnapshot is not null && (DateTimeOffset.UtcNow - _lastFetchUtc) < TimeSpan.FromMinutes(25))
        {
            return;
        }

        _fetchInFlight = true;
        try
        {
            string configuredCity = (_settings.WidgetWeatherCity ?? string.Empty).Trim();
            double? configuredLat = _settings.WidgetWeatherLatitude;
            double? configuredLon = _settings.WidgetWeatherLongitude;

            double lat = 39.9042, lon = 116.4074;
            string city = "北京";

            if (!string.IsNullOrEmpty(configuredCity))
            {
                if (configuredLat.HasValue && configuredLon.HasValue)
                {
                    city = configuredCity;
                    lat = configuredLat.Value;
                    lon = configuredLon.Value;
                }
                else
                {
                    using var geoCts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                    var resolved = await WeatherLocationService.ResolveCityAsync(WeatherHttp, configuredCity, geoCts.Token).ConfigureAwait(false);
                    if (resolved is not null)
                    {
                        city = resolved.DisplayName;
                        lat = resolved.Latitude;
                        lon = resolved.Longitude;
                    }
                    else
                    {
                        city = configuredCity;
                    }
                }
            }
            else
            {
                using var geoCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    string geoJson = await WeatherHttp.GetStringAsync("http://ip-api.com/json/?lang=zh-CN&fields=lat,lon,city", geoCts.Token).ConfigureAwait(false);
                    using var gdoc = JsonDocument.Parse(geoJson);
                    if (gdoc.RootElement.TryGetProperty("lat", out var la) && gdoc.RootElement.TryGetProperty("lon", out var lo))
                    {
                        lat = la.GetDouble();
                        lon = lo.GetDouble();
                    }
                    if (gdoc.RootElement.TryGetProperty("city", out var ct) && !string.IsNullOrWhiteSpace(ct.GetString()))
                    {
                        city = ct.GetString()!;
                    }
                }
                catch { }
            }

            using var weatherCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            string url = WeatherForecastParser.BuildOpenMeteoUrl(lat, lon);
            string wJson = await WeatherHttp.GetStringAsync(url, weatherCts.Token).ConfigureAwait(false);
            var snapshot = WeatherForecastParser.Parse(city, wJson);
            if (snapshot is not null)
            {
                _lastFetchUtc = DateTimeOffset.UtcNow;
                await Dispatcher.InvokeAsync(() => RenderSnapshot(snapshot, notify: true));
            }
        }
        catch
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (_lastSnapshot is null)
                {
                    ConditionText.Text = "离线 / 暂不可用";
                }
            });
        }
        finally
        {
            _fetchInFlight = false;
        }
    }

    private void RenderSnapshot(WeatherForecastSnapshot s, bool notify)
    {
        _lastSnapshot = s;
        CityNameText.Text = s.CityName;
        TempHeroText.Text = $"{s.CurrentTempC}°";
        FeelsLikeText.Text = $"体感 {s.ApparentTempC}°";
        HeroIconHost.Content = WeatherIconBuilder.Create(s.ConditionKind, 40);
        ConditionText.Text = s.ConditionText;
        HiLoText.Text = $"最高 {s.TodayMaxC}°  最低 {s.TodayMinC}°";

        HumidityText.Text = $"{s.HumidityPercent}%";
        WindText.Text = s.WindSummary;
        PrecipText.Text = $"{s.PrecipProbabilityPercent}%";
        UvText.Text = s.UvIndexMax switch
        {
            < 3 => $"{s.UvIndexMax:0} 弱",
            < 6 => $"{s.UvIndexMax:0} 中",
            < 8 => $"{s.UvIndexMax:0} 强",
            _ => $"{s.UvIndexMax:0} 极强"
        };

        var rainBlue = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
        rainBlue.Freeze();

        HourlyGrid.Children.Clear();
        foreach (var h in s.Hourly)
        {
            var col = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            var hrTxt = new TextBlock { Text = h.HourLabel, FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center };
            hrTxt.SetResourceReference(TextBlock.ForegroundProperty, "WpSubtleBrush");
            col.Children.Add(hrTxt);

            var icon = WeatherIconBuilder.Create(h.Kind, 20);
            if (icon is FrameworkElement fe) fe.Margin = new Thickness(0, 3, 0, 2);
            col.Children.Add(icon);

            var tempTxt = new TextBlock { Text = $"{h.TempC}°", FontSize = 11.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
            tempTxt.SetResourceReference(TextBlock.ForegroundProperty, "WpFgBrush");
            col.Children.Add(tempTxt);

            if (h.PrecipProbability >= 20)
            {
                col.Children.Add(new TextBlock
                {
                    Text = $"{h.PrecipProbability}%",
                    FontSize = 9,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = rainBlue,
                    HorizontalAlignment = HorizontalAlignment.Center
                });
            }
            HourlyGrid.Children.Add(col);
        }

        DailyPanel.Children.Clear();
        if (s.Daily.Count > 0)
        {
            int globalMin = s.Daily.Min(d => d.MinTempC);
            int globalMax = s.Daily.Max(d => d.MaxTempC);
            double span = Math.Max(1.0, globalMax - globalMin);

            var barGradient = new LinearGradientBrush(Color.FromRgb(0x38, 0xBD, 0xF8), Color.FromRgb(0xFF, 0x9F, 0x0A), 0);
            barGradient.Freeze();

            foreach (var d in s.Daily)
            {
                var row = new Grid { Margin = new Thickness(0, 2.5, 0, 2.5) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });

                var dayTxt = new TextBlock { Text = d.DayLabel, FontSize = 11.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
                dayTxt.SetResourceReference(TextBlock.ForegroundProperty, "WpFgBrush");
                Grid.SetColumn(dayTxt, 0);
                row.Children.Add(dayTxt);

                var dIcon = WeatherIconBuilder.Create(d.Kind, 16);
                if (dIcon is FrameworkElement dfe)
                {
                    dfe.HorizontalAlignment = HorizontalAlignment.Center;
                    dfe.VerticalAlignment = VerticalAlignment.Center;
                }
                Grid.SetColumn(dIcon, 1);
                row.Children.Add(dIcon);

                var minTxt = new TextBlock { Text = $"{d.MinTempC}°", FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
                minTxt.SetResourceReference(TextBlock.ForegroundProperty, "WpSubtleBrush");
                Grid.SetColumn(minTxt, 2);
                row.Children.Add(minTxt);

                const double trackW = 100.0;
                double leftFrac = Math.Clamp((d.MinTempC - globalMin) / span, 0.0, 0.85);
                double widthFrac = Math.Clamp((d.MaxTempC - d.MinTempC) / span, 0.15, 1.0 - leftFrac);
                var barHost = new Grid { Height = 4.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 2, 0) };
                var trackBar = new Border { CornerRadius = new CornerRadius(2.25) };
                trackBar.SetResourceReference(Border.BackgroundProperty, "WpTrackBrush");
                barHost.Children.Add(trackBar);

                var fillGrid = new Grid();
                fillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, leftFrac * trackW), GridUnitType.Star) });
                fillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(12, widthFrac * trackW), GridUnitType.Star) });
                fillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.001, (1.0 - leftFrac - widthFrac) * trackW), GridUnitType.Star) });
                var fillPill = new Border { CornerRadius = new CornerRadius(2.25), Background = barGradient };
                Grid.SetColumn(fillPill, 1);
                fillGrid.Children.Add(fillPill);
                barHost.Children.Add(fillGrid);
                Grid.SetColumn(barHost, 3);
                row.Children.Add(barHost);

                var maxTxt = new TextBlock { Text = $"{d.MaxTempC}°", FontSize = 11, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
                maxTxt.SetResourceReference(TextBlock.ForegroundProperty, "WpFgBrush");
                Grid.SetColumn(maxTxt, 4);
                row.Children.Add(maxTxt);

                DailyPanel.Children.Add(row);
            }
        }

        if (notify)
        {
            WeatherSnapshotUpdated?.Invoke(s);
        }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        _ = RefreshWeatherAsync(force: true);
    }

    private void OnToggleCityEditorClick(object sender, RoutedEventArgs e)
    {
        bool show = CityEditorPanel.Visibility != Visibility.Visible;
        CityEditorPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        CityCandidatesPanel.Children.Clear();
        CityStatusText.Visibility = Visibility.Collapsed;
        if (show)
        {
            CitySearchBox.Text = _settings.WidgetWeatherCity ?? string.Empty;
            CitySearchBox.Focus();
            CitySearchBox.SelectAll();
        }
    }

    private void OnCitySearchBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = ExecuteCitySearchAsync();
        }
    }

    private void OnSearchCityClick(object sender, RoutedEventArgs e) => _ = ExecuteCitySearchAsync();

    private void OnAutoLocateClick(object sender, RoutedEventArgs e)
    {
        CityEditorPanel.Visibility = Visibility.Collapsed;
        _settings = _settings with { WidgetWeatherCity = string.Empty, WidgetWeatherLatitude = null, WidgetWeatherLongitude = null };
        CitySelectionChanged?.Invoke(string.Empty, null, null);
        _ = RefreshWeatherAsync(force: true);
    }

    private async Task ExecuteCitySearchAsync()
    {
        string query = (CitySearchBox.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(query))
        {
            OnAutoLocateClick(this, new RoutedEventArgs());
            return;
        }

        CityCandidatesPanel.Children.Clear();
        CityStatusText.Text = "正在查询地点…";
        CityStatusText.Visibility = Visibility.Visible;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var matches = await WeatherLocationService.SearchCitiesAsync(WeatherHttp, query, cts.Token);
            if (matches.Count == 0)
            {
                CityStatusText.Text = $"未找到“{query}”，请尝试完整区县或市名";
                return;
            }

            if (matches.Count == 1)
            {
                ApplySelectedCandidate(matches[0]);
                return;
            }

            CityStatusText.Text = "找到多个匹配地点，请点选：";
            var btnStyle = TryFindResource("WeatherPillBtnStyle") as Style;
            foreach (var c in matches)
            {
                var cand = c;
                var btn = new Button
                {
                    Content = cand.FullLabel,
                    Style = btnStyle,
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(0, 2, 0, 2),
                    FontSize = 11.5,
                    HorizontalContentAlignment = HorizontalAlignment.Left
                };
                btn.Click += (_, _) => ApplySelectedCandidate(cand);
                CityCandidatesPanel.Children.Add(btn);
            }
        }
        catch
        {
            CityStatusText.Text = "查询失败，请稍后重试";
        }
    }

    private void ApplySelectedCandidate(WeatherLocationCandidate cand)
    {
        CityEditorPanel.Visibility = Visibility.Collapsed;
        CityCandidatesPanel.Children.Clear();
        CityStatusText.Visibility = Visibility.Collapsed;
        _settings = _settings with
        {
            WidgetWeatherCity = cand.DisplayName,
            WidgetWeatherLatitude = cand.Latitude,
            WidgetWeatherLongitude = cand.Longitude
        };
        CitySelectionChanged?.Invoke(cand.DisplayName, cand.Latitude, cand.Longitude);
        _ = RefreshWeatherAsync(force: true);
    }
}
