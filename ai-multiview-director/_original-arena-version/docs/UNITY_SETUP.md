# Connecting the Unity game

Goal: the Unity build replaces `mock/arena.html`. It sends the same telemetry and publishes the same four
cameras (cam1–cam4), so the dashboard, viewer page and bridge work without changes.

Tested script targets: Unity 2022.3 LTS or newer (uses `FindObjectsByType`; on 2021.3 use 2021.3.18+), Windows standalone / PC VR.
Not for WebGL builds (WebGL can't open raw WebSockets from a background thread or run FFmpeg).

## 1. Copy the scripts

Copy everything in `unity/` into your project, e.g. `Assets/Scripts/MultiView/`:

| Script | Put it on | Job |
|---|---|---|
| `TelemetryBridge.cs` | an empty GameObject `TelemetryBridge` | Sends state + events, receives director commands |
| `PlayerTelemetrySource.cs` | every player / avatar root | Holds id, name, team, hp, kills, deaths, alive |
| `MultiViewCameraRig.cs` | an empty GameObject `SpectatorRig` | Renders 4 spectator cameras into RenderTextures without hurting VR fps |
| `FocusCameras.cs` | the same `SpectatorRig` | Moves the Follow and First person cameras to the player the director picks |
| `FFmpegStreamer.cs` | the same `SpectatorRig` | Encodes each RenderTexture and publishes it to MediaMTX |

## 2. Build the spectator rig

1. Create 4 cameras as children of `SpectatorRig` (not the VR camera!):
   - **cam1 Overhead**: high above the arena looking down (e.g. position (0, 42, 17), looking at the center).
   - **cam2 Follow**: any position; FocusCameras moves it.
   - **cam3 First person**: any position; FocusCameras moves it.
   - **cam4 Wide orbit**: wide establishing shot (you can animate it slowly around the arena).
2. On each spectator camera: remove any `AudioListener`, and set **Target Eye = None (Main Display)**.
3. `MultiViewCameraRig` → **Feeds**: add 4 entries with ids `cam1`, `cam2`, `cam3`, `cam4` and drag in the matching camera.
   Resolution 1280×720 and Target Fps 30 are good defaults. Use **Spectator Culling Mask** to hide first-person hands or VR UI.
4. `FocusCameras` → drag cam2 into **Follow Camera** and cam3 into **Pov Camera**. Set **Obstacles** to your wall/terrain layers.
5. `FFmpegStreamer` → **Rig** = SpectatorRig. Leave Media Host `127.0.0.1` if MediaMTX runs on the game PC.
   Tick **Use Nvenc** on NVIDIA GPUs (much lower CPU use).

## 3. Telemetry

1. `TelemetryBridge` → **Url** `ws://127.0.0.1:8080/game` (or the bridge PC's address).
   Drag `SpectatorRig` into **Camera Rig** and **Focus Cameras**.
2. **Teams**: keep `V`/Vanta and `E`/Ember or rename them. `PlayerTelemetrySource.teamId` must match a team id.
3. Add `PlayerTelemetrySource` to each player: unique `playerId` (p1, p2, …), `displayName`, `teamId`,
   and optionally `head` (eye transform for the first-person camera).
4. From your game code, keep the numbers current and report events:

```csharp
var tb = TelemetryBridge.Instance;

// every frame / when they change
tb.timeLeftSeconds = matchTimer;
tb.teams[0].score = vantaScore;  tb.teams[0].core = vantaCaptureProgress;   // 0–100
tb.teams[1].score = emberScore;  tb.teams[1].core = emberCaptureProgress;
tb.coreContested = bothTeamsInZone;
player.hp = health; player.alive = health > 0; player.engagedWith = currentTarget ? currentTarget.playerId : "";

// when something happens
tb.ReportKill(killer.playerId, victim.playerId, killer.streak);  // also update kills/deaths on both PlayerTelemetrySource
tb.ReportCapture("V");
tb.ReportContest();
tb.matchStatus = "ended"; tb.ReportMatchEnd("V", "12–9");       // winner null for a draw
tb.matchStatus = "live";  tb.ReportMatchStart();
```

The AI director reacts to these events (cuts to the killer, to the Core, picks duels from `engagedWith`), and the bridge
turns them into auto-commentary subtitles. With `ReportKill` alone you already get a working demo.

## 4. Test

1. Start MediaMTX and the bridge (see the main README). **Close `mock/arena.html`** so only one game is connected.
2. Press Play in Unity. The Console shows `[TelemetryBridge] connected` and `[FFmpegStreamer] cam1 → rtsp://…` ×4.
3. Open the dashboard: **Game** dot green, **Video 4/4**, the Players panel fills in.
4. Click a player on the dashboard: the Follow / First person cameras in Unity jump to them.

## Performance tips (VR)

- Keep the headset at its frame rate first. If it drops, lower the rig to 960×540 or 24 fps, or tick Use Nvenc.
- `MultiViewCameraRig` staggers the 4 cameras across frames; turn **Prioritise Active Camera** on only if the on-air
  camera looks choppy.
- In the Unity profiler, `AsyncGPUReadback` should never block the main thread. If it does, lower the resolution.

## Alternatives for video

If FFmpeg is not an option:
- **OBS Studio** with the Spout2 plugin (and KlakSpout in Unity): publish each camera with WHIP to `http://<pc>:8889/camN/whip`.
- **Unity Render Streaming**: works, but it uses its own signaling instead of MediaMTX, so the dashboard's video
  tiles would need its JavaScript client instead of WHEP.
