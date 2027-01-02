# AGENTS.md

Instructions for AI coding agents, and people using one, who want to open a pull request.
`README.md` explains what IceBridge does and how to build it. Read it first.

## What must stay true

- **One exe, nothing to install.** No NuGet packages, no extra DLLs, no installer, no runtime
  newer than the .NET Framework 4.8 that ships with Windows.
- **One source file.** The program is `icebridge.cs`. Do not split it up or add a project file.
- **Builds with the compiler in Windows.** That is `csc.exe` from
  `C:\Windows\Microsoft.NET\Framework64\v4.0.30319`, which implements C# 5. String interpolation,
  `?.`, `nameof`, expression-bodied members, `out var`, and `await` inside `catch` or `finally`
  do not compile.
- **usbipd.exe does the work.** Every device action runs `usbipd.exe` and logs the command line
  and its output. Do not talk to the usbipd service, its registry keys or its drivers directly.
- **The device list comes from `usbipd state`.** It is JSON. Do not parse the `usbipd list` table.
- **Never start a WSL distribution.** Only run `wsl.exe -d <name>` for a distribution that
  `wsl -l --running` already lists. A bare `wsl.exe -e ...` starts the default distribution.
- **Settings stay readable.** `%APPDATA%\IceBridge\settings.txt` is `key=value` lines. Unknown
  keys are ignored on load. Do not rename or repurpose an existing key.

## Devices are somebody's bench

Bind, unbind, attach and detach change real hardware state. A forced bind takes a device away
from Windows. A device may be in the middle of a firmware flash.

- Do not run device actions on a machine without the owner's explicit go-ahead. This includes
  pressing buttons in a build you started.
- Check your change with `./build.sh test`. `IceBridge-test.exe` starts without administrator
  rights and never acts on devices by itself. Keep it that way: any new automatic action must
  honour the `testBuild` flag.
- `IceBridge-test.exe --dump` prints the parsed device list and the WSL view without a window.
  Use it for anything that touches parsing or naming.
- Automatic actions must be conservative. When IceBridge cannot tell which device is at fault,
  it logs and does nothing. Do not add a recycle that can hit a working device.

## User interface rules

- **Dark only.** Take colours from the `Col...` constants at the top of `MainForm`. Do not use
  system colours or add a stock control without styling it.
- **Scale every pixel value with `Px()`.** The app is DPI aware and does its own scaling. A bare
  pixel number is wrong on a high-DPI display.
- **Use the existing pieces:** `DarkButton`, `DarkGroup`, `SetupButton`, `SetupCheck` and
  `WithHeader`.
- **Every button and option gets hover help.** The first line is the title. Then comes a plain
  explanation, and the usbipd commands if it runs any.
- **All action buttons look the same.** Enabled or greyed out is the only difference. Do not add
  accent colours.
- **Log lines are coloured by `LineColour`.** Phrase a new message so that it lands in the right
  class, or extend `LineColour`. Every command logs `ok` or `failed ( exit code n )`.
- **The window must work at its minimum size.** Nothing may be clipped. Check a new control at
  100 % and at a high scaling such as 250 %, and in both the two-column and three-column layout.

## Code style

- Match the file: 4 spaces, opening brace on the same line, explicit types, no `var`.
- Keep comments short and direct, usually one line. A comment says what the code cannot, such as
  why something is deliberately absent. Do not restate the code or paste pull request text.
- Keep existing comments when you move or touch code.
- Do not reformat code outside your change.
- Fix compiler warnings. Do not suppress them.

## Pull requests

- One change per pull request. Split when a reviewer asks.
- Do not commit `IceBridge.exe` or `IceBridge-test.exe`.
- Update `README.md` when behaviour, buttons, options or the build change.
- Add a line to `CHANGELOG.md` under `[unreleased]` for a change a user or builder notices:
  `- Fixed <thing> - <what is different now> (@yourname)`, with `Added`, `Changed`, `Fixed` or
  `Removed` first.
- Structure the description in these sections:
  - **Problem:** what is wrong or missing today, with a concrete symptom or log excerpt.
  - **Change:** what you did and why this approach.
  - **Behaviour change:** anything a user sees differently, in its own section.
  - **Testing:** what you ran, and what you did not. Name the Windows version, the usbipd-win
    version, the display scaling and the devices. State plainly which device actions were
    exercised on real hardware and which were only compiled.
- Put this checklist in the description:

```
- [ ] Builds without warnings with the Windows csc.exe (./build.sh)
- [ ] Checked with ./build.sh test, and --dump if parsing or naming changed
- [ ] No new dependency, file or runtime requirement
- [ ] New pixel values go through Px(), new colours through the Col constants
- [ ] New buttons and options have hover help
- [ ] Automatic actions honour testBuild and stay conservative
- [ ] README.md updated if behaviour or the build changed
- [ ] CHANGELOG.md line added under [unreleased]
- [ ] Testing section says what was and was not run on real devices
```

## Commit attribution

If an AI agent wrote or materially contributed to a commit, say so with a trailer, the same way
you would credit a human co-author:

```
Co-Authored-By: <agent/model name> <noreply@anthropic.com>
```
