using System.Text.Json;
using System.Text.RegularExpressions;

namespace CopilotAllowClicker;

/// <summary>What the app does when it sees a Copilot permission prompt.</summary>
public enum ClickMode
{
    /// <summary>Alert, wait ClickDelaySeconds, then press the button (unless a deny pattern matches).</summary>
    AutoClick,
    /// <summary>Only alert. Never press anything.</summary>
    AlertOnly,
}

/// <summary>Settings read from config.json next to the .exe. Every field has a safe default.</summary>
public sealed class Config
{
    public ClickMode Mode { get; set; } = ClickMode.AutoClick;

    /// <summary>Process names (without .exe) whose windows are watched.</summary>
    public string[] ProcessNames { get; set; } = { "Code", "Code - Insiders" };

    /// <summary>Exact button names (case-insensitive) that count as "approve once".</summary>
    public string[] ClickLabels { get; set; } = { "Allow Once", "Allow", "Continue" };

    /// <summary>Buttons that are never pressed, even if also listed in ClickLabels.</summary>
    public string[] NeverClickLabels { get; set; } =
        { "Always Allow", "In this Session", "Allow in this Session", "Allow Outside Sandbox", "Allow all", "Always Allow Fetching" };

    /// <summary>
    /// The button must sit inside an element whose name contains one of these words,
    /// so it only acts on the Chat panel and not on other "Allow" dialogs in VS Code.
    /// Set to [] to turn the check off.
    /// </summary>
    public string[] RequireAncestorNameContains { get; set; } = { "Chat" };

    /// <summary>How many levels above the button to read text from when checking deny patterns.</summary>
    public int ContextLevelsUp { get; set; } = 3;

    /// <summary>
    /// Regular expressions (case-insensitive). If the prompt's text matches any of them,
    /// the app only alerts and leaves the decision to you.
    /// </summary>
    public string[] DenyPatterns { get; set; } =
    {
        @"\brm\b", @"\brmdir\b", @"\bdel\b", @"\berase\b", @"Remove-Item", @"\brd\b",
        @"\bformat\b", @"\bdiskpart\b", @"\bmkfs\b",
        @"git\s+push", @"--force", @"git\s+reset\s+--hard", @"git\s+clean", @"git\s+checkout\s+--\s",
        @"drop\s+(table|database)", @"truncate\s+table", @"\bdelete\s+from\b",
        @"\bshutdown\b", @"Stop-Computer", @"Restart-Computer",
        @"\bcurl\b", @"\bwget\b", @"Invoke-WebRequest", @"Invoke-RestMethod", @"\biwr\b", @"\birm\b",
        @"npm\s+publish", @"dotnet\s+nuget\s+push",
        @"\bkill\b", @"Stop-Process", @"taskkill",
        @"\breg\s+(add|delete)\b", @"Set-ExecutionPolicy", @"\bsudo\b", @"\bchmod\b", @"\bchown\b",
        @"Invoke-Expression", @"\biex\b",
    };

    public int ClickDelaySeconds { get; set; } = 4;
    public int PollIntervalMs { get; set; } = 1000;
    public bool PlaySound { get; set; } = true;
    public bool ShowNotification { get; set; } = true;

    /// <summary>For prompts it won't press, alert again every N seconds while the prompt is still open. 0 = once.</summary>
    public int RemindEverySeconds { get; set; } = 30;

    /// <summary>If the button can't be "invoked" through accessibility, move the real mouse and click it. Off by default.</summary>
    public bool AllowMouseClickFallback { get; set; } = false;

    public string PauseHotkey { get; set; } = "Ctrl+Alt+P";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    public static Config Parse(string json) =>
        JsonSerializer.Deserialize<Config>(json, JsonOptions) ?? new Config();

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
}

/// <summary>Pure decision logic, kept free of Windows APIs so it can be unit-tested anywhere.</summary>
public static class Rules
{
    public static bool IsClickLabel(Config cfg, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var n = name.Trim();
        if (cfg.NeverClickLabels.Any(l => string.Equals(l.Trim(), n, StringComparison.OrdinalIgnoreCase))) return false;
        return cfg.ClickLabels.Any(l => string.Equals(l.Trim(), n, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True when one of the ancestor names contains a required word (or no words are required).</summary>
    public static bool IsInsideAllowedArea(Config cfg, IEnumerable<string?> ancestorNames)
    {
        if (cfg.RequireAncestorNameContains.Length == 0) return true;
        return ancestorNames.Any(a => a is not null &&
            cfg.RequireAncestorNameContains.Any(w => a.Contains(w, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Returns the first deny pattern that matches the prompt text, or null if none does.</summary>
    public static string? FirstDenyMatch(Config cfg, string contextText)
    {
        foreach (var p in cfg.DenyPatterns)
        {
            try
            {
                if (Regex.IsMatch(contextText, p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)))
                    return p;
            }
            catch (ArgumentException)
            {
                // A broken pattern must never let a prompt through: treat it as a match.
                return p + " (invalid regex, treated as a match)";
            }
            catch (RegexMatchTimeoutException)
            {
                return p + " (timed out, treated as a match)";
            }
        }
        return null;
    }

    /// <summary>Parses "Ctrl+Alt+P" style text into Win32 RegisterHotKey modifier flags and a virtual-key code.</summary>
    public static bool TryParseHotkey(string? text, out uint modifiers, out uint vk)
    {
        modifiers = 0; vk = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8;
        foreach (var raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToUpperInvariant())
            {
                case "CTRL": case "CONTROL": modifiers |= MOD_CONTROL; break;
                case "ALT": modifiers |= MOD_ALT; break;
                case "SHIFT": modifiers |= MOD_SHIFT; break;
                case "WIN": case "WINDOWS": modifiers |= MOD_WIN; break;
                default:
                    var k = raw.ToUpperInvariant();
                    if (k.Length == 1 && char.IsAsciiLetterOrDigit(k[0])) vk = k[0];
                    else if (k.StartsWith('F') && int.TryParse(k[1..], out var f) && f is >= 1 and <= 24) vk = (uint)(0x70 + f - 1);
                    else return false;
                    break;
            }
        }
        return vk != 0 && modifiers != 0;
    }
}
