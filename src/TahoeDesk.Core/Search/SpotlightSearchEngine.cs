using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TahoeDesk.Core.Search;

/// <summary>
/// Fast multi-source Spotlight search ranker combining Instant Calculator, Installed Apps
/// (fuzzy + offline Pinyin initials), System Commands, and Local User Files.
/// </summary>
public sealed class SpotlightSearchEngine
{
    private sealed record SystemCommandDef(string Id, string Title, string Subtitle, string Keywords);

    private static readonly SystemCommandDef[] BuiltInCommands =
    [
        new("cmd:lock", "锁定屏幕", "系统命令 · Win+L", "lock suoping sp 锁屏 锁定屏幕"),
        new("cmd:sleep", "睡眠", "系统命令 · 挂起电脑", "sleep shuimian sm 睡眠 休眠"),
        new("cmd:restart", "重新启动", "系统命令 · 重启 Windows", "restart reboot chongqi cq 重启 重新启动"),
        new("cmd:shutdown", "关机", "系统命令 · 关闭电脑", "shutdown guanji gj 关机"),
        new("cmd:theme-dark", "切换深色外观", "TahoeDesk 外观", "dark shense ss 深色 暗色 夜间模式"),
        new("cmd:theme-light", "切换浅色外观", "TahoeDesk 外观", "light qianse qs 浅色 亮色 日间模式"),
        new("cmd:theme-system", "外观跟随系统", "TahoeDesk 外观", "auto system gensui 自动 跟随系统"),
        new("cmd:tint-clear", "液态玻璃：纯净透明", "Tahoe 26 材质风格", "clear glass touming 纯净透明 玻璃"),
        new("cmd:tint-tinted", "液态玻璃：壁纸自适应染色", "Tahoe 26 材质风格", "tinted accent ranse 壁纸染色 取色 玻璃"),
        new("cmd:tint-dark", "液态玻璃：深邃磨砂", "Tahoe 26 材质风格", "dark glass shensui 深邃 磨砂玻璃"),
        new("cmd:toggle-desktop-icons", "切换纯净桌面（隐藏/显示图标）", "桌面一键清理", "desktop icons chunjing yincang 纯净桌面 隐藏桌面图标 显示桌面图标"),
        new("cmd:standby-clock", "启动待机大时钟", "全屏液态玻璃时钟", "standby clock screensaver daiji pingbao 待机时钟 屏保 大时钟"),
        new("cmd:file-shelf", "打开文件暂存架", "跨窗口拖拽中转托盘", "shelf dropover yoink zancun 暂存架 文件架 拖拽"),
        new("cmd:clipboard-clear", "清空剪贴板历史", "Spotlight 剪贴板", "clear clipboard qingkong jtb 清空剪贴板"),
        new("cmd:tile-left", "当前窗口靠左半屏", "窗口分屏 · Win+Alt+←", "tile snap left zuo 左半屏 分屏"),
        new("cmd:tile-right", "当前窗口靠右半屏", "窗口分屏 · Win+Alt+→", "tile snap right you 右半屏 分屏"),
        new("cmd:tile-center", "当前窗口居中对齐", "窗口分屏 · Win+Alt+↓", "tile snap center juzhong 居中 分屏"),
        new("cmd:empty-bin", "清倒回收站", "系统命令 · 清空回收站", "trash recycle bin qingkong hsz 清空回收站 清倒回收站"),
        new("cmd:settings", "打开 TahoeDesk 设置", "系统偏好设置", "settings shezhi sz 设置 偏好设置"),
        new("cmd:win-settings", "打开 Windows 设置", "系统命令 · ms-settings", "windows settings xitongshezhi 系统设置"),
        new("cmd:restore-taskbar", "退出 TahoeDesk", "退出并恢复系统任务栏", "exit quit tuichu restore taskbar 退出 恢复原生任务栏")
    ];

    public IReadOnlyList<SpotlightResult> Search(
        string query,
        IReadOnlyList<InstalledAppEntry> apps,
        IReadOnlyList<IndexedFileEntry> files,
        int maxResults = 14,
        IReadOnlyList<ClipboardEntry>? clipboardItems = null,
        SpotlightFilterMode filter = SpotlightFilterMode.All)
    {
        string q = query?.Trim() ?? string.Empty;
        var results = new List<SpotlightResult>();

        if (filter == SpotlightFilterMode.Clipboard)
        {
            if (clipboardItems is not null)
            {
                int rank = 5000;
                foreach (var entry in clipboardItems)
                {
                    int score = string.IsNullOrEmpty(q)
                        ? rank--
                        : ScoreMatch(q, entry.PreviewTitle, entry.FullText ?? string.Empty);
                    if (score > 0)
                    {
                        string kindText = entry.Kind switch
                        {
                            ClipboardEntryKind.Image => "图片",
                            ClipboardEntryKind.Link => "链接",
                            _ => "文本"
                        };
                        results.Add(new SpotlightResult(
                            SpotlightResultKind.Clipboard,
                            Id: entry.Id,
                            Title: entry.PreviewTitle,
                            Subtitle: $"{kindText} · {entry.CapturedAt:HH:mm:ss}（按 Enter 复制并粘贴）",
                            Payload: entry.Id,
                            IconPath: null,
                            Score: score));
                    }
                }
            }
            return results.OrderByDescending(r => r.Score).Take(maxResults).ToList();
        }

        if (filter == SpotlightFilterMode.Commands && string.IsNullOrEmpty(q))
        {
            int rank = 1000;
            foreach (var cmd in BuiltInCommands)
            {
                results.Add(new SpotlightResult(
                    SpotlightResultKind.SystemCommand,
                    Id: cmd.Id,
                    Title: cmd.Title,
                    Subtitle: cmd.Subtitle,
                    Payload: cmd.Id,
                    IconPath: null,
                    Score: rank--));
            }
            return results.Take(maxResults).ToList();
        }

        if (string.IsNullOrWhiteSpace(q))
        {
            return [];
        }

        if (filter == SpotlightFilterMode.All)
        {
            if (UnitConverter.TryConvert(q, out string convResult, out string convSubtitle))
            {
                results.Add(new SpotlightResult(
                    SpotlightResultKind.UnitConversion,
                    Id: "unit:result",
                    Title: convResult,
                    Subtitle: convSubtitle,
                    Payload: convResult,
                    IconPath: null,
                    Score: 10100));
            }

            if (InstantCalculator.TryEvaluate(q, out _, out string formatted))
            {
                results.Add(new SpotlightResult(
                    SpotlightResultKind.Calculator,
                    Id: "calc:result",
                    Title: formatted,
                    Subtitle: $"{q} = {formatted}（按 Enter 复制结果）",
                    Payload: formatted,
                    IconPath: null,
                    Score: 10000));
            }
        }

        if (filter is SpotlightFilterMode.All or SpotlightFilterMode.Apps)
        {
            foreach (var app in apps)
            {
                int score = ScoreMatch(q, app.Name, app.PinyinInitials);
                if (score > 0)
                {
                    results.Add(new SpotlightResult(
                        SpotlightResultKind.Application,
                        Id: app.Id,
                        Title: app.Name,
                        Subtitle: "应用程序",
                        Payload: app.LaunchTarget,
                        IconPath: app.IconPath,
                        Score: score + 500));
                }
            }
        }

        if (filter is SpotlightFilterMode.All or SpotlightFilterMode.Commands)
        {
            foreach (var cmd in BuiltInCommands)
            {
                int score = ScoreMatch(q, cmd.Title, cmd.Keywords);
                if (score > 0)
                {
                    results.Add(new SpotlightResult(
                        SpotlightResultKind.SystemCommand,
                        Id: cmd.Id,
                        Title: cmd.Title,
                        Subtitle: cmd.Subtitle,
                        Payload: cmd.Id,
                        IconPath: null,
                        Score: score + 320));
                }
            }
        }

        if (filter == SpotlightFilterMode.All && clipboardItems is not null)
        {
            foreach (var entry in clipboardItems.Take(20))
            {
                int score = ScoreMatch(q, entry.PreviewTitle, entry.FullText ?? string.Empty);
                if (score >= 160)
                {
                    results.Add(new SpotlightResult(
                        SpotlightResultKind.Clipboard,
                        Id: entry.Id,
                        Title: entry.PreviewTitle,
                        Subtitle: $"剪贴板 · {entry.CapturedAt:HH:mm:ss}（按 Enter 复制并粘贴）",
                        Payload: entry.Id,
                        IconPath: null,
                        Score: score + 220));
                }
            }
        }

        if (filter == SpotlightFilterMode.All)
        {
            foreach (var file in files)
            {
                int score = ScoreMatch(q, file.Name, file.PinyinInitials);
                if (score > 0)
                {
                    string parent = Path.GetFileName(Path.GetDirectoryName(file.FullPath)) ?? string.Empty;
                    results.Add(new SpotlightResult(
                        SpotlightResultKind.File,
                        Id: $"file:{file.FullPath}",
                        Title: file.Name,
                        Subtitle: string.IsNullOrEmpty(parent) ? file.FullPath : $"{parent} · {file.FullPath}",
                        Payload: file.FullPath,
                        IconPath: file.FullPath,
                        Score: score + 100));
                }
            }
        }

        var ranked = results
            .OrderByDescending(r => r.Score)
            .ThenBy(r => r.Title.Length)
            .Take(Math.Max(1, maxResults - 1))
            .ToList();

        // Always provide a browser search fallback so pressing Enter never silently does nothing
        if (filter == SpotlightFilterMode.All)
        {
            ranked.Add(new SpotlightResult(
                SpotlightResultKind.WebSearch,
                Id: "web:search",
                Title: $"搜索 “{q}”",
                Subtitle: "使用默认浏览器进行网页搜索",
                Payload: q,
                IconPath: null,
                Score: 1));
        }

        return ranked;
    }

    public static int ScoreMatch(string query, string targetName, string secondaryKey)
    {
        if (string.IsNullOrWhiteSpace(query)) return 0;

        string q = query.Trim();
        if (string.Equals(targetName, q, StringComparison.OrdinalIgnoreCase)) return 400;
        if (targetName.StartsWith(q, StringComparison.OrdinalIgnoreCase)) return 320;

        int idx = targetName.IndexOf(q, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0) return 240 - Math.Min(idx * 4, 80);

        if (!string.IsNullOrEmpty(secondaryKey))
        {
            if (string.Equals(secondaryKey, q, StringComparison.OrdinalIgnoreCase)) return 290;
            if (secondaryKey.StartsWith(q, StringComparison.OrdinalIgnoreCase)) return 260;
            int pIdx = secondaryKey.IndexOf(q, StringComparison.OrdinalIgnoreCase);
            if (pIdx >= 0) return 190 - Math.Min(pIdx * 3, 60);
        }

        // Ordered subsequence fuzzy match (e.g. "vsc" -> "Visual Studio Code")
        int qi = 0;
        int bonus = 0;
        for (int ti = 0; ti < targetName.Length && qi < q.Length; ti++)
        {
            if (char.ToLowerInvariant(targetName[ti]) == char.ToLowerInvariant(q[qi]))
            {
                if (ti == 0 || !char.IsLetterOrDigit(targetName[ti - 1]) || char.IsUpper(targetName[ti]))
                {
                    bonus += 12;
                }
                qi++;
            }
        }

        return qi == q.Length ? 100 + bonus : 0;
    }
}
