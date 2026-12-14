using System.Diagnostics;
using System.Text;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Conditions;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;

namespace CopilotAllowClicker;

/// <summary>
/// Polls VS Code's windows through Windows UI Automation, finds Copilot's permission
/// buttons, alerts you, and (in AutoClick mode) presses the "approve once" button after a delay.
/// Runs on its own MTA background thread, which is what UI Automation clients want.
/// </summary>
public sealed class Watcher : IDisposable
{
    private sealed class PromptState
    {
        public required string Key;
        public required string Label;
        public required string Summary;
        public DateTime FirstSeen;
        public DateTime LastAlert;
        public bool OutsideChat;
        public string? DenyReason;
        public bool Clicked;
    }

    private readonly Func<Config> _getConfig;
    private readonly Func<bool> _isPaused;
    private readonly Logger _log;
    private readonly Dictionary<string, PromptState> _prompts = new();
    private Thread? _thread;
    private volatile bool _stop;
    private volatile bool _scanRequested;

    /// <summary>Raised from the watcher thread: (title, message).</summary>
    public event Action<string, string>? Alert;

    public Watcher(Func<Config> getConfig, Func<bool> isPaused, Logger log)
    {
        _getConfig = getConfig;
        _isPaused = isPaused;
        _log = log;
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "UIA watcher" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    /// <summary>Asks the watcher to write a diagnostic dump of candidate buttons to the log on its next pass.</summary>
    public void RequestScan() => _scanRequested = true;

    private void Run()
    {
        using var automation = new UIA3Automation();
        _log.Write("Watcher started.");
        while (!_stop)
        {
            var cfg = _getConfig();
            try
            {
                if (_scanRequested)
                {
                    _scanRequested = false;
                    Scan(automation, cfg);
                }
                Tick(automation, cfg);
            }
            catch (Exception ex)
            {
                _log.Write("Watcher error (will keep going): " + ex.GetType().Name + ": " + ex.Message);
            }
            Thread.Sleep(Math.Max(250, cfg.PollIntervalMs));
        }
    }

    private IEnumerable<AutomationElement> VsCodeWindows(UIA3Automation automation, Config cfg)
    {
        var pids = new HashSet<int>();
        foreach (var name in cfg.ProcessNames)
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                pids.Add(p.Id);
                p.Dispose();
            }
        }
        if (pids.Count == 0) yield break;

        var desktop = automation.GetDesktop();
        foreach (var w in desktop.FindAllChildren())
        {
            int pid;
            try { pid = w.Properties.ProcessId.ValueOrDefault; } catch { continue; }
            if (pids.Contains(pid)) yield return w;
        }
    }

    private ConditionBase LabelCondition(UIA3Automation automation, Config cfg)
    {
        var cf = automation.ConditionFactory;
        var names = cfg.ClickLabels.Concat(cfg.NeverClickLabels)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => (ConditionBase)cf.ByName(s.Trim(), PropertyConditionFlags.IgnoreCase))
            .ToArray();
        return names.Length == 1 ? names[0] : new OrCondition(names);
    }

    private void Tick(UIA3Automation automation, Config cfg)
    {
        var now = DateTime.Now;
        var seen = new HashSet<string>();
        var condition = LabelCondition(automation, cfg);
        var paused = _isPaused();

        foreach (var window in VsCodeWindows(automation, cfg))
        {
            AutomationElement[] found;
            try { found = window.FindAll(TreeScope.Descendants, condition); }
            catch { continue; }

            foreach (var el in found)
            {
                try { HandleCandidate(automation, cfg, el, now, paused, seen); }
                catch (Exception ex) { _log.Write("Skipped a button that changed while reading it: " + ex.Message); }
            }
        }

        // Forget prompts that are gone (answered by you, by us, or cancelled).
        foreach (var key in _prompts.Keys.Where(k => !seen.Contains(k)).ToList())
            _prompts.Remove(key);
    }

    private void HandleCandidate(UIA3Automation automation, Config cfg, AutomationElement el, DateTime now, bool paused, HashSet<string> seen)
    {
        var ct = el.ControlType;
        if (ct != ControlType.Button && ct != ControlType.SplitButton) return;
        if (el.IsOffscreen || !el.IsEnabled) return;

        var label = el.Name?.Trim() ?? "";
        if (!Rules.IsClickLabel(cfg, label)) return; // e.g. "Always Allow": never pressed, and not the prompt's main button

        var key = string.Join(".", el.Properties.RuntimeId.ValueOrDefault ?? Array.Empty<int>());
        if (key.Length == 0) key = label + "@" + el.BoundingRectangle;
        seen.Add(key);

        if (!_prompts.TryGetValue(key, out var st))
        {
            var ancestors = AncestorNames(automation, el).ToList();
            var context = ContextText(automation, el, cfg.ContextLevelsUp);
            st = new PromptState
            {
                Key = key,
                Label = label,
                Summary = Summarize(context),
                FirstSeen = now,
                OutsideChat = !Rules.IsInsideAllowedArea(cfg, ancestors),
                DenyReason = Rules.FirstDenyMatch(cfg, context),
            };
            _prompts[key] = st;

            if (st.OutsideChat)
            {
                _log.Write($"Ignored a '{label}' button that is not inside the Chat panel. Ancestors: {string.Join(" > ", ancestors.Where(a => !string.IsNullOrEmpty(a)).Take(8))}");
                return;
            }

            _log.Write($"Prompt seen: '{label}'. Text: {st.Summary}" + (st.DenyReason is null ? "" : $" | deny pattern matched: {st.DenyReason}"));
            AlertFor(cfg, st, paused, now);
            return;
        }

        if (st.OutsideChat || st.Clicked) return;

        var willClick = cfg.Mode == ClickMode.AutoClick && !paused && st.DenyReason is null;
        if (willClick && (now - st.FirstSeen).TotalSeconds >= cfg.ClickDelaySeconds)
        {
            // Re-check right before pressing: the pause hotkey may have been hit during the delay.
            if (_isPaused() || _getConfig().Mode != ClickMode.AutoClick) return;
            if (Press(el, cfg))
            {
                st.Clicked = true;
                _log.Write($"CLICKED '{label}'. Text: {st.Summary}");
            }
            else
            {
                st.DenyReason = "could not press the button";
                _log.Write($"Could not press '{label}' (no Invoke support and mouse fallback is off). Alerting instead.");
                AlertFor(cfg, st, paused, now);
            }
            return;
        }

        if (!willClick && cfg.RemindEverySeconds > 0 && (now - st.LastAlert).TotalSeconds >= cfg.RemindEverySeconds)
            AlertFor(cfg, st, paused, now);
    }

    private void AlertFor(Config cfg, PromptState st, bool paused, DateTime now)
    {
        st.LastAlert = now;
        if (cfg.PlaySound) System.Media.SystemSounds.Exclamation.Play();
        if (!cfg.ShowNotification) return;

        string title, body;
        if (st.DenyReason is not null)
        {
            title = "Copilot needs you: not auto-approving";
            body = $"Matched a risky pattern ({st.DenyReason}). {st.Summary}";
        }
        else if (cfg.Mode == ClickMode.AlertOnly || paused)
        {
            title = "Copilot is waiting for permission";
            body = st.Summary;
        }
        else
        {
            title = $"Approving in {cfg.ClickDelaySeconds}s ({cfg.PauseHotkey} to pause)";
            body = st.Summary;
        }
        Alert?.Invoke(title, body);
    }

    private static bool Press(AutomationElement el, Config cfg)
    {
        if (el.Patterns.Invoke.IsSupported)
        {
            el.Patterns.Invoke.Pattern.Invoke();
            return true;
        }
        if (cfg.AllowMouseClickFallback)
        {
            el.Click(true);
            return true;
        }
        return false;
    }

    private static IEnumerable<string?> AncestorNames(UIA3Automation automation, AutomationElement el)
    {
        var walker = automation.TreeWalkerFactory.GetRawViewWalker();
        var cur = el;
        for (var i = 0; i < 60; i++)
        {
            var parent = walker.GetParent(cur);
            if (parent is null) yield break;
            string? name;
            try { name = parent.Name; } catch { name = null; }
            yield return name;
            cur = parent;
        }
    }

    private static string ContextText(UIA3Automation automation, AutomationElement el, int levelsUp)
    {
        var walker = automation.TreeWalkerFactory.GetRawViewWalker();
        var root = el;
        for (var i = 0; i < Math.Max(1, levelsUp); i++)
        {
            var p = walker.GetParent(root);
            if (p is null) break;
            root = p;
        }

        var sb = new StringBuilder();
        var count = 0;
        try
        {
            foreach (var d in root.FindAllDescendants())
            {
                if (++count > 400 || sb.Length > 8000) break;
                try
                {
                    var n = d.Name;
                    if (!string.IsNullOrWhiteSpace(n)) sb.Append(n).Append(' ');
                    if (d.Patterns.Value.IsSupported)
                    {
                        var v = d.Patterns.Value.Pattern.Value.ValueOrDefault;
                        if (!string.IsNullOrWhiteSpace(v)) sb.Append(v).Append(' ');
                    }
                }
                catch { /* element vanished */ }
            }
        }
        catch { /* subtree vanished */ }
        return sb.ToString();
    }

    private static string Summarize(string text)
    {
        var collapsed = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return collapsed.Length <= 180 ? collapsed : collapsed[..180] + "…";
    }

    /// <summary>Writes every VS Code button named like Allow/Continue/Run/Skip, with its ancestor chain, to the log.</summary>
    private void Scan(UIA3Automation automation, Config cfg)
    {
        _log.Write("=== Scan start ===");
        var windows = VsCodeWindows(automation, cfg).ToList();
        _log.Write($"VS Code windows found: {windows.Count} (process names: {string.Join(", ", cfg.ProcessNames)})");
        foreach (var w in windows)
        {
            AutomationElement[] all;
            try { all = w.FindAllDescendants(); } catch (Exception ex) { _log.Write("  Could not read window: " + ex.Message); continue; }
            _log.Write($"Window '{w.Name}': {all.Length} accessible elements.");
            if (all.Length < 50)
                _log.Write("  Very few elements. VS Code is probably not exposing its accessibility tree. See README: set \"editor.accessibilitySupport\": \"on\" and restart VS Code.");

            foreach (var el in all)
            {
                string name;
                try { name = el.Name ?? ""; } catch { continue; }
                if (!(name.Contains("Allow", StringComparison.OrdinalIgnoreCase) ||
                      name.Contains("Continue", StringComparison.OrdinalIgnoreCase) ||
                      name.Contains("Skip", StringComparison.OrdinalIgnoreCase) ||
                      name.Equals("Run", StringComparison.OrdinalIgnoreCase)))
                    continue;
                var chain = AncestorNames(automation, el).Where(a => !string.IsNullOrEmpty(a)).Take(10);
                _log.Write($"  [{el.ControlType}] '{name}' enabled={el.IsEnabled} invoke={el.Patterns.Invoke.IsSupported} " +
                           $"clickLabel={Rules.IsClickLabel(cfg, name)} insideChat={Rules.IsInsideAllowedArea(cfg, AncestorNames(automation, el))} " +
                           $"ancestors: {string.Join(" > ", chain)}");
            }
        }
        _log.Write("=== Scan end ===");
    }

    public void Dispose()
    {
        _stop = true;
        _thread?.Join(2000);
    }
}
