# Nodwell

_A quiet nod for Copilot: alerts you when it is waiting, and approves routine steps for you._

A PowerShell script that watches VS Code for GitHub Copilot's tool permission prompts.
When one appears it **alerts you** (sound + Windows notification) and, in auto-click mode,
**presses "Allow Once" after a short delay** so the agent doesn't sit idle while you're away.

It's a plain `.ps1` script: **no .exe, nothing to install, nothing compiled.** It uses Windows UI Automation
(the accessibility API built into Windows) through Windows PowerShell, which every Windows 10/11 PC has.
It doesn't inject anything into VS Code, read your files, or use the network.

> **Read "Risks" before you run it.** Auto-approving means approving things you haven't read.

## Run it

1. Download the repo (**Code > Download ZIP**, or `git clone`) and unzip it, for example to `C:\Tools\nodwell`.
2. Open PowerShell in that folder and start it in **alert-only mode** first:

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\Nodwell.ps1 -AlertOnly
   ```

3. Once the scan below shows it can see Copilot's buttons, run it with auto-click:

   ```powershell
   powershell -NoProfile -ExecutionPolicy Bypass -File .\Nodwell.ps1
   ```

`-ExecutionPolicy Bypass` applies only to that one PowerShell process; it doesn't change your system's policy.
If PowerShell says the execution policy is set by **Group Policy**, your organisation has locked scripts down
and only your IT team can change that.

Options:

| Option | What it does |
|---|---|
| `-AlertOnly` | Never press anything, just alert |
| `-Paused` | Start paused (alerts only until you resume) |
| `-DelaySeconds 6` | Seconds between the alert and the click (default 4) |
| `-ScanOnce` | Write a diagnostic scan of VS Code's buttons to the log, then exit |
| `-ConfigPath file.json` | Use a different settings file |

While it runs:

- **In the PowerShell window:** `P` pause/resume, `A` switch auto-click / alert-only, `S` scan, `Q` quit.
- **Tray icon (shield):** right-click for the same menu plus **Open log**; double-click to pause/resume.
- Keep the PowerShell window open (you can minimise it). Closing it stops Nodwell.
- Log: `%LOCALAPPDATA%\Nodwell\log.txt`

## What it does

- Checks every `Code.exe` / `Code - Insiders.exe` window about once a second.
- Looks for a button named exactly **Allow Once**, **Allow** or **Continue** inside the **Chat** panel.
- Never presses **Always Allow**, **In this Session**, **Allow Outside Sandbox** or **Allow all**.
- Reads the prompt's text (for example the terminal command) and checks it against a list of risky patterns
  (`rm`, `del`, `Remove-Item`, `git push`, `--force`, `git reset --hard`, `curl`, `iwr`, `kill`, `format`, ...).
  If one matches, it **only alerts**, and reminds you every 30 seconds until you answer.
- Otherwise it shows *"Approving in 4s"*, waits, checks you haven't paused, then presses the button.
- Logs every prompt and every click.

## First run: check it can see Copilot's buttons

VS Code's Chat panel lives inside an Electron (Chromium) window, so whether Windows can see its buttons depends
on Chromium exposing its accessibility tree. Test this once:

1. Start the script with `-AlertOnly`.
2. In VS Code, ask Copilot (agent mode, **Manual permissions**) to do something that needs approval,
   for example *"run `dotnet --info` in the terminal"*. Leave the prompt open.
3. Press `S` in the PowerShell window. The scan prints to the window and the log opens in Notepad.

| The scan says | Meaning | Fix |
|---|---|---|
| `'Allow Once' ... clickLabel=True insideChat=True` | Everything works | Run without `-AlertOnly` |
| `Very few elements` | VS Code isn't exposing its accessibility tree | See below |
| `clickLabel=False` for the button you want | The label changed in your VS Code version | Add the exact name to `ClickLabels` |
| `insideChat=False` | The "Chat" check doesn't match your layout | Add a word from the `ancestors:` list to `RequireAncestorNameContains`, or set it to `[]` |
| `invoke=False` | The button can't be pressed through accessibility | Use alert-only mode |

**If it sees very few elements**, start VS Code with `code --force-renderer-accessibility`
(you can add this flag to your VS Code shortcut), then scan again. Setting `"editor.accessibilitySupport": "on"`
in VS Code also works, but it switches the editor to screen-reader-optimised mode, so try the flag first.

## Settings

Copy `config.example.json` to `config.json` in the same folder and edit it. Every field has a comment.
The script reads `config.json` when it starts (restart it after changes). Useful ones:

- `Mode`: `"AutoClick"` or `"AlertOnly"`.
- `ClickDelaySeconds`: time between the alert and the click.
- `DenyPatterns`: case-insensitive regexes. Add anything you always want to approve yourself.
- `ClickLabels` / `NeverClickLabels`: exact button names.
- `RequireAncestorNameContains`: keeps it inside the Chat panel (default `["Chat"]`).

## The alert on its own (no clicking)

If you only want to notice prompts faster, VS Code has this built in. Paste
[`vscode/alert-settings.jsonc`](vscode/alert-settings.jsonc) into your user settings:

```jsonc
"accessibility.signals.chatUserActionRequired": { "sound": "on", "announcement": "auto" },
"chat.notifyWindowOnConfirmation": "always"
```

The first plays a sound whenever chat needs you, the second shows a Windows notification.
Running the script with `-AlertOnly` adds a repeating reminder on top.

About Copilot hooks: VS Code's agent hooks (`.github/hooks/*.json`) support events like `preToolUse` and
`postToolUse`, but VS Code's docs don't list an event for "a permission prompt is waiting", and `preToolUse`
fires for every tool call, including ones that need no approval. So the settings above are the reliable alert.

## Safer built-in alternatives

See [Manage approvals and permissions](https://code.visualstudio.com/docs/agents/run/approvals):

- **Assisted permissions** in Copilot's permission picker: a reviewer approves routine actions and only asks you about risky ones.
- `chat.tools.terminal.autoApprove`: rules that auto-approve terminal commands you trust (e.g. `"npm test": true`)
  while still asking for others. VS Code's default rules always ask before `rm`, `del`, `curl`, `kill` and similar.
- **Always Allow** / **In this Session** on a prompt: stop being asked about one specific tool.
- `chat.tools.global.autoApprove` / **Allow all**: approve everything. VS Code warns this turns off important safeguards.

## Risks

- **It approves actions you haven't read.** The risky-pattern list is a keyword filter, not a security boundary.
  A harmful command can be written in a way no pattern catches (a script file, an alias, a renamed tool).
  An agent that reads a malicious web page or repo file could be steered into running something bad,
  and this script would approve it.
- It only presses single-call approvals, never "always" options, and it logs everything, so check the log.
- Use the delay and pause. Pause it when you're working with anything sensitive.
- If you use a work laptop, check your employer's rules before running auto-approval tools on it.

## What has been tested

- The rules (labels, Chat check, risky patterns, settings file) have tests that run on GitHub's Windows machines
  under both Windows PowerShell 5.1 and PowerShell 7.
- A smoke test on GitHub's Windows machines loads UI Automation, creates the tray icon and runs a scan.
- Finding and pressing the button inside a real VS Code window **has not been tested yet**. Use the scan steps
  above the first time.

## Files

```
Nodwell.ps1      The whole app
config.example.json          All settings with comments (copy to config.json)
vscode/alert-settings.jsonc  VS Code's built-in alert settings
tests/ps/Test-Rules.ps1      Rule tests: powershell -ExecutionPolicy Bypass -File tests\ps\Test-Rules.ps1
```

## License

MIT
