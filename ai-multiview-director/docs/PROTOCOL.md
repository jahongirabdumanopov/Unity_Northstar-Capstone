# Protocol

Three hops: **game** (DirectorWebServer, inside NorthStar) → **bridge** (Node.js on the computer) → **pages** (dashboard, viewer).

## 1. Game → bridge (HTTP on port 8090)

Served by `Assets/AIDirector/Runtime/DirectorWebServer.cs`, in the editor and on the headset. Shot numbers follow
`AICameraDirector.ShotId`: **0 Wide, 1 Over-Shoulder, 2 Close-Up, 3 Cinematic, 4 POV**.

| Request | Returns |
|---|---|
| `GET /status` | Status JSON (below) |
| `GET /events` | The same JSON as Server-Sent Events, ~10 per second (`data: {…}`), and `: paused` every 2 s while the game is paused |
| `GET /stream.mjpg` | Program feed, MJPEG (`multipart/x-mixed-replace; boundary=frame`, each part has `Content-Length`). 960×540, up to 24 fps on the headset |
| `GET /shot.mjpg?shot=N` | Preview of shot N, MJPEG. 320×180 at 5 fps on the headset (8 fps in the editor) |
| `GET /snapshot.jpg`, `GET /shot.jpg?shot=N` | Latest single frame |
| `GET /select?shot=N` | Operator takes shot N. The AI switches to *operator* mode and learns from it |
| `GET /auto` | Hand control back to the AI |
| `GET /` | The game's own simple viewer page |

Frames are rendered and encoded only while someone requests them: the program camera while `/stream.mjpg` has a client,
each preview camera while its `/shot.mjpg` has one.

**Beacon** (headset only): every 2 s a UDP broadcast to port **8091**, to `255.255.255.255` and the subnet's `.255`:
```json
{ "app": "ai-director", "v": 2, "game": "NorthStar", "port": 8090, "device": "Oculus Quest 3" }
```

### Status JSON
```json
{
  "v": 2, "game": "NorthStar", "t": 1792733308034, "frame": 48211, "fps": 71.8,
  "device": true, "deviceName": "Oculus Quest 3", "platform": "Android",
  "hasSubject": true, "loading": false,
  "mode": "auto", "live": 1, "liveName": "Over-Shoulder", "aiPick": 1,
  "reason": "dialogue", "confidence": 0.62, "shotSeconds": 4.3, "session": 412.5,
  "cuts": 57, "trainedSamples": 120, "learning": true, "agreement": 0.71,
  "viewers": 1, "previewViewers": 5, "previews": true,
  "shots": [ { "name": "Wide", "key": "wide", "p": 0.12, "visible": true, "hands": false, "framing": 0.41, "fov": 55 }, … ],
  "signals": { "interaction": 0, "dialogue": 0.92, "steering": 0, "aiming": 0, "action": 0.1, "locomotion": 0.05, "scenic": 0.03, "intensity": 0.2 }
}
```
- `mode`: `"auto"` (the AI cuts) or `"operator"` (a person picked; the AI learns and takes over again after 15 s idle).
- `reason`: why the live shot was chosen (`"dialogue"`, `"hands in view"`, `"occluded"`, `"variety (held 14s)"`, `"operator"`…).
- `aiPick`: what the AI would choose right now (in operator mode: its "shadow" choice).
- `shots[].p`: the AI's probability for each shot; `visible`: the camera can see the player.
- Builds from before the dashboard link have no `v`, `/events` or `/shot.mjpg`; the bridge then polls `/status` and shows the program feed only.

## 2. Bridge → pages (port 8080)

| | |
|---|---|
| `GET /`, `/viewer.html` | Dashboard, viewer page |
| `GET /feed/program.mjpg`, `/feed/shot/0..4.mjpg` | MJPEG relays for OBS / VLC |
| `GET /status` | Bridge state: `app: "ai-multiview-director-bridge"`, headset link, feeds, last game status |
| `POST /shutdown` | Unity stops the bridge it started (needs the `X-Bridge-Token` it passed in `BRIDGE_TOKEN`) |
| `ws /dashboard`, `ws /viewer` | JSON messages below |
| `ws /video` | Binary frames: byte 0 = feed (0 program, 1–5 shots 0–4), rest = one JPEG. Send `{"type":"sub","feeds":[0,1,2,3,4,5]}` to choose feeds |

### Bridge → page messages
| `type` | Fields | |
|---|---|---|
| `hello` | `link`, `feeds`, `translation`, `lan` | On connect, followed by the last `director` and caption |
| `link` | `link: { state, via, label, host, game, device, statusMode, hint, adb, usb, wifi, manual }` | `state`: `searching` · `connected` · `paused`; `via`: `usb` · `manual` · `wifi` · `editor` |
| `director` | the status JSON above + `srvT` | ~10 per second (viewers: 2 per second, shot name only) |
| `cut` | `from`, `to`, `fromName`, `toName`, `reason`, `mode`, `confidence` | The program shot changed |
| `mode` | `mode`, `reason` | AI ↔ operator |
| `feed` | `index`, `state` (`live` / `unsupported`) | A video feed started, or the game build doesn't have it |
| `pipeline` | `feeds: [{ id, subs, fps, kbps, live, unsupported }]`, `link`, `dropped` | Every second (dashboards) |
| `caption` | see captions below | |
| `audience` | `viewers`, `langs` | Dashboards only |

### Page → bridge messages
| Message | From | |
|---|---|---|
| `{"type":"select","shot":2}` | dashboard | Take a shot (forwarded as `GET /select?shot=2`) |
| `{"type":"auto"}` | dashboard | Hand control back to the AI |
| `{"type":"setHeadset","address":"192.168.0.42"}` | dashboard | Try this headset address (empty clears it) |
| `{"type":"langs","langs":["ko","fr"]}` | dashboard, viewer | Subtitle languages this page wants |
| `{"type":"say","text":"와, 대박!"}` | dashboard | Commentator line to caption and translate |
| `{"type":"ping","id":123.4}` | any | Answered with `pong` |

### `caption`
```json
{ "type": "caption", "id": 41, "kind": "commentator", "t": 1729650000045, "source": "ko", "text": "와, 대박!",
  "translations": { "en": "Wow, amazing!", "ja": "うわ、すごい！" }, "pending": [], "latencyMs": 820, "update": false }
```
A caption is sent at once with whatever translations are ready; the same `id` is sent again with `"update": true` when
the rest arrive. `offline: true` means some languages need the API key.
