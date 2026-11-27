# AI MultiView Director: dashboard for NorthStar

The director's control room for the NorthStar capstone build. The game's own AI director runs **inside the game on the
Quest** and cuts between the five spectator shots. This dashboard, on your computer, shows that live and lets you take
over.

| # | Shot | What it frames |
|---|---|---|
| 1 | **Wide** | The whole ship from behind and above |
| 2 | **Over-Shoulder** | Behind the player, looking where they look (or at whoever they talk to) |
| 3 | **Close-Up** | In front of the player, framing the hands and what they're using |
| 4 | **Cinematic** | Slow orbit and crane move around the player |
| 5 | **POV** | The player's own eyes, steadied for a screen |

```
 Quest (NorthStar + AI Director)                           your computer
 ┌──────────────────────────────┐   USB (adb) or Wi-Fi    ┌──────────────────────────┐       browser
 │ DirectorWebServer :8090      │ ──────────────────────► │ bridge (Node.js) :8080   │ ───►  dashboard  (director)
 │  program feed + 5 shot feeds │  status ~10/s, JPEGs    │  finds the headset,      │ ───►  viewer page (audience)
 │  status, take shot / auto    │ ◄────────────────────── │  relays video + commands │ ───►  OBS: /feed/program.mjpg
 │  UDP beacon :8091            │   1–5 / A from the page │  opens the dashboard     │
 └──────────────────────────────┘                         └──────────────────────────┘
```

## How it opens by itself

1. **Open the Unity project.** Unity starts the bridge in the background (`Assets/AIDirector/Editor/DashboardLauncher.cs`).
   The Console says `director dashboard ready at http://localhost:8080/`.
2. **Start NorthStar on the headset**: Window › AI Director › Quest › Build and Run on Headset (USB), or launch the
   installed app from the headset's library.
3. As soon as the game answers, the bridge **opens the dashboard in your browser**. Nothing to click.
   (If a dashboard tab is already open, it simply connects in place.)

The bridge looks for the game every second, in this order:

| Link | How it's found | Needs |
|---|---|---|
| **USB** | `adb forward tcp:18090 tcp:8090`, done for you | USB cable, USB debugging allowed in the headset (accept the prompt once) |
| **Typed address** | the headset's IP typed on the dashboard (Headset link panel) or `HEADSET=` in `bridge/.env` | same network |
| **Wi-Fi** | the game broadcasts "I'm here" on UDP 8091 every 2 s | same Wi-Fi, network allows broadcasts |
| **Unity Play mode** | `localhost:8090` | nothing (the dashboard doesn't pop up for Play mode unless you turn that on) |

USB is the most reliable for demos: campus Wi-Fi often blocks devices from seeing each other.

## Using the dashboard

- **Program monitor**: what the audience sees, with the AI's reason for the current shot ("dialogue", "hands in view", "occluded"…).
- **Multiview**: a live preview of all five shots, the AI's score for each (bar under the tile), and an **AI pick** tag.
- **Take a shot**: click a tile or press `1`–`5`. The AI switches to learning from you. `A` (or `0`) hands control back.
  The game also hands control back by itself after 15 s without input.
- **What the AI sees**: the eight signals the AI scores shots with (hands busy, dialogue, steering, aiming, action, walking, scenic, rough sea).
- **Camera previews** switch: each preview is an extra camera the headset renders (5 fps, 320×180). Turn it off if the
  headset's frame rate drops. The program feed is unaffected.
- **Translation** tab: type or speak commentator lines; every viewer gets them as subtitles in their own language.
- **Viewer page** for the audience: `http://<this computer's IP>:8080/viewer.html`.
- **OBS**: add a *Media Source*, untick *Local File*, input `http://localhost:8080/feed/program.mjpg`.

## Install (one time)

- **Node.js 18 or newer**: <https://nodejs.org> → **LTS** → install with the defaults, then restart Unity.
  That's all: the bridge has no packages to install.
- **adb** is found automatically (Unity's Android SDK copy, Android Studio, or Homebrew).
- **Rebuild the APK once** (Window › AI Director › Quest › Build and Run) so the headset serves the five shot previews.
  An older build still works, but shows only the program feed and the tiles say *REBUILD APK*.

## Without Unity open

Double-click **`start-bridge.command`** (Mac; the first time: right-click › Open) or `start-bridge.bat` (Windows), or run
`./start-bridge.sh`. Leave the window open. It behaves exactly the same.

## Menus in Unity

**Window › AI Director › Dashboard**: Open Dashboard · Start Bridge · Stop Bridge · Show Bridge Log ·
Start Automatically with Unity (on) · Also Open on Play in the Editor (off).

## Settings (`bridge/.env`, optional)

Copy `bridge/.env.example` to `bridge/.env`:

| Setting | Default | |
|---|---|---|
| `AUTO_OPEN` | `1` | Open the dashboard when the game starts on the headset |
| `AUTO_OPEN_EDITOR` | `0` | Also open it on Play in the editor (Unity's menu sets this for you) |
| `HEADSET` | | Headset address if it isn't found, e.g. `192.168.0.42` (the popup in the headset shows it) |
| `ADB` | | Full path of adb if it isn't found |
| `PORT` | `8080` | Dashboard port |
| `ANTHROPIC_API_KEY` | | Translate any commentator line into any language (otherwise: built-in quick lines in KO/JA/ES/ZH/EN) |

## Files

| | |
|---|---|
| `bridge/server.js` | Web server for the pages, WebSockets, auto-open, OBS feed |
| `bridge/headset.js` | Finds the game (USB / typed / Wi-Fi / editor), status stream, video relay, commands |
| `bridge/ws-lite.js` | Built-in WebSocket server (so nothing needs installing) |
| `bridge/captions.js` | Commentator captions and translation |
| `dashboard/index.html`, `app.js`, `styles.css` | Director dashboard |
| `dashboard/viewer.html` | Viewer page |
| `docs/PROTOCOL.md` | Every endpoint and message |
| `_original-arena-version/` | The earlier 4-camera arena prototype (MediaMTX, mock game, arena Unity scripts), kept for reference |

In the game: `Assets/AIDirector/Runtime/DirectorWebServer.cs` (feeds, status, beacon), `ShotRig.cs` / `AIDirector.cs`
(previews render on the headset only while the dashboard watches), `Editor/DashboardLauncher.cs` (starts the bridge).

## Troubleshooting

| Problem | Fix |
|---|---|
| Console: *Node.js not found* | Install Node.js LTS, restart Unity. |
| Dashboard says *The bridge isn't running* | Window › AI Director › Dashboard › Start Bridge, or run `start-bridge`. See Show Bridge Log. |
| *Looking for the headset…* forever (USB) | Put the headset on and accept **Allow USB debugging**. Check `adb devices` lists it as `device`. |
| *Looking for the headset…* forever (Wi-Fi) | Same Wi-Fi? Type the address from the headset's popup into **Headset Wi-Fi address**. Or use USB. |
| Tiles say *REBUILD APK* | The APK predates the dashboard link. Build and Run once. |
| *Paused* | The headset was taken off or the app went to the background. It resumes by itself. |
| Headset frame rate drops | Turn **Camera previews** off. |
| Port 8080 busy | Set `PORT=8081` in `bridge/.env`. |
