# Read Aloud desktop companion (Windows, 1.6)

A separate Windows tray application for Chat, Work and Codex surfaces. It sends detected assistant answers to the existing offline Read Aloud worker. No API key or additional speech engine is needed.

## Run

Download `codex-read-aloud-1.6.14.zip` from the [GitHub release](https://github.com/neuronsarealsocool/codex-read-aloud/releases/tag/v1.6.14), extract it, and double-click **Install-Companion.cmd**. Close an existing companion before updating. This copies the executable and required reader scripts into `%LOCALAPPDATA%\CodexReadAloud\companion`, creates a desktop shortcut, and opens the controls. You can delete the extracted download afterward. The executable is unsigned; building from source is also supported.

From a repository clone:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File companion/build.ps1 -Test
powershell.exe -NoProfile -ExecutionPolicy Bypass -File companion/start.ps1
```

Requires Windows with .NET Framework 4.5 or later (normally included in Windows 10/11) and Windows PowerShell. Optional Kokoro uses the same existing installation under LocalAppData. There is no automatic startup registration.

For a local installation and desktop shortcut from source, run `companion/install.ps1`. `-ReaderPath <path>` can select scripts from an installed plugin; the helper copies the dependencies into the companion's directory. `-Paused` creates a shortcut with watching initially disabled. This helper does not add anything to Windows startup.

Keep Codex or ChatGPT in the foreground and request a new answer. Detection uses Windows accessibility metadata, recognises explicit assistant message IDs or English role headings, waits for a Stop-generating control to disappear, then waits 0.75 seconds for text to settle (1.5 seconds for Dot-labelled answers or five seconds otherwise when no generation-end signal was observed). The first observation in each recognised window/title context is a baseline and does not speak old history. Unrecognised layouts produce a visible status and stay silent.

**The initial user reports that companion playback works.** This is still an experimental feature: individual Chat / Work / Codex layouts have not all been independently verified. Accessible labels differ by app release and language. Missing accessibility roles, virtualised history, changing chat titles or a missed generation indicator can prevent detection or lead to premature playback after a long streaming pause. It does not monitor browser tabs or background/minimised chats.

Controls include Read clipboard, Stop, Auto on/off, speed and voice buttons. Read clipboard is manual: copy an answer first; it enables speech and reads only on the button click. The companion never changes the clipboard. Minimise or click X to hide the controls in the system tray. Double-click the tray icon to restore them, or right-click and choose Exit to quit. Add --tray to the Windows Startup shortcut arguments for a hidden launch at sign-in. Exit does not turn off the separate plugin hook or cancel already queued speech; use Stop for that.

`--reader <absolute-path>` selects an installed reader. `--paused` starts with accessibility watching disabled; click Auto on to begin. The watch checkbox controls companion detection; Auto on/off also controls the shared reader setting.

Only the foreground Codex/ChatGPT process window is read, with bounded traversal. No screenshots, simulated input, network calls or transcript-file access are used. Detected text goes through JSON stdin to the existing reader, with its usual temporary speech-request files. A digest-only receipt coordinates companion and hook playback to suppress matching replies from the other source for 30 seconds. This can also suppress an identical independent reply during that short window; it is a deliberate duplicate-prevention tradeoff.

## Validation

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File companion/build.ps1 -Test
powershell.exe -NoProfile -ExecutionPolicy Bypass -File companion/test-reader-bridge.ps1
powershell.exe -NoProfile -ExecutionPolicy Bypass -File plugins/read-aloud/scripts/test-reader.ps1
```

Fixture tests cover startup/history suppression, generation settling, repeated identical replies, Stop suppression, assistant container/heading selection and refusal to read unlabelled window text. Bridge tests use isolated muted Windows settings, check duplicate suppression in both directions, JSON/Unicode input and automatic-off behaviour. They do not inspect a live app.

### Fast start (1.6.14)
The Fast start checkbox is enabled on launch and uses a one-second fallback regardless of assistant heading. Uncheck it for the conservative fallback described above. Recognised active generation still blocks playback. Without a recognised generation control, pauses longer than one second can trigger speech before completion. Timing-only diagnostics (no answer text, titles or message identifiers) are rotated at roughly 1 MB with one previous file retained in LocalAppData/CodexReadAloud/companion-timing.jsonl; reader_dispatch measures queue submission, not audible sound onset.

Windows accessibility properties are retrieved in batches. While a Dot answer settles, the companion refreshes its message group and checks generation buttons. The targeted timing flag identifies these checks. Full scans resume after delivery or cache expiry.

Based on 1.6.6. Dot groups can stay cached during generation for four seconds before a full refresh. When the heading disappears, recovery requires live matching text with at least 12 previous characters in the same group and window. Missing or replaced groups can still interrupt detection.

If the message group changes, full scans can continue tracking a reply in the same window and title while its first 12 or more previously seen characters and all following previously seen text still match after whitespace normalization. The recovery window lasts 12 seconds from the last Dot label or matching text growth. Recovered replies ignore a plain Stop button, so a long streaming pause could cause early speech. Explicit generation controls continue to block playback. The recovered timing flag indicates this path.

The reader records queued and suppressed cross-source duplicate requests in a capped reader-timing.jsonl alongside settings. Dot-tagged hook requests appear as dot-hook. Other modes are recorded by name. No answer text or turn identifiers are included. Update both the plugin reader and companion to trace both paths.

Completion detection uses response actions such as Good response after the latest message, with 400 ms of stable text. Explicit generation controls block playback. A plain Stop alone cannot block a Dot-labelled or recovered answer indefinitely. Without actions, that case waits one second in Fast start or three seconds otherwise. Pauses can still lead to early playback. Timing records include actions and plainStop flags.

The foreground reader first checks Windows TextPattern visible ranges for a user turn, Dot heading and generation or response marker in one range. It falls back to the accessibility tree when those boundaries are missing. Separate heading and body groups require a response footer for the wrapped fallback. The document and route fields in the timing log record which path was available without storing reply text. Unsupported layouts, cropped responses, or missing labels can still prevent reading. Use Read clipboard in those cases.
