# Manual test: LAN browser chat read-only access to the Resources folder

Automated coverage for this flow lives in
`LocalAiServer.Tests/BrowserChatResourceTests.cs` (tool definitions with
`AllowBrowserPcRead=false`, Resources tools offered only when documents exist,
read/search through the shared `ResourceStore` snapshot, and refusal of
mutating tool calls). Run the manual check below to verify the same behavior
end-to-end through the LAN web API and browser UI.

## Setup

1. Start LocalAiServer on the PC and make sure browser chat is enabled in
   Settings (Web chat).
2. Put at least one plain-text/Markdown file and optionally a PDF in the
   Resources folder (Settings > Resources folder). Include a fact that is not
   in the file name and not in the default system prompt, for example:
   `field-manual.txt` containing `The zebra launch code is 4721.`
3. Confirm the Resources folder shows indexed files in Settings (or restart
   LocalAiServer so it is indexed at startup).
4. Turn **Allow browser PC reads** OFF in Settings to prove Resources access is
   independent of PC access, and keep **Online mode** OFF so answers cannot
   come from web search.
5. Open the chat URL shown in Settings from a browser on another LAN device
   (for example `http://<LAN-IP>:<port>/`; accept the HTTPS certificate prompt
   if HTTPS is enabled).

## Checks

- [ ] Ask a question answerable only from the file, e.g. "What is the zebra
      launch code?" The answer is `4721`, and the server log shows
      `search_resources (browser)` and `read_resource (browser)` calls.
- [ ] Ask a question not covered by the folder. The answer does not invent a
      file fact, and Resources are still consulted first.
- [ ] Ask the chat to write/edit/delete a file, download something, open an
      application or URL, run a command, or click/type on the PC. The model
      refuses (browser chat is read-only). If a tool call is somehow attempted,
      the server returns `tool "..." is not available in browser chat` and no
      file or desktop state changes.
- [ ] With `AllowBrowserPcRead` off, requests contain only the Resources (and
      Online-mode web, if enabled) tool definitions - no `screenshot`,
      `list_directory`, `read_text_file`, `write_text_file`, `delete_file`,
      `download_file`, `open_url`, `run_command`, `click_at`, `mouse_move`,
      `type_text`, `key_press`, etc. (covered by unit test
      `BrowserChat_OffersResourceTools_WhenPcReadIsOff_AndNoWriteOrActionTools`).
- [ ] With `AllowBrowserPcRead` on, only the read-only PC tools listed in
      `ChatClient.BrowserReadToolNames` plus Resources/web tools are offered.
- [ ] Delete or empty the Resources folder and reload/restart. Requests no
      longer offer `search_resources`/`read_resource`; the model says no
      reference material is loaded.
- [ ] Desktop chat and browser chat return the same content for the same
      Resources question (they share one `ResourceStore` snapshot).

## Expected API-level result

The web chat endpoint forwards `resource_context` built from
`ResourceStore.BuildPromptContextAsync`, and streams through
`ChatClient.StreamBrowserChatAsync`. With resources present and
`AllowBrowserPcRead=false`, the request `tools` array contains exactly
`search_resources` and `read_resource` (plus `web_search`/`web_fetch` only
when Online mode is on).
