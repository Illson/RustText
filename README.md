[Русский](README.ru.md)

# RustText — Portable Text Editor & Large Log Viewer for Windows

[![GitHub release downloads](https://img.shields.io/github/downloads/Illson/RustText/total?label=release%20downloads)](https://github.com/Illson/RustText/releases)
[![Latest stable release](https://img.shields.io/github/v/release/Illson/RustText?label=release)](https://github.com/Illson/RustText/releases/latest)
![License: not declared](https://img.shields.io/badge/license-not%20declared-lightgrey)
[![Portable EXE size](https://img.shields.io/endpoint?url=https%3A%2F%2Fillson.github.io%2FRustText%2Fdownload%2Fsize.json)](https://illson.github.io/RustText/download/rusttext.exe)

RustText is a portable Windows x64 editor built with C#, .NET, and Avalonia. Use multiple cursors to edit text, recover unsaved tabs from local draft history, and open multi-gigabyte logs in a viewer that reads one page at a time. Opening, paging, and jumping to the end have been [verified on a 20 GiB log](docs/verification.md#регрессии-паритета-rusttext-022).

**[Download rusttext.exe for Windows x64](https://illson.github.io/RustText/download/rusttext.exe)** · [Download ZIP](https://github.com/Illson/RustText/releases/latest/download/RustText.NET-win-x64.zip) · [Release notes](https://github.com/Illson/RustText/releases/latest) · [Website](https://illson.github.io/RustText/)

Run the EXE directly, or extract it from the ZIP first. No installer or separate .NET runtime is required.

Open **Tools → Settings… → Updates** to compare your installed version with the latest stable Windows release, check again, or read the release history. The installed version is also listed under **Tools → Updates**.

In the update dialog, choose **Later** or **Download and restart**. In narrow windows, the session reminder appears above both buttons.

RustText tries the Keep2Space mirror when GitHub is unavailable. You can turn it off in **Tools → Settings… → Updates**. The updater verifies the mirror's signed release metadata or uses the known GitHub release digest. For a manual download, choose **Tools → Updates → Download manually from GitHub**. On the [latest release page](https://github.com/Illson/RustText/releases/latest), download `RustText.NET-win-x64.zip` under **Assets**. Save your work and close RustText before replacing `rusttext.exe`.

RustText follows the Windows display language and falls back to English. Choose **Tools → Settings… → Editor → Interface language** to switch immediately in all windows. **Save** keeps the choice and **Cancel** restores the previous language. All 8 language options are built into the EXE.

The built-in workspace appears as **Default · RustText** in English. Names you give your own workspaces stay the same when you switch languages.

To move a tab and its unsaved edits, right-click the tab and choose **Workspaces → Move to “…”**. The current workspace stays open.

**Tools → Statistics…** lets you count characters typed, copied and pasted, and see how many files you opened by type. Collection is off by default. Only totals are stored locally, without text, file names or paths. You can stop collecting or reset the totals in the same dialog.

![RustText in the Vice City theme, with a folded JSON object, syntax highlighting, and a minimap](docs/images/editor.png)

Choose **Theme → Astra** for blue accents or click the planet button next to **Astra** for the gold Saturn theme. A few stars twinkle slowly above the tabs, with an occasional shooting star. The editor keeps a solid background.

## See it in action

| Edit with multiple cursors | Read a 10 GiB log |
| --- | --- |
| ![Press Ctrl+D to select three occurrences of the same word, then replace them together](docs/images/multi-cursor.gif) | ![Open a synthetic 10 GiB log in log mode, then jump to the last records](docs/images/large-log.gif) |
| Add the next match with `Ctrl+D` and type once. | Open in log mode to read one page at a time. |

## What you can do

- **Edit text:** multiple cursors, column selection, split views, a minimap, regex find and replace, and paged editing for large text files.
- **Read and edit Markdown.** Click `</>` on the tab to preview the current text, including unsaved edits. Each code block has a Copy button in its upper-right corner. Click the eye to return to the source, or right-click the tab and toggle **Markdown preview**. RustText also recognizes Markdown in pasted notes and `.txt` files. Oversized previews show a message and leave the source available.
- **Search terminal output.** In CMD or PowerShell, press `Ctrl+F` to find text and `F3` or `Shift+F3` to move between matches.
- **Select words.** In the editor, press `Ctrl+Shift+→` to select to the end of a word without trailing spaces or tabs.
- **Inspect a selection.** The bottom-right status bar shows the number of characters and distinct lines selected. In **Tools → Settings… → Editor**, turn on **Show spaces and tabs** to see dots and arrows. Choose **Only in selected text** to hide them outside the selection.
- **Resize search results.** In the editor or log viewer, drag the top edge of the search panel. Double-click the edge to restore automatic sizing. If space is tight, scroll the search controls to reach the other commands.
- **Find files and reuse searches.** The home page searches recent and closed files by extension and text content. The editor and log viewer keep search history, including typed and pasted queries. Filter it by the current file or untitled tab.
- **Keep workspaces and unsaved tabs.** Restore layout and drafts, reopen closed notes, and compare or restore local file versions. Right-click a file's editor tab and choose **File versions…** to see its local snapshots. Each row shows the lines added or removed since the preceding snapshot.
- **Control file versions.** Turn off **Save file versions** under **Tools → Settings… → Files and versions**, or uncheck **Save versions of this file** on a tab’s context menu. The same settings page lists excluded paths. Existing snapshots remain available.
- **Save protected Windows files.** If Windows denies a save, approve UAC to save the document or log page while keeping the other tabs open. Configure file associations in **Tools → Settings… → Files and versions**.
- **Investigate large logs:** search across pages, filter by severity, jump by time or position, and follow new lines across log rotation. A `+` marks page-relative numbers until file line numbers are known. For logs of 128 MiB or more, start indexing on demand. RustText can reuse a saved index when Windows confirms the file version.
- **Run terminal commands.** Paste a multiline PowerShell script and press `Enter` to run it as a single block. Commands are highlighted above their output. Use `↑` and `↓` to recall commands or open **Command history** below the input to search, preview, copy, insert or rerun a saved command. Tabs running the same shell in one window share new history entries. Rerunning keeps your draft. After CMD starts an external process, direct reruns are disabled for the rest of that session. If CMD or PowerShell cannot confirm that it is ready, use **Insert** and check the prompt before pressing `Enter`. Press `Ctrl+Enter` to skip history. **Run as administrator** accepts multiline PowerShell and CMD input. Long PowerShell and elevated commands show an activity bar and elapsed time. Scroll up to pause automatic scrolling or select **End** to follow new output.
- **Edit scripts.** PowerShell, Bash, CMD, Python, JavaScript, and HTML syntax colors follow the active theme. Files without a RustText syntax palette open as plain text. If highlighting takes more than three seconds, choose **Wait** or **Open without highlighting**. You can keep editing either way.
- **Work with JSON and JSON Lines:** highlighting, folding, validation, and formatting for JSON, JSONC, and JSONL/NDJSON.
- **Generate lines.** Resize the template editor to see more text. Long lines wrap on screen without adding line breaks to the output. Use the buttons below the template to insert a counter, GUID, or random string at the cursor or replace a selection.
- **Check proxies and find local port owners:** test HTTP, HTTPS, and SOCKS5 proxies; find the process that owns a TCP or UDP port. Compare lists or deduplicate lines in the same app.

## Guides

- [A Sublime Text or Notepad++ alternative for Windows](https://illson.github.io/RustText/sublime-text-alternative-windows/)
- [Open and filter 10–20 GB log files on Windows](https://illson.github.io/RustText/open-large-log-files-windows/)
- [Built-in proxy checker and local port finder](https://illson.github.io/RustText/built-in-proxy-checker-port-finder/). Enable **Check region** before testing proxies. You can then copy working proxies from a single region and select **Include region** to add it as a second column.
- [User guide (Russian)](docs/user-guide.md) · [Report an issue](https://github.com/Illson/RustText/issues)

## Build from source

Install the .NET 11 SDK and Git. The build applies a [local layout patch to AvaloniaEdit 12.0.0](src/AvaloniaEdit/README.md). For a Windows x64 Native AOT publish, install the Visual Studio **Desktop development with C++** workload and a Windows SDK. Run from the repository root:

```powershell
dotnet run --project src/RustText -- 'C:\logs\example.log'
dotnet build RustText.slnx
dotnet test RustText.slnx
dotnet publish src/RustText/RustText.csproj -c Release -r win-x64
```

On Windows x64, `tools/Test-RustText.ps1` builds the solution once and runs the full test suite in parallel shards. Use `-NoBuild`, `-Configuration`, `-Shards`, and `-Filter` for repeated or targeted runs; `dotnet test RustText.slnx` remains the baseline sequential check.

To replay the two [editor state regressions](docs/editor-transitions.md) before and after each fix, run `powershell.exe -NoProfile -File tools/Replay-EditorTransitions.ps1` in a full clone. This checks expected failures in temporary exports, not in your checkout.

For optimization work, start with `pwsh -NoProfile -File tools/Measure-RustTextPerformance.ps1 -Extended -Smoke -Iterations 2`. The [paired comparison guide](docs/performance.md) covers full runs, independent confirmation and `-ReleaseCheck` against a stable tag. Full GUI runs create a 10 GiB log.

The Native AOT build produces `src/RustText/bin/Release/net11.0/win-x64/publish/rusttext.exe`. Windows CI also publishes a preview EXE as an artifact for successful branch builds.

[Development workflow (Russian)](docs/development.md) · [Performance tests and results (Russian)](docs/performance.md) · [Original Rust implementation](archive/README.md)
