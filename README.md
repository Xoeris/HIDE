# HIDE (Horizone IDE)

HIDE, short for Horizone IDE, is a desktop code editor and development suite with an agentic AI assistant, a Language Server client, a Git view,
an integrated terminal, a built-in browser and media viewers, and a document similarity tool. It is written in C# on
Avalonia and .NET 10. The text editor itself is a native C++ engine hosted inside the UI. A companion Android app lives
in `android/`.

The source is public and the license is proprietary: you can read, build and run it for yourself, but you cannot
redistribute it or reuse it. See [License](#license).

> Status: version 1.01.02, in active development. The native editor engine draws with Direct2D and DirectWrite, so it
> runs on Windows only. On Linux and macOS the editor falls back to a plain text surface, and a cross-platform editor
> core is being built in [HLIB](../../../libraries/open-source/HLIB) as `HLIB.CodeEditor`. HIDE does not use that core
> yet. Linux and macOS support below is described as it is in the code, not as a finished port.

## What it can do

| Area | What you can do |
|---|---|
| Editing | Edit code with syntax colouring, gutter, minimap, sticky scope headers, indent guides, multi-cursor editing, folding, split editors, find and replace, and format on save |
| Workspaces | Open folders and multi-root `.code-workspace` files, move, copy, rename and delete files by drag and drop, search across files with include and exclude globs, keep a workspace symbol index, restore the last session |
| Language intelligence | Completion, hover, go to definition and diagnostics from Language Servers, across every root of a workspace |
| AI assistance | Chat with an agent that can read and change files and run commands (asking first for anything destructive), using Ollama, an OpenAI-compatible endpoint, a llama.cpp server or a local GGUF model, with MCP servers, memories and slash commands |
| Source control | Stage files, commit, see branches and status badges in the explorer, across several repositories at once |
| Terminal | Several terminal sessions with split panes, docked in a side bar or the bottom panel, with profiles for PowerShell, CMD, Git Bash and WSL |
| Web development | A live preview tab that detects running local servers and the process behind each port, and a built-in tabbed browser with incognito tabs, named colour-coded tab groups and per-tab mute |
| Viewing files | Images and video (with trimming and export, needs `ffmpeg`), PDF, DOCX and archives open in editor tabs |
| Writing checks | Compare a document with reference files or web results and get a scored similarity report (Dualarity) |
| Customising | Themes (Dark, Light, Deep Blue), keymaps (Xoeris default or VS Code compatible, with two-step chords), dockable panels, extensions that add sidebar panels, a translated interface |
| On a phone | The Android app: browse a project, edit files, sync a workspace, run Python, use a terminal |

How the parts are organized: an Avalonia shell with a docking layout and a command router; an editor surface behind the
`IEditorSurface` interface (native C++ engine on Windows, plain text elsewhere); services for Language Servers, Git, the
terminal and the agent; and the native `HIDEEditorCore` library for text, drawing and effects.

## Contents

- [What it can do](#what-it-can-do)
- [How it is built](#how-it-is-built)
- [The editor](#the-editor)
- [Language servers](#language-servers)
- [The AI assistant](#the-ai-assistant)
- [Dualarity, the similarity analyser](#dualarity-the-similarity-analyser)
- [Extensions, themes and keymaps](#extensions-themes-and-keymaps)
- [Android app](#android-app)
- [Platform support](#platform-support)
- [Building](#building)
- [Configuration and data](#configuration-and-data)
- [License](#license)

## How it is built

```
 Avalonia UI shell (C#, .NET 10): docking, tabs, settings, commands (CommunityToolkit.Mvvm)
      |                                   |
      |  IEditorSurface                   |  managed services
      v                                   v
 NativeEditorHost  or  PlainEditorSurface     LSP client, AI agent, Git, terminal, Dualarity
      |
      v
 HIDEEditorCore (C++, Direct2D / DirectWrite, Windows)
```

The UI talks to the editor only through `IEditorSurface` (text, caret, selection, change events), so the native engine and
the plain fallback are interchangeable. That boundary is also what lets the editor core move to HLIB without rewriting the
shell: HLIB's core owns the text, caret and token logic and hands drawing to the host through three callbacks (draw a
rectangle, draw a text run, measure text).

## The editor

`desktop/core/editor-core` holds `HIDEEditorCore`, about 8,000 lines of C++ in these parts: the document (text buffer,
undo, carets), the view (viewport, selection, folding, search, clipboard and input handling), the renderer, the minimap
renderer, a flat C API for P/Invoke, and the optional pieces described below. The managed side only exchanges plain
values with it (offsets, line numbers, packed colours), so no managed objects cross the boundary.

Features: syntax colouring, gutter, minimap, sticky scope headers, indent guides, whitespace markers and matching bracket
highlight; multi-cursor editing, find and replace, code folding and split editors; drag-to-reorder tabs with preview and
pinned tabs; configurable font, size, tab width, word wrap and format on save. Fonts under `resources/fonts` are loaded by
the editor directly and need no system installation.

Two optional pieces ride along with the editor: an electric-arc effect that animates the AI effort slider (the engine
returns one packed colour per pixel per frame, so the managed side crosses the boundary with a flat array), and the code
that loads and runs a small local model file.

## Language servers

`desktop/Lsp` is a client for the Language Server Protocol: completion, hover, go to definition, diagnostics and
multi-root workspace folders. Servers run as separate processes over standard input and output, one per configured
language (`LspServerConfig`). Because the native editor and LSP both count text in UTF-16 code units, `LspPositionMapper`
only has to do line arithmetic. It can work from a text snapshot as well as from the live editor, which matters when a
rename or a multi-edit format has to convert thousands of positions without a P/Invoke call for each one.

Servers are fetched per platform by `desktop/tools/fetch_language_servers.py`. This tree contains the Windows builds
(`desktop/LanguageServers/win-x64`, `win-arm64`: Node.js, clangd, Pyright, ShellCheck) with their notices in
`THIRD-PARTY-NOTICES.txt`.

## The AI assistant

The assistant is an agent loop, not a chat box. `AgentEngine` runs up to a configured number of steps per request. Each
step sends the conversation to the model, executes any tool calls it asks for, and feeds the results back. The effort
slider chooses an `EffortProfile`: how many steps are allowed, whether to plan before acting, and whether to run a
verification pass at the end. The history is trimmed by turn count and by total characters so a long session does not
overflow the model's context.

- **Tools.** File system, terminal, and Xoeris terminal (XCU) tools implement `IAgentTool`. Every tool declares a risk
  level. Tools that can write, delete, move or overwrite are marked destructive, and the engine asks the user for
  confirmation before dispatching them. The check is in the engine, not in each feature, so a new tool cannot skip it.
- **Models.** Bring your own: Ollama, any OpenAI-compatible endpoint, a llama.cpp server, or a GGUF file run in-process
  through LLamaSharp (CPU backend). The model manager reads GGUF headers and can download models from Hugging Face.
- **MCP.** A Model Context Protocol client over standard input and output: one child process per configured server,
  switched on in Settings and off by default.
- **Workspace index.** A retrieval index is kept in the workspace under `.hide/ai/index`.
- **Privacy.** The assistant sends nothing anywhere you have not configured. Model endpoints and MCP servers are your
  choice. The source contains sign-in and sync code that talks to a Xoeris service for accounts (`Services/Auth`); it is
  separate from the assistant.

## Dualarity, the similarity analyser

Dualarity compares a document against reference files or web results, sentence by sentence, and produces a scored report.
It is a small information-retrieval pipeline rather than a string diff, and it has two strategies that suit different
kinds of copying.

- **Shingle and Jaccard** finds near-verbatim text. A run of k consecutive words (k is 5 by default) is either shared or
  not, so a copied clause inside an otherwise original sentence is found even when whole-sentence comparison misses it.
  Jaccard alone under-scores a short sentence where one word was changed, because every shingle that touches the changed
  word is lost. A normalized Levenshtein distance on the best candidates covers that case, and the final score is the
  larger of the two.
- **TF-IDF and cosine** compares meaning-bearing terms at sentence or paragraph level. Vectors are sparse, stored by term
  id, and L2-normalized when the corpus is built, so cosine similarity is a dot product. Candidates come from an inverted
  index from terms to segments, so a query is only scored against segments that share a content term with it, not against
  the whole corpus.

Around them: ingestion of text, DOCX and PDF files, a sentence segmenter and normalizer, a longest-common-subsequence diff
for the match view, and web search providers (DuckDuckGo and Google Programmable Search) with a query cache.

## Extensions, themes and keymaps

Extensions declare a manifest and register sidebar panels through `ExtensionApi`; a marketplace service lists them. Themes
are Dark, Light and Deep Blue and switch live. The default keymap is the Xoeris profile, and a VS Code compatibility
profile is included. Any shortcut can be re-recorded, including two-step chords, and the settings are plain JSON. The UI is
translated through the language files in `desktop/Languages`.

## Android app

`android/` is a separate Android application (package `com.xoeris.android.app.hide`, minSdk 24, targetSdk 36) with a
mobile project browser and editor, workspace synchronisation, a Python runtime through Chaquopy, and a terminal. It is
built with Gradle. Release signing reads the keystore passwords from the environment variables `HIDE_KEYSTORE_PASSWORD`
and `HIDE_KEY_PASSWORD`; the keystore itself is not in this repository.

## Platform support

| Capability | Windows | Linux | macOS |
|---|---|---|---|
| Avalonia shell, docking, settings | works | builds from the same code, not re-verified here | builds from the same code, not re-verified here |
| Native editor (`HIDEEditorCore`) | Direct2D and DirectWrite | not available, plain text surface instead | not available, plain text surface instead |
| Cross-platform editor core | not used yet | not used yet | not used yet |
| AI assistant (remote, Ollama, MCP) | works | same code | same code |
| Local GGUF models (LLamaSharp) | CPU | CPU | CPU |
| Language servers shipped in this tree | win-x64, win-arm64 | fetch with the script | fetch with the script |

## Building

Requirements: .NET 10 SDK, and on Windows the Visual Studio C++ build tools for `HIDEEditorCore`. The editor-core Visual
Studio projects (`desktop/core/editor-core/*.vcxproj`) build the native DLLs.

```sh
dotnet build desktop/HIDE.csproj
python3 desktop/tools/fetch_language_servers.py     # language servers for your platform
```

Android: `cd android && ./gradlew :app:assembleDebug`. A release build needs your own keystore and the two environment
variables above.

## Configuration and data

| What | Where (Windows) |
|---|---|
| Settings | `%APPDATA%\HIDE\settings.json` |
| Custom keybindings | `%APPDATA%\HIDE\keybindings.json` |
| Account session | `%APPDATA%\HIDE\auth.json` |
| Chat history, memories, skills, rules | `%APPDATA%\HIDE\` |
| Browser cache | `%LOCALAPPDATA%\HIDE\EBWebView` |

## License

HIDE is proprietary software with public source, distributed under the [HIDE Source-Visible Proprietary
License](LICENSE.md). You may read, build and run it for your own use. You may not redistribute it, fork it or reuse its
code in another product. Third-party components keep their own licenses.

Copyright (c) 2018 - 2026 Xoeris. All rights reserved.
