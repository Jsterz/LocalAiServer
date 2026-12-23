# Manual test: LAN network chat read-only access and HTTPS

Automated coverage for this flow lives in
`LocalAiServer.Tests/BrowserChatResourceTests.cs`,
`NetworkChatAccessTests.cs` and `LocalCertificateAuthorityTests.cs`.
Run the manual check below to verify the behavior end-to-end through the LAN
web API and browser UI.

## Setup

1. Start LocalAiServer on the PC and make sure network chat is enabled in
   Settings (Web chat).
2. Put at least one plain-text/Markdown file and optionally a PDF in the
   Resources folder (Settings > Resources folder). Include a fact that is not
   in the file name and not in the default system prompt, for example:
   `field-manual.txt` containing `The zebra launch code is 4721.`
3. Confirm the Resources folder shows indexed files in Settings (or restart
   LocalAiServer so it is indexed at startup).
4. Keep a file outside the configured Models, Engines, Resources and Training
   folders (for example on the Desktop) to verify that path is refused.
5. Open the HTTPS chat URL shown in Settings from a browser on another LAN
   device (for example `https://<LAN-IP>:<port>/`). On another device, first
   open `https://<LAN-IP>:<port>/ca.cer` and trust the Local CA certificate once
   (the page also has a **Trust certificate** link).

## Checks

- [ ] The page loads over HTTPS with no warning after the Local CA is trusted.
- [ ] Ask a question answerable only from the file, e.g. "What is the zebra
      launch code?" The answer is `4721`, and the server log shows
      `search_resources (browser)` and `read_resource (browser)` calls.
- [ ] Ask the chat to list/read a file inside Models, Resources, Training or
      Engines (including subfolders). The read-only file tool succeeds.
- [ ] Ask the chat to list/read a file outside those folders (or a `..`
      traversal path). The tool returns `Access denied` and does not reveal
      the file.
- [ ] Ask the chat to write/edit/delete a file, download something, open an
      application or URL, run a command, or click/type on the PC. The model
      refuses (network chat is read-only). If a tool call is somehow attempted,
      the server returns `tool "..." is not available in network chat` and no
      file or desktop state changes.
- [ ] Requests always contain the read-only PC tools listed in
      `ChatClient.BrowserReadToolNames` plus Resources/web tools when loaded;
      never any write/edit/delete/download/open/run/click/type/key tool.
- [ ] Delete or empty the Resources folder and reload/restart. Requests no
      longer offer `search_resources`/`read_resource`; the model says no
      reference material is loaded.
- [ ] Desktop chat and network chat return the same content for the same
      Resources question (they share one `ResourceStore` snapshot).

## Expected API-level result

The web chat endpoint forwards `resource_context` built from
`ResourceStore.BuildPromptContextAsync`, and streams through
`ChatClient.StreamBrowserChatAsync`. File tools execute through
`ChatController.ExecuteBrowserReadToolAsync`, which restricts
`list_directory`/`find_files`/`read_text_file` to the configured folders.
