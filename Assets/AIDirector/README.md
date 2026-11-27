# AI Camera Director

A drop-in Unity package that gives a VR game **five extra spectator cameras** and an **AI that decides which one the
audience sees**, then **streams the result live** (YouTube, Twitch, any RTMP server) or records it to MP4.
The player's headset view is never touched: the director only controls the spectator feed.

```
           game (any Unity VR project)
                    │  DirectorAdapter (one small class per game; GenericXRAdapter works with none)
                    ▼
   DirectorFrame: player head/hands, play area, 8 semantic signals (interaction, dialogue, steering, aiming,
                  action, locomotion, scenic, intensity)
                    │
       ┌────────────┴─────────────┐
       ▼                          ▼
  ShotRig: 5 cameras         DirectorModel: softmax scorer
  Wide · Over-Shoulder ·     score = W·[1, signals] + v·[can see player, can see hands, framing]
  Close-Up · Cinematic · POV starts from cinematography rules, learns from a human operator
  + view-quality checks              │
       │                             ▼
       │                     AIDirector: pacing rules (min/max shot length, hysteresis, variety,
       │                     occlusion recovery, no ping-pong), hard cut or smooth blend
       ▼                             │
  program RenderTexture ◄────────────┘
       │──► Game view / desktop (with operator HUD)
       └──► DirectorStreamer ──► ffmpeg (x264 + AAC) ──► rtmp://…  or  program_*.mp4
```

## Use it in a game

1. Copy `Assets/AIDirector` into the project (Unity 2022.3+/Unity 6, URP or built-in).
2. Make ffmpeg available: put the binary in `<project>/Tools/ffmpeg/ffmpeg` (or `ffmpeg.exe`), or in
   `Assets/StreamingAssets/AIDirector/` for builds, or install it (`brew install ffmpeg`), or set the path in the panel.
3. Press **Play**. `AIDirectorBootstrap` spawns `[AIDirector]`, picks the best adapter, and the Game view shows the
   directed program feed. Nothing has to be added to a scene.

Without a game-specific adapter, `GenericXRAdapter` derives the signals from head/controller motion and buttons, so the
director works with any Unity XR game out of the box. A game adapter adds what only the game knows (who is talking,
what is being held, the vehicle). See `Assets/NorthStar/Scripts/AIDirector/NorthStarDirectorAdapter.cs` for a complete example (~330 lines).

```csharp
public class MyGameAdapter : AICameraDirector.DirectorAdapter
{
    public override int Priority => 100;                       // beats GenericXRAdapter (0)
    public override void Fill(DirectorFrame f, float dt)
    {
        f.HasSubject = true;
        f.HeadPosition = player.head.position; f.HeadRotation = player.head.rotation;
        f.Focus = player.HeldItemPosition;     f.HasFocus = player.IsHolding;
        f.AnchorPosition = car.position;       f.AnchorRotation = car.rotation; f.AnchorSize = 5;
        f[Signal.Interaction] = player.IsHolding ? 1 : 0;
        f[Signal.Action] = explosionPulse.Update(dt);
        ...
    }
}
```

## Controls

Game view (click it first so it has keyboard focus):

| Key | Action |
|---|---|
| `1` `2` `3` `4` `5` | Operator takes Wide / Over-Shoulder / Close-Up / Cinematic / POV (the AI learns from it) |
| `0` or `A` | Give control back to the AI (also automatic after 15 s without operator input) |
| `R` | Start / stop streaming (or recording) |
| `H` | Hide / show the HUD (the stream never contains the HUD) |
| `G` | Switch the Game view between program feed and player view |
| `L` | Learning from the operator on / off |

Clicking a preview tile also takes that shot. **Window → AI Director → Open Panel** has the same controls plus stream
settings and model management.

## Streaming

**Window → AI Director → Open Panel → Stream settings**

* Output **Rtmp**: pick YouTube or Twitch, paste the stream key, press **Go live** (or `R`).
  The key is stored in `UserSettings/AIDirectorStream.json`, which is git-ignored, and is masked in every log.
* Output **File**: records `program_<time>.mp4` into the session folder.
* 720p30 at 4.5 Mbit/s is the default; 1080p and other rates are in the panel.
* **Window → AI Director → Local RTMP Test Server → Start** runs an RTMP receiver on this machine and points the
  stream at it, so the whole live path can be tested without a real stream key. What it receives is saved to
  `AIDirectorSessions/rtmp_received_*.flv`.

How it works: the program camera renders into a RenderTexture; `AsyncGPUReadback` copies frames without stalling the
game; a video thread feeds ffmpeg raw frames at a fixed rate (repeating the last frame when the game drops below the
stream rate). An `OnAudioFilterRead` tap on the AudioListener sends the game's final mix to ffmpeg over a local TCP
socket. Both threads run on the wall clock, so sound and picture stay in sync even when the frame rate fluctuates.

## On a standalone headset (Quest)

If the game's adapter sets `RunOnDevice` (NorthStar does), the director also runs inside the Android build. There is
no ffmpeg on the headset, so `DirectorWebServer` serves the program feed instead:

| URL | |
|---|---|
| `http://<host>:8090/` | Viewer and control page: live feed, current shot and reason, signals, shot buttons |
| `/stream.mjpg` | MJPEG feed (browser, OBS Media Source, VLC, `ffmpeg -i`) |
| `/shot.mjpg?shot=0..4` | Live preview of one of the five shots (rendered only while someone watches it) |
| `/snapshot.jpg`, `/status`, `/events` | Latest frame, JSON state, JSON state pushed ~10×/s |
| `/select?shot=0..4`, `/auto` | Operator control (the AI learns from it) |

### Director dashboard (opens by itself)

`ai-multiview-director/` next to `Assets/` is the full control room: program monitor, all five shots live, the AI's
reasons and scores, operator control, translated subtitles and a viewer page. `Editor/DashboardLauncher.cs` starts its
bridge with Unity; the bridge finds the headset over USB (adb) or Wi-Fi (the game's UDP beacon on port 8091) and opens
the dashboard in the browser as soon as NorthStar starts on the headset. Window → AI Director → Dashboard has the
controls. Needs Node.js 18+. See `ai-multiview-director/README.md`.

On the headset, a popup in front of the player shows `http://<headset Wi-Fi IP>:8090` for 40 s after start-up
(hold the left thumbstick button to show it again). It is on a layer the spectator cameras never render.
Over USB, **Window → AI Director → Quest → Watch Stream (USB)** runs `adb forward tcp:8090 tcp:8090` and opens the
page. **Build and Run on Headset (USB)** builds and installs the game. On the headset the program camera renders at
960×540, up to 24 fps, only while a viewer is connected. The same server also runs in the editor.

## The AI

**Model** (`DirectorModel.cs`): multinomial logistic regression over the five shots. 45 shot×signal weights say which
shot suits which situation; 3 shared weights reward cameras that can see the player and the hands and frame them well.

**Hybrid learning**:
* Day one: the weights come from a hand-written prior (e.g. hands busy → close-up, dialogue/aiming →
  over-shoulder, big event or storm → wide, calm → cinematic).
* Online: while a human operator chooses shots, every 0.5 s is a training example (the operator's actual cut counts
  4× more than holding a shot). One SGD step on the cross-entropy, regularised toward the prior. The model is saved
  to `AIDirectorData/director_model.json` and loaded on the next Play.
* Offline: `python3 Assets/AIDirector/Training~/train_director.py` trains the same model on every logged
  `training.csv`, holds out whole sessions for testing, prints accuracy vs. the prior, and writes the same JSON.

**Policy** (`AIDirector.cs`, 10 Hz): scores are smoothed (~0.4 s), then cut only if the minimum shot length has passed
(3 s, 1 s after a big event, 7 s after a variety cut), another shot is better by a margin, and it is not the shot we
just left. Shots unused for a while get a variety bonus; a shot held past 14 s gets a growing penalty. If the live
camera loses sight of the player for 0.6 s, it cuts to the best camera that can see them. Each cut is logged with the
input that drove it ("dialogue", "scenic", "hands in view", "variety", "occluded").

## Logs and evaluation

Each Play writes `decisions.csv` (every cut and why), `ticks.csv` (10 Hz: live shot, AI's pick, probabilities, signals,
view quality) and `training.csv` (operator demonstrations), plus any recordings.
They go to `AIDirectorSessions/<time>/` (in the editor, next to `Assets/`; on a headset, under `Application.persistentDataPath`).

`python3 Assets/AIDirector/Training~/evaluate_director.py` prints a Markdown report per session: cuts per minute, shot
lengths, screen time per shot, how often the player was hidden, cut reasons, and AI-vs-operator agreement.

## Files

| File | Role |
|---|---|
| `Runtime/AIDirectorBootstrap.cs` | Auto-start on Play; picks the adapter |
| `Runtime/DirectorAdapter.cs` | The game interface + adapter discovery |
| `Runtime/GenericXRAdapter.cs` | Works with any Unity XR game |
| `Runtime/DirectorTypes.cs` | Shots, signals, DirectorFrame |
| `Runtime/ShotRig.cs` | The five cameras (incl. POV), view-quality checks, program output |
| `Runtime/DirectorModel.cs` | Learned scorer + prior + SGD + JSON |
| `Runtime/AIDirector.cs` | Decision loop, pacing, operator override, logging, keys |
| `Runtime/DirectorHud.cs` | Program feed on the desktop + operator HUD |
| `Runtime/DirectorStreamer.cs`, `DirectorAudioTap.cs`, `StreamSettings.cs` | ffmpeg RTMP/MP4 output |
| `Runtime/DirectorLog.cs` | CSV logs |
| `Editor/AIDirectorWindow.cs` | Window → AI Director panel and menus |
| `Editor/DashboardLauncher.cs` | Starts the director dashboard's bridge with Unity (Window → AI Director → Dashboard) |
| `Training~/` | Offline trainer and evaluator (Python; `~` keeps Unity from importing it) |

Disable it with **Window → AI Director → Enabled**. On standalone headset builds (Android) it stays off unless
PlayerPrefs `AIDirector.EnableOnDevice` = 1: spectator rendering and encoding belong on the PC.
