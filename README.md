# Copilot Allow Clicker

A small Windows tray app that watches VS Code for GitHub Copilot's tool permission prompts.
When one appears it **alerts you** (sound + Windows notification) and, in auto-click mode,
**presses "Allow Once" after a short delay** so the agent doesn't sit idle while you're away.

It reads VS Code through Windows UI Automation (the accessibility API). It doesn't inject
anything into VS Code, read your files, or talk to the network.

> **Read "Risks" before you run it.** An auto-clicker approves things you haven't read.

## What it does

- Watches every `Code.exe` / `Code - Insiders.exe` window about once a second.
- Looks for a button named exactly **Allow Once**, **Allow** or **Continue** inside the **Chat** panel.
- Never presses **Always Allow**, **In this Session**, **Allow Outside Sandbox** or **Allow all**.
- Reads the prompt's text (for example the terminal command) and checks it against a **deny list**
  (`rm`, `del`, `Remove-Item`, `git push`, `--force`, `git reset --hard`, `curl`, `iwr`, `kill`, `format`, ...).
  If it matches, it **only alerts** and reminds you every 30 s until you answer.
- Otherwise it shows *"Approving in 4s (Ctrl+Alt+P to pause)"*, waits, checks you haven't paused, then presses the button.
- Logs every prompt and every click to `%LOCALAPPDATA%\CopilotAllowClicker\log.txt`.

Tray menu: pause/resume, auto-click or alert-only mode, scan, open log, open/reload config, exit.
**Ctrl+Alt+P** (or double-clicking the tray icon) pauses and resumes from anywhere. While paused you still get alerts.

## Get it

**Option A: download the built .exe**

1. Open the repo's **Actions** tab, click the latest green **build** run.
2. Download the **CopilotAllowClicker-win-x64** artifact and unzip it to a folder, for example `C:\Tools\CopilotAllowClicker`.
3. Run `CopilotAllowClicker.exe`. It's self-contained, so no .NET install is needed.
   Windows SmartScreen may warn because the exe isn't signed: **More info > Run anyway**.

**Option B: build it yourself** (needs the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0))

```powershell
git clone <this repo>
cd copilot-allow-clicker
dotnet test tests/CopilotAllowClicker.Tests/CopilotAllowClicker.Tests.csproj
dotnet publish src/CopilotAllowClicker/CopilotAllowClicker.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish
.\publish\CopilotAllowClicker.exe
```

Command-line switches: `--alert-only` (start in alert-only mode), `--paused` (start paused).

To start it with Windows: press `Win+R`, type `shell:startup`, and put a shortcut to the exe in that folder.

## First run: check it can see Copilot's buttons

VS Code's Chat panel is part of an Electron (Chromium) window, so whether the buttons are visible to
UI Automation depends on Chromium exposing its accessibility tree. Test this once:

1. Start the app in alert-only mode: `CopilotAllowClicker.exe --alert-only`.
2. In VS Code, ask Copilot (agent mode, **Manual permissions**) to do something that needs approval,
   for example *"run `dotnet --info` in the terminal"*. Leave the prompt open.
3. Tray icon > **Scan VS Code now**. The log opens after a few seconds.

What to look for in the log:

| Log says | Meaning | Fix |
|---|---|---|
| `[Button] 'Allow Once' ... clickLabel=True insideChat=True` | Everything works | Switch to auto-click mode |
| `Very few elements` | VS Code isn't exposing its accessibility tree | See below |
| `clickLabel=False` for the button you want | The label changed in your VS Code version | Add the exact name to `ClickLabels` |
| `insideChat=False` | The "Chat" ancestor check doesn't match your layout | Add a word from the `ancestors:` list to `RequireAncestorNameContains`, or set it to `[]` |

**If it sees very few elements**, make VS Code expose its accessibility tree, then restart VS Code and scan again:

- Easiest: start VS Code with `code --force-renderer-accessibility` (you can add this to your VS Code shortcut's target).
- Or set `"editor.accessibilitySupport": "on"` in VS Code settings. This also switches the editor to
  screen-reader-optimised mode, which changes a few editor behaviours, so try the flag first.

If the button is found but can't be pressed (`invoke=False`), you can set `"AllowMouseClickFallback": true`.
That moves your real mouse to click, so it only works when the VS Code window is visible.

## Configuration

`config.json` is created next to the exe on first run (copied from `config.example.json`, which has comments
for every field). Edit it, then use **Reload config** in the tray menu.

Useful knobs:

- `Mode`: `"AutoClick"` or `"AlertOnly"`.
- `ClickDelaySeconds`: time between the alert and the click (default 4). Set it higher if you want a chance to look.
- `DenyPatterns`: case-insensitive regexes. Add anything you always want to approve yourself.
- `ClickLabels` / `NeverClickLabels`: exact button names.
- `RequireAncestorNameContains`: keeps it inside the Chat panel (default `["Chat"]`).
- `PauseHotkey`: e.g. `"Ctrl+Alt+P"`, `"Ctrl+Shift+F9"`.

## The alert on its own (no clicking)

If you only want to notice prompts faster, you don't need the clicker at all. VS Code has this built in.
Paste [`vscode/alert-settings.jsonc`](vscode/alert-settings.jsonc) into your user settings:

```jsonc
"accessibility.signals.chatUserActionRequired": { "sound": "on", "announcement": "auto" },
"chat.notifyWindowOnConfirmation": "always"
```

The first plays a sound whenever chat needs you, the second shows a Windows notification.
You can also run this app with `--alert-only` for a louder, repeating reminder.

About Copilot hooks: VS Code's agent hooks (`.github/hooks/*.json`) support events like `preToolUse` and
`postToolUse`, but VS Code's docs don't list an event for "a permission prompt is waiting", and `preToolUse`
fires for every tool call, including ones that need no approval. So the settings above are the reliable alert.

## Safer built-in alternatives

Before relying on a clicker, consider what VS Code already offers (see
[Manage approvals and permissions](https://code.visualstudio.com/docs/agents/run/approvals)):

- **Assisted permissions** in Copilot's permission picker: a reviewer approves routine actions and only asks you about risky ones.
- `chat.tools.terminal.autoApprove`: rules that auto-approve terminal commands you trust (e.g. `"npm test": true`)
  while still asking for others. VS Code's default rules always ask before `rm`, `del`, `curl`, `kill` and similar.
- **Always Allow** / **In this Session** on a prompt: approve a specific tool once and stop being asked.
- `chat.tools.global.autoApprove` / **Allow all**: approve everything. VS Code warns this turns off important safeguards.

## Risks

- **It approves actions you haven't read.** The deny list is a keyword filter, not a security boundary.
  A harmful command can be written in a way no pattern catches (a script file, an alias, a renamed tool).
  An agent reading a malicious web page or repo file could be steered into running something bad,
  and this app would approve it.
- It only presses single-call approvals, never "always" options, and it logs everything, so check the log.
- Use the delay and the pause hotkey. Pause it when you're working with anything sensitive.
- If you use a work laptop, check your employer's rules before running auto-approval tools on it.

## What has been tested

- The rule logic (labels, Chat check, deny patterns, hotkey parsing, config defaults) has unit tests that run in CI.
- The app compiles and CI builds the Windows exe.
- The UI Automation part (finding and pressing the button inside VS Code) **has not been tested on a real
  Windows machine** yet. Use the scan steps above the first time.

## Project layout

```
src/CopilotAllowClicker/   Tray app (.NET 8, WinForms, FlaUI UIA3)
  Rules.cs                 Config + pure decision logic (unit-tested)
  Watcher.cs               UI Automation polling, alerts, clicking, scan
  TrayApp.cs               Tray icon, menu, hotkey, notifications
tests/                     xUnit tests for Rules.cs
vscode/alert-settings.jsonc  VS Code's built-in alert settings
config.example.json        All settings with comments
```

## License

MIT
