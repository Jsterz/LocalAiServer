# Local AI Server

Local AI Server is a Windows desktop chat app for a local AI engine (Basalt or
llama.cpp) or a remote OpenAI-compatible API. It also lets the model use your PC
for tasks, with confirmation.

**v0.4 is a self-contained Windows x64 executable: no .NET SDK or .NET Desktop
Runtime is required.** A local engine starts only when you press **Start**.

## Quick start

Run `LocalAiServer.exe` from its own folder; settings and default folders live
next to it.

### Local AI

1. Open ☰ menu → **AI** → **Local Engines** and click **Install** next to
   **Basalt** (NVIDIA RTX 30/40/50) or **Llama.cpp** (Vulkan/CPU); **Strata**
   is available too. The app downloads the official release into **Engines**
   (set in Settings → General) and installs Basalt's CUDA runtime
   automatically. No manual engine setup, Python, `uv` or `winget` is needed.
2. Click **Download** next to **AI engine** to open the model browser. It lists
   models that fit this PC's RAM/VRAM, focuses the recommended one, marks
   installed models, and saves the selected model into **Models**. Selecting an
   installed model turns **Download** into **Delete**. You can also drop your
   own `.basalt` or `.gguf` file into **Models**.
3. Press **Start** (header or tray) to load the model, then chat.

### Remote API

1. ☰ menu → **AI** → **AI source** → **Remote API**.
2. Choose a built-in OpenAI-compatible preset or **Custom**, enter the API key,
   and pick a model (**Refresh** lists models, **Test connection** checks the
   key).
3. Chat immediately — no engine or **Start** needed. The status bar shows
   `Remote API` and `<provider> · <host> · <model>`.

## Everyday use

- **Chat** — Enter sends, Shift+Enter adds a line, Esc stops a reply.
  **Clear** resets the conversation. Links in replies open on click (images
  expand in the viewer; file links download); the header shows how full the
  chat log is.
- **Slash commands** — type `/help` in desktop chat, quick chat or network
  chat for the local command list (never sent to the model). All chats:
  `/export` (auto-writes the chat transcript to the `Log` folder; network chat
  downloads it in the browser), `/clear` (`/new`) and `/status`. Desktop and
  quick chat also add `/export log` (server log) / `/export all`, `/macros`
  (built-in task macro list) and `/macro <name> [json]` (run a macro directly;
  normal confirmations apply).
- **Attachments** — drag image or text files onto the chat (text is added to the
  draft), or paste an image with Ctrl+V. Click to expand; right-click to copy.
- **Quick Chat** — <kbd>Ctrl</kbd>+<kbd>Shift</kbd>+<kbd>&#96;</kbd> (or
  single-click the tray icon) toggles the popup. It shares the main
  conversation; Esc or clicking away hides it. Change or clear the hotkey in
  Settings → Startup & Window.
- **Confirmations** — PC actions (open apps/URLs, run PowerShell,
  read/write/delete/download files, click/type/scroll) ask Allow/Deny.
  Approving the first action covers the rest of that task; audio, fullscreen,
  window and media tools always ask separately. Confirmation bypass in Settings
  is off by default and not recommended.
- **Tray** — **Minimize to tray** hides to the tray when minimizing; **Minimize
  on close** minimizes on close instead of exiting (to the tray when Minimize
  to tray is also on). **Always on top** pins the window above others.
  Single-click toggles Quick Chat, double-click restores the main window, and
  right-click has **Open LocalAiServer**, **Quick chat**, **Start server** /
  **Stop server** and **Exit**.
- **Logs and Status** — ☰ menu → **Status** shows four live cards with the
  server log beneath them (**Expand** with Esc to close, a gray
  `Log N% full` meter that turns red only as the buffer nears full) plus
  **Copy Diagnostics** and **Pop out** (with **Always on top**). Save logs
  automatically to the `Log` folder with `/export` (chat) and `/export log`
  (server log) in chat — no Export buttons needed. The **Engine / Remote API**
  card also shows the last known **Token** speed. The chat header shows the
  same `Log N% full` meter for the chat log.
- **Agent guide & toolset** — the model can call 51 tools plus built-in task
  macros (bookmarks/history, playlists, news brief, reminders, clipboard,
  settings pages) for planning, files/content search, PowerShell, apps/URLs,
  browser control, system app monitor (task manager: window state, monitor, exact rect), window-first 3-tier screen vision (task-window scans, crop
  zoom, block scans), windows, audio/media, web search, bookmark-site candidate search (`list_bookmark_sites`) with learned bookmark-site task skills that improve over time, one-shot routines, screenshot motion check (`motion_seconds`),
  Resources and Training memory. See the complete guide
  [docs/AGENT_GUIDE.md](docs/AGENT_GUIDE.md) (permissions, tool/macro catalogs,
  vision tiers, guardrails, training) and the developer map
  [docs/AGENT_TOOLSET.md](docs/AGENT_TOOLSET.md).
- **Resources** — put reference documents in `Resources`; the model checks them
  first when answering.
- **Image generation** — in ☰ menu → **AI**, choose an image provider:
  **Off** (default), **ComfyUI**, **OpenAI-compatible API** (`/images/generations`),
  or **Gemini**. ComfyUI uses the **ComfyUI base URL** (default `http://127.0.0.1:8188`)
  and the **workflow path** to a ComfyUI **API-format** workflow export. Remote
  providers use an optional **base URL** and **model** (provider defaults when
  empty) plus an **API key** stored DPAPI-encrypted for the current Windows user.
  When a provider is selected, the model can call `generate_image` with `prompt`
  plus optional `provider`, `model`, `size`, `seed` and `negative_prompt`;
  generated images save to the `Artifacts` folder and appear as clickable image
  cards in chat. The tool is desktop-only (never offered in network chat or the
  external API).

## Use from other apps (OpenAI-compatible API)

When the server is running, external apps can use Local AI Server as an
OpenAI-compatible provider at `https://<LAN-IP>:<port>/v1` (the chat port,
default `8081`):

- **Settings → Network Chat → Allow external AI API (OpenAI-compatible)**
  enables the API. The read-only **External API URL** field shows the base URL
  ending in `/v1`, **External API key (optional)** sets the bearer token, and
  the status line shows the current-model label (`Model: <name>`) plus whether
  a key is set.
- **Network chat and the external API are independently switchable** and share
  the same HTTPS listener/port (default `8081`): either can be enabled without
  the other, and the listener (and local CA trust) starts when either is on.
- `GET /v1/models` — lists the current server model (local engine or remote
  API).
- `POST /v1/chat/completions` — chat completions, streaming (SSE) and
  non-streaming. The caller's `model` name is ignored: `/v1/models` and every
  request resolve to the current server model (local engine or remote API).
  Streaming forwards content chunks, tool-call chunks, finish reason and
  usage; non-streaming returns finish reason and usage.
- **Optional bearer token** — set `LocalApiToken` in `LocalAiServer.json` or
  the **External API key (optional)** field (empty = no token). With a token
  set, requests without the matching `Authorization: Bearer <token>` header
  get `401`.
- Caller messages and `tools` are forwarded to the active model;
  **the desktop toolset is NOT exposed to API callers**. External apps bring
  their own tools, and no desktop action or confirmation runs.

Example opencode custom-provider config (`opencode.json`):

```json
{
  "$schema": "https://opencode.ai/config.json",
  "provider": {
    "local-ai-server": {
      "npm": "@ai-sdk/openai-compatible",
      "name": "Local AI Server",
      "options": {
        "baseURL": "https://<LAN-IP>:8081/v1",
        "apiKey": "<your LocalApiToken>"
      },
      "models": {
        "local": { "name": "Local AI Server" }
      }
    }
  },
  "model": "local-ai-server/local"
}
```

Use the token as `apiKey`; if `LocalApiToken` is empty, any placeholder works.
Any model id works (caller model names are ignored; the current server model is
always used). The server must be started (Remote API mode needs no local engine,
and other devices must trust the local CA as described below).

> [!WARNING]
> **Network chat has no password, and the external AI API has no key unless
> `LocalApiToken` is set.** Anyone who can reach the HTTPS port can chat or
> send prompts to the engine, including any remote API provider you configured.
> Set a key and keep the server off untrusted networks.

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
> over HTTPS at `https://<this PC's LAN IP>:8081` (clickable in the status bar).
> Anyone on your network can chat. Network chat **always has read-only PC
> access**, limited to the folders configured in Settings (**Models**,
> **Engines**, **Resources** and **Training**, including their subfolders):
> browser clients can list/search/read files only inside those folders plus
> system/screen information and screenshots, and can never write, edit, delete,
> download, open, run, click or type. Keep network chat disabled on untrusted
> networks.

- **HTTPS and firewall** — network chat and the external AI API share one HTTPS
  listener by default with a persistent local CA (no self-signed browser warning
  once the CA is trusted). On this PC the CA is trusted automatically in the
  current user's Root store; on other devices, open
  `https://<LAN-IP>:<port>/ca.cer` (also linked as **Trust certificate** on the
  page) and trust it once. The CA key is protected for the current Windows user
  under `%LOCALAPPDATA%\LocalAiServer\NetworkChat`. **Restore defaults →
  Everything** resets every app setting and clears every Windows permission the
  app created: the startup entry, firewall rules and the trusted local CA
  (including its stored key/certificate, so a fresh CA is generated and you are
  asked to trust it again on next startup). Other devices also need Settings →
  Network Chat → **Allow through Windows Firewall…** (Domain/Private, local
  subnet, admin prompt). Network chat and the external API need the server
  running; Remote API mode needs no local engine **Start**.

## Troubleshooting and build

- **Another device cannot connect** — use a chat port (default `8081`) different
  from the engine port (`8080` Basalt/llama.cpp), allow the port through Windows
  Firewall, and trust the local CA on that device from
  `https://<LAN-IP>:<port>/ca.cer`.
- **Files** — `LocalAiServer.json`, `Models`, `Engines`, `Resources`, `Training`
  (with `Skills` and `Reflections` subfolders; deleting it resets learned
  experience), `Artifacts` (generated images) and `Log` (default export
  folder for server and chat logs; selectable in Settings → Directory) live next
  to `LocalAiServer.exe`, along
  with `startup-error.log` (startup-crash details).
- **Build (developers)** — requires the .NET 10 SDK. A Release build produces
  one compressed, self-contained single-file Windows x64 app at
  `bin\Release\LocalAiServer.exe` (intermediates in `bin\Release\_build`).
  **Clean warning:** Visual Studio **Clean Solution** or `dotnet clean` empties
  the selected `bin\Debug` or `bin\Release` folder — deleting `Models`,
  `Engines`, `Resources`, `LocalAiServer.json`, logs and every other
  file/subfolder — and leaves only the empty folder. Keep user data outside
  `bin` or back it up.
