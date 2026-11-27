# AI MultiView Director

Live multi-camera streaming from a VR game to a web director dashboard, with an AI auto-director,
telemetry overlays kept in sync with the video, and live translated subtitles for viewers.

```
                         VIDEO  (WebRTC, ~150–400 ms)
 VR game ── cam1..cam4 ──► MediaMTX ──────────────────────────► Dashboard  (director)
 (Unity or   (RTSP/WHIP)     :8889                          └─► Viewer page (audience)
  mock)
    │                     TELEMETRY + EVENTS  (WebSocket, ~5 ms)
    └── ws://…:8080/game ─► Bridge (Node.js) ─────────────────► Dashboard / Viewer
        ◄── setFocus, setActiveCamera ──┘   └ builds captions + translations
```

The dashboard holds telemetry, events and subtitles back by the measured video delay, so
the kill feed and subtitles land at the same moment as the picture.

---

## What's in this folder

| Folder / file | What it is |
|---|---|
| `start-bridge.bat` / `.sh` | Starts the bridge (installs its packages the first time) |
| `start-mediamtx.bat` / `.sh` | Starts the MediaMTX video server (after you download it, see below) |
| `bridge/` | Node.js server: serves the web pages, relays game ↔ dashboard messages, builds captions and translations |
| `dashboard/index.html` | **Director dashboard**: program monitor, 4-camera multiview, AI director, players, pipeline, Translation tab |
| `dashboard/viewer.html` | **Viewer page**: what the audience watches. The program feed plus subtitles in the language each viewer picks |
| `mock/arena.html` | **Mock VR game**: a 3v3 match in the browser that streams 4 real cameras + telemetry exactly like the Unity build |
| `mock/fake_cameras.*` | Optional: 4 FFmpeg test-pattern cameras (video only) |
| `unity/` | C# scripts for the real game: telemetry, camera rig, follow/POV cameras, FFmpeg video streamer |
| `mediamtx/` | Put the MediaMTX program here. Its own default settings already match this project |
| `docs/PROTOCOL.md` | Every message format (game ↔ bridge ↔ pages) |
| `docs/UNITY_SETUP.md` | Step-by-step guide for connecting the Unity game |

---

## 1. Install (one time)

1. **Node.js 18 or newer**: <https://nodejs.org> → download **LTS** → install with the defaults.
2. **MediaMTX**: open <https://github.com/bluenviron/mediamtx/releases>, download the newest file for your system
   (Windows: `mediamtx_vX.Y.Z_windows_amd64.zip`), and unzip it **into the `mediamtx` folder** of this project,
   so that `mediamtx/mediamtx.exe` (or `mediamtx/mediamtx` on Mac/Linux) exists.
3. **Chrome or Edge**: needed for the microphone feature. Everything else also works in Firefox and Safari.
4. **FFmpeg**: only needed for the Unity video streamer or `fake_cameras`. Windows: `winget install Gyan.FFmpeg`.

## 2. Run the whole system without Unity (5 minutes)

1. Double-click **`start-mediamtx.bat`** (Mac/Linux: `./start-mediamtx.sh`). Leave the window open.
2. Double-click **`start-bridge.bat`** (Mac/Linux: `./start-bridge.sh`). Leave it open. It prints the addresses to use.
3. In Chrome, open these three pages, **each in its own window** (browsers slow down hidden tabs):
   - Mock game: <http://localhost:8080/mock/arena.html>. All 4 cameras should say **PUBLISHING**.
   - Dashboard: <http://localhost:8080/>. The 4 tiles show live video, and the AI director starts cutting.
   - Viewer: <http://localhost:8080/viewer.html>. Shows the on-air camera with subtitles. Pick a language at the top.

What to try on the dashboard:
- Click a tile or press `1`–`4` to cut. `A` switches the AI director back on.
- Click a player in the Players panel: the mock game's Follow and First person cameras move to that player.
- **Pipeline** panel: turn *Sync telemetry to video* off and watch the kill feed arrive before the picture.
- **Translation** tab: press *Start microphone* and talk (or type), and watch the viewer page subtitle it.

> No MediaMTX yet? Everything still runs. Camera tiles show a live **telemetry preview** (a top-down map
> drawn from game data) instead of video.

## 3. Connect the real Unity game

Follow **[docs/UNITY_SETUP.md](docs/UNITY_SETUP.md)**. In short:
1. Copy the `unity/*.cs` scripts into the Unity project's `Assets/Scripts`.
2. Add `TelemetryBridge`, `MultiViewCameraRig` (4 cameras: cam1–cam4), `FocusCameras` and `FFmpegStreamer` to the scene.
3. Put `PlayerTelemetrySource` on every player and call `TelemetryBridge.Instance.ReportKill(...)` etc. from game code.
4. Close the mock game page and press Play. The dashboard needs no changes, because the game sends the same JSON the mock does.

## 4. Running on several computers (demo day)

Usually: **game PC** runs Unity + MediaMTX + bridge. Other laptops only open web pages.

1. Find the game PC's address: the bridge prints it on start (`On your network: http://192.168.x.x:8080/`).
2. Edit `mediamtx/mediamtx.yml`: find `webrtcAdditionalHosts: []` and change it to `webrtcAdditionalHosts: [192.168.x.x]`.
3. Allow these ports in the game PC's firewall (Windows asks the first time; click **Allow**):
   **8080** (pages + bridge), **8889** (video, WebRTC), **8189 UDP** (video, WebRTC), **8554** (RTSP from Unity).
4. On other laptops open `http://192.168.x.x:8080/` (dashboard) or `http://192.168.x.x:8080/viewer.html`.
5. If MediaMTX runs on a different PC than the bridge, add `?media=http://<mediamtx-pc>:8889` to the page address.
6. In Unity, set `TelemetryBridge > Url` to `ws://192.168.x.x:8080/game` if the bridge isn't on the game PC.

The microphone only works on `http://localhost` or `https://`, so run the Translation tab's mic on the game PC itself
(or put the site behind HTTPS).

## 5. Translation

| Languages | How | Cost |
|---|---|---|
| Korean, Japanese, Spanish, Chinese, English | Built in: auto commentary and quick lines | Free, works offline |
| Any typed or spoken line, and every other language (French, Arabic, …) | Claude API, called by the bridge | Billed to the API key's account |

To turn on full translation: copy `bridge/.env.example` to `bridge/.env` and set `ANTHROPIC_API_KEY=` (create a key at
<https://console.anthropic.com>). Restart the bridge. It prints `Translation: Claude API` when it's on.
Translations are made **once per line** for all requested languages and cached, then sent to every viewer, so
100 viewers cost the same as 1. Never commit `.env` or share the key.

## 6. Ports

| Port | Used by |
|---|---|
| 8080 | Bridge: web pages + WebSockets (`/game`, `/dashboard`, `/viewer`) + `/status` |
| 8889 | MediaMTX WebRTC: `…/camN/whep` (watch) and `…/camN/whip` (publish) |
| 8189/udp | MediaMTX WebRTC media |
| 8554 | MediaMTX RTSP: Unity's FFmpegStreamer publishes here |

Health check: <http://localhost:8080/status> shows what's connected and the last telemetry message.
MediaMTX check: <http://localhost:9997/v3/paths/list> (if its API is enabled) or open <http://localhost:8889/cam1> to watch one camera directly.

## 7. Troubleshooting

| Problem | Fix |
|---|---|
| `'node' is not recognized` | Install Node.js, then close and reopen the window. |
| Dashboard top bar: **Bridge** dot grey | The bridge window was closed or crashed. Run `start-bridge` again. |
| **Game** dot grey | Mock game page not open / Unity not playing / wrong `TelemetryBridge > Url`. |
| Tiles say **NO VIDEO** | MediaMTX isn't running, or nothing publishes cam1–cam4. Check the mock game page says PUBLISHING. |
| Video works on the game PC but not on other laptops | Set `webrtcAdditionalHosts` (section 4) and allow port 8189 UDP. |
| Mock game says **MEDIAMTX NOT REACHABLE** | Start MediaMTX first. Page opened with `?nopublish` disables video on purpose. |
| Subtitles show English instead of the chosen language | That language needs the API key (section 5). |
| Microphone does nothing | Use Chrome/Edge on `http://localhost:8080`, and allow the microphone in the address bar. |
| Unity: `could not start ffmpeg` | Install FFmpeg, or set `FFmpegStreamer > Ffmpeg Path` to the full path of ffmpeg.exe. |
| Unity video upside down | Toggle `FFmpegStreamer > Flip Vertically`. |
