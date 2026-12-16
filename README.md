# Gruby

Voice-first Windows companion. It runs in the background (tray) and listens **locally** for “Hey Gruby”; no audio leaves the PC before that. Then it talks through **Gemini Live** (`gemini-4-live`) and hands long jobs to a **Flash-Lite** worker (`gemini-3.5-flash-lite`, auto-detected).

* **Open settings/chat:** search “Gruby” in Windows Search. If it's already running, that opens the dashboard.
* **One ongoing chat by default:** every “Hey Gruby” continues the same conversation. A rolling summary plus the last few turns carry it over (about 4.4k input tokens a turn, measured), so it stays under the free tier's 65K tokens/min.
* **Talk:** “Hey Gruby”, `Ctrl+Alt+G`, or click the orb. **Emergency stop:** `Ctrl+Alt+Q` or press Esc 3×.
* **Approvals:** risky actions always ask on screen.

## Build
```
dotnet build Gruby.sln
dotnet publish src/Gruby.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```
Set `GRUBY_EMBED_API_KEY` at build time to bake in a default key (XOR-masked, not secret). A key entered in Settings (DPAPI-encrypted) wins. Installer: `installer/Gruby.iss` (Inno Setup); CI builds both on `windows-latest`.

## Verify against the real API
`GEMINI_API_KEY=... dotnet run --project tools/Gruby.LiveCheck -- all`

Verified headless on Linux with the real API: model detection, Live tool calls, memory, screen understanding (image sent in the tool response), delegation to the worker, worker image input, one-chat continuity.
**Not yet tested on real Windows:** audio, wake word, overlay/UI, input control. Echo handling is suppression, not true AEC.
