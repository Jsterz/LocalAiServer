# Agent toolset

The desktop AI agent is offered OpenAI-compatible `tools` definitions by
`ChatClient` and executes them through `ChatController.ExecuteToolAsync`.
Every advertised tool has a matching dispatcher case (verified by
`AgentToolsetTests`).

## Planning

| Tool | Purpose |
| --- | --- |
| `set_plan` | Record an ordered task plan |
| `update_plan` | Mark a plan step `in_progress`, `done`, `failed` or `blocked` |

## Files and folders

| Tool | Confirmation | Purpose |
| --- | --- | --- |
| `list_directory` | none | List files/folders with sizes |
| `find_files` | none | Find files by name pattern recursively |
| `search_text_files` | none | Search text-file contents with `file:line` snippets |
| `read_text_file` | none | Read a text file (bounded, truncated) |
| `get_file_info` | none | File/folder metadata: size, timestamps, attributes |
| `write_text_file` | first action | Create or overwrite a text file |
| `append_text_file` | first action | Append text to a file |
| `edit_text_file` | first action | Replace one exact text snippet |
| `copy_file` | first action | Copy a file (optional overwrite) |
| `move_file` | first action | Move/rename a file (optional overwrite) |
| `delete_file` | first action | Permanently delete a file |
| `create_directory` | first action | Create a folder tree |
| `download_file` | first action | Download an HTTPS URL (or generate a test file) |
| `open_file` | first action | Open a file/folder with its default Windows app |

## PC, windows, input and media

| Tool | Confirmation | Purpose |
| --- | --- | --- |
| `system_info` | none | CPU, RAM, GPU/VRAM, disks, OS, uptime |
| `list_processes` | none | Running processes with PID, memory and window title |
| `display_info` | none | Monitors, default audio, default browser |
| `list_windows` | first action | Visible top-level windows and monitors |
| `activate_window` | first action | Focus/restore a window |
| `move_window` | always | Move window to a monitor |
| `set_window_state` | always | Maximize/restore/minimize/fullscreen window |
| `screenshot` | none | Capture screen (monitor/crop/zoom views with `view_id`) |
| `mouse_move` | first action | Move cursor to normalized coordinates |
| `click_at` | first action | Click/double-click/right-click at coordinates |
| `scroll_at` | first action | Scroll wheel at coordinates |
| `type_text` | first action | Type text or submit field |
| `key_press` | first action | Press key or shortcut |
| `open_application` | first action | Launch an app or executable |
| `open_url` | first action | Open URL in the task's own browser tab |
| `browser_back` / `browser_forward` | first action | Navigate the task browser tab history |
| `wait` | none | Wait/poll until screen settles or page loads |
| `video_fullscreen` | always | Fullscreen the video player itself |
| `get_volume` | none | Read default output volume/mute |
| `set_volume` | always | Set output volume (0-100%) |
| `set_mute` | always | Mute/unmute output |
| `media_control` | always | `play_pause`, `next`, `previous`, `stop` |
| `run_command` | first action | Run PowerShell and return stdout/stderr/exit code |

## Web, knowledge and resources

| Tool | Purpose |
| --- | --- |
| `web_search` | Search the web for current information |
| `web_fetch` | Fetch readable text from a public HTTP(S) URL |
| `search_resources` | Search the configured Resources folder |
| `read_resource` | Read a resource file in chunks |
| `search_training` | Look up learned skills/reflections in the Training store |
| `list_bookmarks` | Read browser bookmarks (Firefox/Chromium backups) |
| `list_history` | Read browser history, optionally `media_only` |

## Safety and confirmation model

- The first mutating/action tool in a reply asks Allow/Deny; approval covers
  later actions in that reply. `move_window`, `set_window_state`,
  `video_fullscreen`, audio and media controls always ask separately.
- `BypassToolConfirmations` bypasses this when enabled in Settings.
- Network chat gets only the read-only subset in
  `ChatClient.BrowserReadToolNames` plus Resources/Web tools; file-based read
  tools are restricted to the configured Models, Engines, Resources and
  Training folders. Mutating tools are never offered or executed there.
- Agent tasks support planning, progress verification, duplicate-call guards,
  inactivity timeouts, and an automatic compact continuation summary.
- Loop circuit-breaker: the same observation (for example `list_windows` or
  `screenshot`) repeated back-to-back with identical arguments is blocked on the
  third consecutive call; bookmark/history lookups ignore paging/`media_only`
  variations when detecting repeats; and a streak of failed or refused actions
  gets a stall warning after 3 and stops the task after 5 instead of burning the
  inactivity timeout. A stopped task keeps its compact continuation summary.
- On small/medium context windows (for example 16k), tool schema descriptions are
  shortened automatically (keeping every tool name and parameter schema) so the
  fixed tool definitions do not consume most of the window.
