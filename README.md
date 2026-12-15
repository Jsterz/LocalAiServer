# Local AI Server

![Windows 10/11](https://img.shields.io/badge/Windows-10%2F11-0078D6?logo=windows&logoColor=white)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)

A WPF control panel and chat window for a local AI engine —
[Basalt](https://github.com/jesdga95/basalt), llama.cpp, or Ollama — or for a
remote cloud API instead. Nothing starts on its own: a local engine runs only
when you press **Start**.

| | Local engine | Remote API |
|---|---|---|
| Engine | Basalt · llama.cpp · Ollama (auto-detected) | Gemini · OpenAI · OpenRouter · Groq · Mistral · DeepSeek · xAI · custom |
| Press **Start**? | Yes | No — chat works straight away |
| API key | — | Stored DPAPI-encrypted (see [Remote API](#-remote-api)) |
| PC tools | Full (with confirmation) | Full (with confirmation) — see the privacy note there |

## 🚀 Quick start

**Requirements:** Windows 10/11 and the .NET 10 Desktop Runtime (for the
framework-dependent published exe). You need one of them: a local engine
**or** a remote API key.

1. **Install an engine** (or skip this and use Remote API):
   - Basalt (Windows release; NVIDIA Blackwell + CUDA 13 Toolkit + Python 3.12)
   - llama.cpp (`llama-server` on PATH or via WinGet)
   - Ollama

   The app auto-detects installed engines (PATH, WinGet, next to your models
   folder, or `C:\Basalt` / `C:\Development\AiModel`) and picks one in
   Settings — there is no executable to choose manually. Step-by-step install
   instructions are in the app's ☰ menu → **About**.

   > No engine found? A banner warns you and disables the server/chat controls.
   > Press **Re-check** after installing — no restart needed, and re-checking
   > only re-detects; it does not start the engine.
2. **Add a model** (local engines): download a model file, e.g.
   `Qwen4-35B-A3B-NVFP4.basalt` (34.4 GB) from
   [jesdga/Qwen4-35B-A3B-Basalt](https://huggingface.co/jesdga/Qwen4-35B-A3B-Basalt),
   into `AiModels` next to the exe (the default; a custom folder such as
   `C:\Development\AiModel` is kept, and it can be changed in Settings).
3. **Pick the model and press Start** (header or tray). For Ollama, Start
   adopts an already-running server instead of launching a second one; for
   Basalt/llama.cpp it loads your last model. Once ready, chat.

## ✨ Features

### Server & models

- **Start / Stop** the selected engine, with a clear status — stopped,
  starting, running, or failed (shown as “Error”). Readiness is detected via
  each engine's health endpoint; load progress appears in the log.
- **Nothing runs at launch.** The engine starts only on **Start**. For
  Ollama that means adopting a running server (the desktop app on port 11434,
  or one on the configured port) — Stop then leaves it running — or launching
  `ollama serve` when nothing is listening. Ollama models come from the
  serving server's `/api/tags`.
- **Model picker** scans the models folder recursively for `*.basalt` files,
  remembers the last model (preselected on open; if it is gone, nothing is
  preselected and Start asks you to pick one), and reloads automatically if
  you select a different model while running. The list loads after the window
  appears, so startup never blocks on it.
- **Server log** — live output with repeated warnings collapsed, an
  **Expand** full-window view (Esc closes), and export to
  `LocalAiServer.log` (defaults to Desktop). Each chat send also logs its
  prompt size/context.
- **Basalt first start** quietly checks its `.venv` (recreating it if missing
  or unhealthy) and adds the CUDA runtime folder to the child process PATH,
  so you never run a Python script yourself.
- **No-engine guard** — with no local engine and no remote API, Start, the
  model picker, chat composer, Export/Clear and tray Start/Quick chat are
  disabled, while the models folder, log, ☰ menu, Settings and About stay
  available. Switching **AI source → Remote API** stands the guard down.

### Chat

- Streams replies from the OpenAI-compatible `/v1/chat/completions` API.
  Type, paste images with `Ctrl+V`, or attach image/text files. Vision is
  built into the `.basalt` model file and always enabled.
- **Messages** — drag to highlight text; right-click for **Copy selected
  text** / **Copy message**, or right-click any image to copy it. Links are
  clickable: web pages open in the browser, image links open in the expanded
  viewer (Esc closes), and file links (PDF, zip, documents…) download to
  Downloads (documents then open; executables are download-only). Clicking a
  thumbnail expands it the same way.
- **Long conversations stay light** — after an agent task ends (finished *or*
  failed) its context epoch closes, so the next message starts fresh instead
  of resending the whole task. A failed task hands over a compact summary
  (goal, plan checklist, last action, reason) so *“continue”* resumes it.
  Old image data is dropped when an epoch closes (thumbnails stay; at most 12
  image data URIs kept alive).
- **Clear** is a hard reset of both chat windows at once: running reply,
  messages, draft, attachments, task state, carried summaries and LAN browser
  sessions are forgotten, then memory is released.

> [!NOTE]
> Clear frees only this app's context. A local engine may keep its loaded
> model/KV cache until it is stopped or restarted, and other programs' RAM is
> unaffected — so a low-RAM guard can still refuse a task while e.g. a
> fullscreen browser holds the memory.

### Agent tools & computer use

Desktop tasks run as a **plan → act → verify** loop: the model sets a plan
(shown live as a checklist), takes one step at a time, screenshots to confirm
the effect, and asks instead of guessing when blocked (e.g. not signed in).

| Group | Tools |
|---|---|
| Plan | `set_plan`, `update_plan` |
| Read the PC | `system_info`, `list_directory`, `find_files`, `read_text_file`, `list_bookmarks`, `display_info`, `list_windows`, `get_volume`, `screenshot` |
| Act on files & apps | `write_text_file`, `edit_text_file`, `delete_file`, `download_file`, `open_application`, `open_url`, `run_command` (PowerShell), `wait` |
| Screen & input | `click_at`, `type_text`, `key_press`, `scroll_at` |
| Always asks first | `set_volume`, `set_mute`, `video_fullscreen`, `move_window`, `set_window_state`, `media_control` |
| Web (Online mode, on by default) | `web_search`, `web_fetch` |
| Resources folder | `search_resources`, `read_resource` |

How it behaves:

- **Confirmation** — the first action tool of a task asks once; layout,
  audio and media tools always ask separately, so nothing is changed silently.
- **Browser tasks get their own tab** — `open_url` opens a new tab (or window
  if the browser is closed) and navigates that tab in place; your tabs are
  never navigated, extra task tabs are closed at the end, and the final page
  stays open. Clicks that would land on browser chrome (tab strip, address
  bar, bookmarks toolbar) or on this chat window are refused.
- **Verify as you go** — actions return a settled screenshot, `wait` polls the
  screen and returns early (with a screenshot) once it stops changing, and
  `open_url` warns on address mismatch or a still-loading page. Navigations
  must verify before the plan can advance.
- **Timeouts & loops** — a task stops only after the inactivity timeout
  (default 60 s) *without progress*; a plan step or successful action resets
  the countdown. A 3rd identical action is blocked (read-only calls may
  repeat), with up to 30 tool rounds per reply. Progressing tasks can run far
  longer than 60 s in total.
- **Paused, not failed** — if the model stops with steps left, the reply is
  paused with its summary and plan kept: type *“continue”*. Finished/failed
  tasks start the next message fresh (a failed one keeps the compact summary
  described under Chat).
- **Context care** — `max_tokens` is sized to the room left after the prompt;
  past ~65% of Max context the oldest tool results are shortened or dropped.
  The system prompt, your request, the plan and the latest screenshot are
  never trimmed. Every desktop reply also carries a live snapshot of monitors,
  audio device/volume, default browser, OS/RAM and local time.

Example: *“open YouTube in a new window, play any of my playlists, fullscreen,
volume 2%”* → new browser window → screenshots → Library/Playlists →
fullscreen → volume 2% → verifying screenshot.

### Resources folder (reference material)

Drop manuals and reference files (txt, md, pdf, docx/xlsx/pptx, html, csv,
json…; subfolders scanned) into the configurable `Resources` folder (default:
next to the exe). It is the reliable way to ground answers in your own
documents instead of web search or general knowledge.

- Only file metadata is indexed when the server starts — files are read one
  at a time on demand, so memory stays bounded as the folder grows.
- The model checks this folder first: each prompt gets a compact index plus
  at most one best-match excerpt, and `search_resources` / `read_resource`
  (8k-character chunks) pull more when needed.
- Empty or removed folder? Nothing is injected and chat falls back to general
  knowledge (and web tools when Online mode is on), exactly as before.

### 🌐 Network chat (LAN)

While the app is open, a chat page is served at
`http://<this PC's LAN IP>:8081` (clickable link in the status bar; on/off and
port in Settings → Network chat). Each browser keeps its own conversation
with streamed replies; in local mode it works only while the server runs and
reconnects automatically, and clearing desktop chat forgets browser sessions.

> [!WARNING]
> There is **no password** — anyone on the LAN who can open the page can chat.
> Worse, **Allow browser chat to READ this PC** is **on by default**: browsers
> then also get the read-only tools (`system_info`, `list_directory`,
> `find_files`, `read_text_file`, `list_bookmarks`, `display_info`,
> `list_windows`, `get_volume`, `screenshot`) — file contents and screenshots
> included. Write/edit/delete/download/open/run/click/type/key tools are never
> offered to browsers. Only enable this on a trusted network, and turn the
> READ setting off for chat + web + resources only.

- **HTTPS (optional)** — Settings → **Use HTTPS** generates a self-signed
  certificate for this PC's LAN address at runtime (one-time browser warning;
  no admin/store setup). HTTPS is **required** for the 🎤 microphone
  (browser-vendor speech service, Chrome/Edge), 📷 camera (validated
  server-side: image data URIs only, ≤ 2 per message, ~1.5 MB each) and
  read-aloud buttons; unsupported buttons disable themselves with an
  explanation. Desktop read-aloud (🔊) uses the local System.Speech voice.
- **This PC only (loopback)** — turn on Settings → **Allow browser chat on
  this PC only (127.0.0.1; no LAN access)** to serve browser chat only at
  `http://127.0.0.1:<port>` on this PC. It is **off by default** (LAN behavior
  unchanged); in this mode other devices on the network cannot connect and
  **no Windows Firewall rule is needed**, so the firewall button is disabled.
- **Firewall** — if another device cannot connect, use Settings → **Allow
  through Windows Firewall** (Domain/Private profiles, local subnet only);
  inbound connections to a newly listening app are blocked by default. Not
  needed in loopback-only (127.0.0.1) mode.

### ☁️ Remote API

Settings → **AI engine** → **Remote API** (instead of Local engine):

- Choose a provider preset (Gemini, OpenAI, OpenRouter, Groq, Mistral,
  DeepSeek, xAI, Custom) — it fills the base URL, which stays editable — then
  enter the API key and model. **Refresh** lists models from `{base}/models`
  (Gemini falls back to its native list), **Test connection** verifies the
  key, and the model can also be typed in manually.
- No local engine and no Start needed: the status bar shows
  `Remote · <provider> · <model>`, and desktop, quick and browser chat all
  use the provider. If a provider/model rejects tool calling, the reply
  retries once without tools and says so.

> [!WARNING]
> A remote model gets the **same PC tools** as a local one — prompts,
> screenshots and file contents it reads go to the provider (first-action
> confirmation still applies). The key is stored **DPAPI-encrypted** for the
> current Windows user in `LocalAiServer.json` (never plain text), but it
> cannot be decrypted on another PC or by another Windows user — re-enter it
> after moving the app.

### 📊 Status tab

☰ menu → **Status** (live while open, nothing polled while closed) — four
cards instead of walls of text:

| Card | Shows |
|---|---|
| **App Status** | Running state, uptime, system RAM & storage gauges, GC heap/collections, handles/threads, memory-trend chart |
| **Engine / Remote API** | State/source, port/PID, model & context budget — or provider, latency and token bars in Remote mode — plus GPU VRAM/load |
| **Network Chat** | Serving URL, mode, connected clients, messages this run, active replies, per-client session cards |
| **PC Environment** | Full PC specs (OS/CPU/GPU/RAM/storage) plus live probes (machine, time, displays, audio, default browser) |

Buttons: **Open Browser Page**, **Copy Diagnostics** (the fuller counters),
and **Pop out** — the same live view plus the server log in a separate window
(**Always on top** is off by default; tick it there to pin it).

### ⚙️ Settings, tray & About

Open Settings from the ☰ menu. Changes apply immediately — there is no Save
button.

| Setting | Default / notes |
|---|---|
| AI source | Local engine (default) or Remote API |
| AI engine (Local mode) | **Auto** button picks the best-fitting model for this PC and sets max context / max tokens to the recommended values for its RAM and VRAM |
| Models folder | `AiModels` next to the exe |
| Port | Automatic, read-only: `8080` Basalt/llama.cpp, `11434` Ollama, or the adopted server's actual port; shows “(remote)” in Remote mode |
| Max context | 32768 — label shows a PC-based recommendation and warns in red above it |
| Max tokens | 16384 — an upper bound only; each request uses what fits after its prompt. `-1` = as much as fits |
| Temperature | Per-request; editable while running |
| Agent inactivity timeout | 60 s without progress (0 = no limit, minimum 5 when set) |
| System prompt | Clicking Online mode rewrites it to the matching stock prompt |
| Online mode | On — enables `web_search` / `web_fetch` |
| Quick-chat hotkey | `Ctrl+Win+Tab` (old `Ctrl+Shift+S` migrates; if Windows reserves the combo it is logged and the tray icon still opens quick chat) |
| Open at Windows startup | Current-user Run key |
| Minimize to tray when closing | Off by default |
| Network chat | Port 8081 (must differ from the engine port); READ-this-PC on by default; loopback-only mode (127.0.0.1, no LAN access, no firewall rule needed) off by default |

- While the local server is running or starting, AI-engine settings (source,
  engine, models folder, max context) are disabled and re-enable when it
  stops. Per-request settings and the Resources folder stay editable (the
  folder reloads immediately). In Remote mode the local server settings are
  hidden; Resources, the agent timeout and the system prompt stay available.
- **Tray** — minimizing or closing puts the app in the notification area.
  Double-click to restore; right-click for Open / Start server / Stop server /
  Exit (Exit quits completely and stops the server).
- **About** (☰ menu, below Status) — version, developer (Jonathan Wong),
  a one-line description, and step-by-step install instructions for each
  engine and its prerequisites.

## Notes

- **Basalt RAM budget** — the app passes `--resident-budget-gib` automatically
  to leave about 6.5 GiB of system RAM free (capped at 7 GiB), because
  Basalt's planner can fill RAM with resident experts and trip its own 2 GiB
  low-RAM guard during browser/video tasks. Tune it with
  `"BasaltResidentBudgetGb"` in `LocalAiServer.json` (0 = automatic; lower =
  more free RAM but slower streaming from SSD/PCIe; higher = faster, less
  headroom). Reducing Max context saves only a few tenths of a GiB of KV
  cache, so the resident budget is the effective knob without more RAM.
- **Chat history retention** — the transcript keeps at most
  `"ChatHistoryMessageLimit": 120` messages (a JSON-only advanced option in
  `LocalAiServer.json`, like the Basalt RAM budget; accepted range 20-500,
  anything else falls back to 120, and Restore defaults sets it back to 120).
  When the limit is exceeded the oldest messages are dropped first, the newest
  two entries are always kept, and a lowered value takes effect on the next
  message added. The existing caps still apply regardless: total kept text
  stays under 500,000 characters and no more than 12 images stay alive.
- **Restore defaults** (Settings) clears the permissions Windows has granted
  this app: it removes the startup entry and every firewall rule for
  `LocalAiServer.exe` (including rules from moved/old builds, matched by exe
  name; an admin prompt appears) and turns tool-action confirmations back on.
- **Ports are automatic** and chat runs on its own port (default `8081`), so
  network chat never collides with the engine API.
- **`dotnet clean` is safe for your data** — Clean (and therefore Rebuild)
  deletes build output only: the exe and intermediate build files go, while
  the settings file (`LocalAiServer.json` plus its `.tmp`/`.bak` save
  siblings), the `AiModels` and `Resources` folders with their contents, and
  the logs (`LocalAiServer.log`, `startup-error.log`) are preserved in every
  configuration, wherever they sit under `bin` — next to the published
  Release exe, in the Debug exe folder, or in the intermediate `_build`
  output. Empty folders may be removed, but `bin\Debug` / `bin\Release`
  themselves are never deleted.
