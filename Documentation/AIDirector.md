# AI-Driven Multi-View Camera Director for NorthStar

Builds on Assignment 3 Task 1 (`ControlRoom_Task1.md`): Task 1 extracts every game variable and renders every
camera view. This step adds **four broadcast cameras**, an **AI director** that picks the best one for each moment,
and **live streaming** of the directed feed. The player's headset view is unaffected.

The director is a separate, game-agnostic package (`Assets/AIDirector/`, see its `README.md`). NorthStar is connected
to it by one class, `Assets/NorthStar/Scripts/ControlRoom/NorthStarDirectorAdapter.cs`. The same package also runs
on any other Unity VR game through its generic XR adapter.

## Run it on the Quest (no PC needed)

Everything runs inside the headset: the game, the AI director, and the stream server. A Mac, laptop or phone only
watches.

1. Plug the Quest in over USB (developer mode on, USB debugging allowed in the headset).
2. Unity: **Window → AI Director → Quest → Build and Run on Headset (USB)**. This builds the APK, installs it and launches it.
3. Watch on the Mac: **Window → AI Director → Quest → Watch Stream (USB)**. This runs `adb forward tcp:8090 tcp:8090` and
   opens `http://localhost:8090/`. On the page you see the AI-directed feed, which camera is live and why, and what
   the AI is reading. Buttons 1–4 (or keys 1–4) take a shot, and the AI learns from it. "Let the AI direct" hands back
   control.
4. Over Wi-Fi: **Quest → Show Wi-Fi Viewer Address** gives `http://<headset-ip>:8090/` for any device on the same network.
   The feed is also plain MJPEG at `/stream.mjpg`, so OBS (Media Source), VLC or ffmpeg can pull it.

On the headset the director runs in a light mode: no preview monitors, and the program camera renders at
960×540, up to 24 fps, only while at least one viewer is connected. JPEG encoding runs on a worker thread. When nobody
is watching it costs only a few raycasts per tick. It also switches off the Task 1 rig's 13 monitor cameras, which
saves GPU time compared with the previous build.

## Run it in the Unity editor

1. Open `Assets/NorthStar/Scenes/#GameplayBeats/FreeSailing.unity` (or `Launch.unity`) and press **Play**
   (Quest over Link on Windows, or the Meta XR Simulator; on a Mac without either, the director still runs but the
   player does not move).
2. The Game view now shows the **program feed** with an operator HUD: four live previews with the AI's probability
   for each, the eight signals it is reading, why it made the last cut, and the stream controls.
3. **Window → AI Director → Open Panel** for stream settings (YouTube/Twitch key, 720p/1080p, bitrate) and model tools.
4. Press **R** (or **Go live**) to stream, or record an MP4 when the output is set to File.

## The four cameras

| # | Shot | Placement in NorthStar | Used when |
|---|---|---|---|
| 1 | **Wide** | Behind and above the Polaris's stern quarter (~0.75 × ship length), slow drift | Big moments (harpoon fired, boat starts/stops), storms, steering |
| 2 | **Over-Shoulder** | Just behind the player's shoulder, looking where they look, or at the NPC talking / down the harpoon barrel | Dialogue, aiming, walking |
| 3 | **Close-Up** | In front of the player, framing hands and face | Holding objects, ropes, cranks, levers |
| 4 | **Cinematic** | 6 m crane/orbit around the player, rising and falling | Calm sailing |

All four keep within ~45 m of the ship, because NorthStar only draws the ocean within a fixed radius of each camera.
Player-relative cameras pull in in front of sails and walls; a camera that loses sight of the player is cut away from
within 0.6 s.

## What the adapter reads from NorthStar

| Signal | Source |
|---|---|
| Interaction | `ControlRoomContext.HeldGrabbables`, any `BaseJointInteractable` being grabbed except the wheel |
| Steering | the wheel's joint interactable (`WheelController.m_interactable`) is grabbed |
| Aiming | player within 1.6 m of a `Harpoon` and operating it; stronger when its state is `Armed`. The over-shoulder shot then looks down `BoltSpawnPoint.forward` |
| Dialogue | a new subtitle line appears, for roughly as long as it takes to say it. The look target is the nearest `NpcController` |
| Action (pulse) | `Harpoon.OnFire`, harpoon `Airborne`, boat started/stopped, task started/ended, plus any game `UnityEvent` named like fire/hit/splash/press/pull (via the Task 1 `UnityEventTap`), and teleports |
| Locomotion | the player's horizontal head speed |
| Intensity | the ship's roll/pitch and turn rate from `FakeMovement` |
| Scenic | sailing with nothing else going on |

NorthStar keeps the ship still for physics and moves it only for rendering (`FakeMovement`); the adapter maps the
camera poses into render space just before drawing, the same way `SpectatorCameraRig` does.

While the director runs, the Task 1 rig keeps logging all of its telemetry, but its program camera, its 13 monitor
renders and its number-key controls are switched off, so the two directors don't conflict and GPU time isn't wasted.
Every cut is also written to the Task 1 `events.csv` as `ai_cut` / `operator_cut`.

## Teaching the AI (imitation learning)

1. Play and direct by hand with keys **1–4** (or click a preview). The HUD shows "OPERATOR (AI learning)" and what
   the AI would have picked. Press **0** to hand back control (it also returns automatically after 15 s).
2. Each choice updates the model immediately and is logged to `director/training.csv`.
3. For a cleaner model, train offline on all sessions:
   `python3 Assets/AIDirector/Training~/train_director.py`
   This reports held-out accuracy against the rule-based prior and writes `AIDirectorData/director_model.json`.
4. Evaluate: `python3 Assets/AIDirector/Training~/evaluate_director.py`, which reports cuts per minute, shot lengths,
   screen time per shot, how often the player was hidden, cut reasons, and AI–operator agreement.

## Test results (16 Oct 2026, Unity 6000.0.59f2, MacBook Pro M-series, no headset)

| Check | Result |
|---|---|
| Compiles in Unity, no new console errors | ✔ (remaining errors are pre-existing Meta SDK messages about having no XR runtime) |
| Adapter discovery | `NorthStarDirectorAdapter` chosen over `GenericXRAdapter` automatically |
| AI cuts with explanations | ✔ e.g. "dialogue", "scenic", "variety (held 16s)" |
| Pacing on an idle ship | First run: median shot 3.1 s (ping-pong). After the return penalty and variety hold: Wide ↔ Cinematic every ~16 s |
| Player hidden from the live camera | 0.3–1.2 % of the time |
| Operator override + online learning | ✔ samples logged, the AI's "shadow" pick shown, auto-return after 15 s |
| MP4 recording | 1280×720 H.264 + 48 kHz stereo AAC, game audio present, video/audio duration differ by 0.03 s over 47.6 s |
| Live RTMP | Streamed to the local RTMP test server: 1068 frames = 35.6 s received, H.264 + AAC, stream key masked in logs |
| Offline trainer | On synthetic operator data: held-out accuracy 40 % (prior) → 86 % (trained) |

To do with a headset: tune the prior and pacing on real play (grabs, harpoon, dialogue), then collect operator
sessions from the team and train offline.
