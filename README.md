# Local AI Server

Local AI Server is a Windows desktop chat app for a local AI engine (Basalt or
llama.cpp) or a remote OpenAI-compatible API. It also lets the model
use your PC for tasks, with confirmation.

**v0.4 is a self-contained Windows x64 executable: no .NET SDK or .NET Desktop
Runtime is required.** A local engine starts only when you press **Start**.
****
## Quick start

Run `LocalAiServer.exe` (v0.4, Windows 10/11 x64) from its own folder; settings
and default folders live next to it.

### Local AI****
****
1. Install one engine and add a model:
   - **Basalt** — NVIDIA RTX 30/40/50 series GPU, CUDA 13, and
     [uv](https://docs.astral.sh/uv/getting-started/installation/) (current
     releases ship a `pyproject.toml`; older ones need Python 3.12). The AI panel
     installer verifies the card/driver and downloads the matching Basalt build
     plus the CUDA 13 cuBLAS runtime DLLs automatically.
     Unzip [Basalt](https://github.com/jesdga95/basalt/releases) to `C:\Basalt`
     or `C:\Development\AiModel`, then put a `.basalt` model in `Models`
     (e.g. [Qwen4-35B-A3B-Basalt](https://huggingface.co/jesdga/Qwen4-35B-A3B-Basalt)).
   - **llama.cpp** — run `winget install ggml.llamacpp` (or unzip a release onto
     PATH) and put a `.gguf` model in `Models`.
2. Or install Basalt, llama.cpp or Strata automatically from ☰ menu → **AI**
   (**Provider** section; the target folder is **Engines**, set in
   **Settings → General**). Press **Re-check** on the no-engine banner if
   needed, then pick the engine and model in **AI** (☰ menu). With the
   **Local engine** AI source, the first installed engine is selected
   automatically. Press **Download** next to **AI engine** to open the model
   browser for that engine (Basalt `.basalt` or llama.cpp `.gguf`). It lists compatible
   models that fit this PC's RAM and VRAM, opens focused on the recommended one, marks
   already-installed models, and **Download** saves the selected model to **Models**.
3. Press **Start** (header or tray) to load the model, then chat. Basalt creates
   its Python `.venv` on first Start (one-time, needs network; `uv sync` for
   current releases, or Python 3.12 + pip for older archives with
   `requirements.txt`).

### Remote API

1. ☰ menu → **AI** → **AI source** → **Remote API**.
2. Choose a provider (Anthropic, Baseten, Cerebras, Cloudflare, DeepSeek,
   Fireworks AI, Gemini, Groq, Mistral AI, Modal, Nvidia, OpenAI, OpenCode,
   OpenRouter, SiliconFlow, Together AI, Tokenharbor, Z.ai or Custom), then
   enter the API key and model. Base URL is editable; **Refresh** lists models
   or type one, and **Test connection** checks the key.
3. Chat immediately — no engine or Start needed. Status bar shows `Remote API`
   and `<provider> · <host> · <model>`.

## Everyday use

- **Chat** — Enter sends, Shift+Enter adds a line, Esc stops a reply. **Export**
  saves the transcript (default `LocalAiServer-chat.txt` on the Desktop);
  **Clear** resets the conversation.
- **Attachments** — drag image or text files onto the chat (text is added to the
  draft), or paste an image with Ctrl+V. Click to expand; right-click to copy.
- **Quick Chat** — <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>&#96;</kbd> (or
  single-click the tray icon) toggles the popup. It shares the main conversation;
  Esc or clicking away hides it. Change or clear the hotkey in Settings → Startup & Window.
- **Confirmations** — PC actions (open apps/URLs, run PowerShell,
  read/write/delete/download files, click/type/scroll) ask Allow/Deny.
  Approving the first action covers the rest of that task; audio, fullscreen,
  window and media tools always ask separately. Confirmation bypass in Settings
  is off by default and not recommended.
- **Downloaded model management** — select a downloaded model in the Download
  browser and the Download button becomes Delete; confirm to remove its file(s).
- **Tray** — **Minimize to tray** hides to the tray when minimizing; **Minimize
  on close** minimizes on close instead of exiting (to the tray when Minimize
  to tray is also on). **Always on top** pins the window above others.
  Single-click toggles Quick Chat, double-click restores the main window, and
  right-click has **Open LocalAiServer**, **Quick chat**, **Start server** /
  **Stop server** and **Exit**.
- **Logs and Status** — ☰ menu → **Status** shows four live cards with the
  server log beneath them (**Expand** with Esc to close, **Copy**, **Export**
  defaulting to `LocalAiServer-system.log` on the Desktop) plus **Copy
  Diagnostics** and **Pop out** (with **Always on top**).
- **Resources** — put reference documents in `Resources`; the model checks them
  first when answering.

## Safety notes

> [!WARNING]
> **PC control.** Models can read files and your screen, open apps/URLs, run
> PowerShell, change/delete files, and click or type — confirmation rules above
> apply unless disabled.

> [!WARNING]
> **Remote API data sharing.** Remote models get the same tools: prompts,
> screenshots, file contents and tool results go to your provider. The API key
> is DPAPI-encrypted for the current Windows user in `LocalAiServer.json`;
> re-enter it if you move to another PC or Windows account.

> [!WARNING]
> **LAN network chat has no password.** While the app is open, chat is served
> at `http://<this PC's LAN IP>:8081` (clickable in the status bar). Anyone on
> your network can chat. **Allow network chat to READ this PC** is **on by
> default**: browsers can list and read files and take screenshots (read-only;
> no write, delete, run, click or type tools). Turn it off on untrusted networks.

- **Firewall and loopback** — other devices need Settings → Network Chat →
  **Allow through Windows Firewall…** (Domain/Private, local subnet, admin
  prompt). **Allow network chat on this PC only (127.0.0.1; no LAN access)** is
  off by default; when on, the page is only at `http://127.0.0.1:<port>`, other
  devices cannot connect, and no Windows Firewall rule is needed (the button is
  disabled). **Use HTTPS (self-signed)** is optional. Local-mode network chat
  needs the server running; Remote mode needs no Start.

## Troubleshooting and build

- **No engine found / chat disabled** — install an engine and press
  **Re-check** (no restart; it only re-detects), or switch **AI source** to
  **Remote API**. Or install one from ☰ menu → **AI**.
- **Another device cannot connect** — turn off loopback-only, use a chat port
  (default `8081`) different from the engine port (`8080` Basalt/llama.cpp), and add the firewall rule above.
- **Files** — `LocalAiServer.json`, `Models`, `Engines`, `Resources`,
  `Training` (with `Skills` and `Reflections` subfolders; deleting it resets
  learned experience) and `startup-error.log` (startup-crash details) are
  next to `LocalAiServer.exe`.
- **Build (developers)** — requires the .NET 10 SDK. A Release build produces
  one compressed, self-contained single-file Windows x64 app at
  `bin\Release\LocalAiServer.exe` (intermediates in `bin\Release\_build`).
  **Clean warning:** Visual Studio **Clean Solution** or `dotnet clean` empties
  the selected `bin\Debug` or `bin\Release` folder — deleting `Models`,
  `Engines`, `Resources`, `LocalAiServer.json`, logs and every other
  file/subfolder — and
  leaves only the empty folder. Keep user data outside `bin` or back it up.
