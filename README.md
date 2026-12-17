<p align="center"><img src="src/Gruby.App/Assets/gruby.png" width="120"></p>

# Gruby: your slightly questionable desktop best friend
WARNING!:i did not copy skydive from openai or anything this was my idea in 2025 just finishing it now no hate or anything just finishng my idea.
**By [Exp_studio](https://github.com/Expstudiooficial)** · Windows 10/11 · free and open source

Gruby is a voice-first AI companion that lives in your tray. Say **"Hey Gruby"** (or press **Ctrl+Alt+G**) and just talk to it. It can:

- 🗣️ **Chat naturally in real time.** It uses Google's Gemini Live, and you can interrupt it mid-sentence. It keeps listening until you say *"Gruby, stop listening"*.
- 😏 **Roast you, then help you.** Ask it to fix a bug and it'll mock your "error crisis" first, then actually fix it. That's the default *Roast buddy* personality (recommended for emotional damage). Prefer a different vibe? Settings → Voice & personality → **Personality**:
  - **Co-friend:** no roasts, just a fun, warm friend to hang out with.
  - **Hype:** your loudest cheerleader.
  - **Chill:** calm and low-stress.
  - **Pro:** a sharp right hand with a dry wit.

  The humor slider works with all of them.
- 👀 **See your screen**, either when you ask or as a live video ("watch my screen"). With screen video on, he gets a short replay of what you just did the moment you start talking, then 1 frame per second while you talk. *Max* detail streams 1 fps all the time, like AI Studio (Settings → Permissions & privacy). It also **chimes in on its own** when it's quiet and something's worth a comment.
- 🖱️ **Work on your PC while you keep using it.** Gruby clicks, scrolls and types straight into apps, even ones behind your current window, so your mouse and keyboard stay yours. Tell it "write this in Notepad" while you keep browsing. Its glowing purple ghost cursor shows what it's doing. If an app won't accept background input, Gruby waits until you pause, does the action, and hands your window back. It also knows hundreds of app shortcuts, manages windows, and asks before anything risky.
- 🧠 **Remember you:** one ongoing chat plus long-term memory, stored only on your PC.
- 🤖 **Spin up subagents in the chat.** For harder jobs (coding, files, research) Gruby starts a helper that gets the recent conversation plus a working note from Gruby. You see its card and progress right in the chat while you keep talking. By default it uses the newest Flash-Lite, and you can pick any other model your key has (Settings → Subagents).
- ⏰ **Automations.** "Remind me in 20 minutes", "every weekday at 9 tell me my todos", "when I open Spotify say hi", "when Windows starts open my mail". Gruby sets these up when you ask, or you add them on the **Automations** page. Triggers: a time, every N minutes, daily, Windows startup, Gruby start, opening the app, a window opening, going idle, coming back, and a file changing.
- 🧰 **Handy built-in tools:** calculator, unit and time-zone converter, dates, dice and coin, passwords (copied to the clipboard, never spoken), text transforms, battery, CPU, RAM, disks, network, top processes, wifi, recent files, brightness, dark/light mode, Settings pages, screenshots to a file, tiling two windows, web/YouTube/Maps search, notes and a todo list.
- 🧠 **Thinks hard when it matters.** The voice model is built for fast talk, so for math, code, plans and "why" questions Gruby first asks a stronger reasoning model (the newest Flash your key has), then answers in its own words. You can switch this off or pick the model in Settings → Brains. Each use is one extra request.
- 🎯 **Click by label.** "Click Sign in" makes Gruby find the real control with that text and click its center. No more missing by a few pixels.
- 🎬 **Documentaries about your bugs.** Once your bug is fixed, Gruby may narrate how you got there, nature-documentary style, then tell you how to avoid it next time. Rarely, and never when you're stressed.

## Install
1. Download **GrubySetup.exe** (or **Gruby.exe**) from the [Releases](../../releases) page.
2. Run it. It installs for your user only, so no admin rights are needed.
3. Get a **free Gemini API key** at [aistudio.google.com](https://aistudio.google.com/apikey) and paste it into Gruby's Settings.
4. **Teach it your voice** (Settings → Wake word → *Teach Gruby my voice*): say "Hey Gruby" 4 times. It takes about 20 seconds and runs fully offline, in any accent.
5. Say "Hey Gruby". 🎉

To open the dashboard later (chat, automations, memory, usage, activity log and settings), search **"Gruby"** in Windows Search.

Want Gruby ready whenever your PC is? Turn on **Settings → Startup → Start Gruby automatically when Windows starts**. It starts quietly in the tray, listening for "Hey Gruby".

Want to **watch Gruby work**? Turn on **Settings → Permissions & privacy → Hands-on mode**. His own purple cursor then glides slowly to everything he clicks and shows what he types, key by key, while he works through the app like a person would. Your own mouse and keyboard stay yours the whole time. It's slower but much more fun to watch. Off by default. In hands-on mode he opens apps the way you would, through Windows search, and types websites and searches into your browser's address bar in a new tab. You can set his cursor speed (1 = quick, 4 = slow and showy). Turn it on or off from the tray menu, or just say "do it with your cursor" / "do it fast". He picks up the change immediately, even mid-conversation.

**Sings and makes music.** Ask "sing me a song about my cat" and Gruby writes the lyrics, starts a beat (guitar or piano, bass, drums, fills, a chorus that lifts) and sings it with his own voice. He reads the lyrics once (quietly, you don't hear that take), the song is built in the background with his voice autotuned onto the melody, then he says "here's your song!" and it plays. It's saved to Music\Gruby Songs. Prefer a robot? Pick the "Robot singer" and he renders the lyrics with the Windows voice, autotuned onto the melody. Styles: pop, rock, chill, sad, hype, lullaby, campfire. He can also jam instrumentals, play notes on piano, drop sound effects (rimshot after a joke, sad trombone, airhorn, drumroll…), play rain/ocean/noise for focus, run a metronome and beep Morse code. The music is made on your PC; only his singing uses the normal voice connection.

**Plays games and scrolls for you.** "Play diep.io" makes Gruby play by himself: a fast local loop looks at the screen many times a second, aims, shoots, dodges, upgrades and respawns (grab the mouse or say "stop" to take over). In chess (chess.com, lichess) he reads the board and gets strong moves from a built-in chess engine, then drags the pieces himself. "Scroll shorts for me" moves to the next Short/Reel/TikTok when each one ends. He no longer answers "sure, let's go" (or "jasné, ideme na to") without doing anything: that gets caught in English, Slovak and Czech and he's told to act. If he keeps talking instead of acting on a long task, he backs off and stops instead of repeating the same line forever.

**Tools page.** The dashboard has its own Tools tab: write lyrics and make a song, a soundboard, jam buttons, ambience, on/off switches for every tool Gruby has, and your custom tools (see, delete, open the folder).

**Aims better and actually does it.** Gruby aims clicks with boxes measured on the newest picture he saw, so they land on the button, not next to it. And if he answers "sure, on it" to "click play" without touching anything, he gets nudged to do it for real.

**Handy extras.** Weather for any place (free Open-Meteo service), the color under your mouse, and tidying a messy Downloads folder into Images/Documents/Installers/… He shows you a preview first, and you can undo it.

**Your own tools.** Ask "make a tool that searches my school site for {topic}" and it's ready right away. You can also drop JSON files into the custom tools folder (Settings → Custom tools). There are four kinds:
- **open:** a link with placeholders.
- **recipe:** steps Gruby follows.
- **command:** PowerShell. Asks you first, and values are safely quoted.
- **http:** reads a URL.

**Plays board games properly.** Gruby marks out the board once, then moves by square ("e2 to e4"), either by holding and dragging the piece or by clicking the piece and then its square. This works for chess, checkers, tic-tac-toe, minesweeper and other grids, from white's or black's side.

**Looks before he clicks.** Gruby has to look at your screen before clicking anywhere by position. If his last look is old, he looks again first. After each click he checks whether anything changed, and if nothing did he says so instead of claiming it worked.

**Missions: he keeps going until it's done.** Say "play chess" and Gruby plays the whole game, move after move, until he wins, loses or you say "stop". The same works for any long job ("finish this level", "clean up my downloads folder"). Missions end on their own after 30 minutes by default, and say "stop" anytime (or press the emergency stop) to end one.

**Does several things at once.** "Open Spotify, play Avicii and open two tabs about skydiving" happens in one go. He opens Spotify straight on its search page, then presses play. He can also **point** at things on your screen ("where's the Bluetooth setting?") without clicking them.

**Honest about what he did.** After typing, Gruby checks that the text really landed in the field, and tells you when it didn't instead of pretending. Hard questions get a quick "think" with a time limit (Settings → Brains; 20 seconds by default), so he never thinks for minutes.

Don't want Gruby working in the background? Turn off **Settings → Permissions & privacy → Work in the background**. It will then bring the app forward for each action and give your window back afterwards.

## Privacy & safety
- The wake word is recognized **on your PC** by Gruby's built-in engine, trained on your own voice. No audio is sent anywhere until you activate Gruby.
- While active, audio only streams while you're actually talking. Screen video is **on by default** while you're talking to Gruby (never while he's waiting for "Hey Gruby"), and a 👁 badge shows when it's on. Turn it off or pick a detail level in Settings → Permissions & privacy. Only changed frames are sent. Password managers, private windows and apps you exclude are never captured.
- Your API key is encrypted with Windows DPAPI. These builds contain **no key**: everyone uses their own.
- Memories, chat history and logs stay in `%LOCALAPPDATA%\Gruby`. You can view, edit, export or delete them in the app.
- Risky actions always show an **on-screen approval**. Emergency stop: **Ctrl+Alt+Q**, or press **Esc three times**.
- Password managers and private browser windows are hidden from Gruby's screen view.

## Free tier friendly
Gruby keeps the conversation going with a rolling summary instead of re-sending the whole history. That keeps each voice turn to about 4–5k tokens, well inside the free tier (65K tokens/min for `gemini-4-live`). It only sends your mic audio while you speak, and only changed screen frames (about 250 tokens each). The **Usage** tab shows live token meters.

## Troubleshooting
- **Gruby wakes up when nobody called him:** once you've taught him your voice, Windows' recognizer can't wake him on its own anymore, and clicks or short noises are ignored. If it still happens, just ignore him. If nobody talks to him within about 12 seconds after a wake, he learns that sound and ignores it next time (up to 20 sounds; retraining your voice clears them).
- **"Hey Gruby" does nothing:** open Settings → Wake word → **Teach Gruby my voice** and use the *Test it* button. If it misses, raise *Wake sensitivity*. **Ctrl+Alt+G** always works. Optionally, Windows' own recognizer can listen too, if you install the speech pack (**PowerShell as Administrator**, then restart Gruby):
  ```powershell
  Add-WindowsCapability -Online -Name Language.Speech~~~en-US~0.0.1.0
  ```
  Also check Windows Settings → Privacy & security → Microphone → *Let desktop apps access your microphone* is **On**.
- **Gruby wakes up when you didn't call him:** lower *Wake sensitivity* (Settings → Wake word), or retrain somewhere quiet and say "Hey Gruby" the same way each time. Once your voice is trained, Windows' recognizer can no longer wake him on a guess.
- **Logs:** `%LOCALAPPDATA%\Gruby\logs\gruby.log`

## Build from source
```
dotnet publish src/Gruby.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```
To build the installer, run Inno Setup on `installer/Gruby.iss`. GitHub Actions builds and tests on every push, and every push to `main` publishes a new release automatically (with no key inside, ever).

Built in C#/.NET 10 (WPF). ⚠️ This is an early preview: expect rough edges and please open an issue.

## License
See [LICENSE](LICENSE).

be aware he can roast lol  also to be fine vitch this ima share my name vitch yall im Andrej 
