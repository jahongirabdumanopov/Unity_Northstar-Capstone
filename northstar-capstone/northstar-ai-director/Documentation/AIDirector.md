# AI-Directed Live Stream for NorthStar (all on Meta Quest)

This branch (`ai-director-clean`) is **Meta's original NorthStar** (`upstream/main`, commit `e6216703`) with exactly one
addition: an AI camera director for spectators. The player's view, models, audio, interactions and story are
unchanged. The only thing the player sees is a short popup at start-up with the stream address.

Everything runs on the headset; no PC is needed:

```
Quest 3 ── NorthStar (unchanged) ──► game state (read-only)
       └─ AI Director ─► 5 spectator cameras ─► AI picks the live shot ─► built-in web server :8090 (video + sound)
                                                                              │
             viewers' browsers on the same Wi-Fi ◄── http://<quest-ip>:8090 ──┘
```

## What was added (and nothing else)

| Path | What it is |
|---|---|
| `Assets/AIDirector/` | The AI Director package: 5 cameras, AI model, pacing rules, viewer web server (video and game sound), address popup, editor tools |
| `Assets/NorthStar/Scripts/AIDirector/NorthStarDirectorAdapter.cs` | Reads NorthStar's state (grabs, wheel, harpoon, subtitles, ship motion, story tasks) for the AI. It changes nothing in the game |
| `Assets/NorthStar/Scripts/AIDirector/NorthStarSpectatorHead.cs` | Gives the player a head **for the spectator cameras only** (see below) |
| `AIDirectorData/director_model.json` | The AI's shot-selection weights (starts from the built-in cinematography rules) |
| `ProjectSettings/ProjectSettings.asset` | One line: `androidUseCustomKeystore: 0`. The original repo expects a private signing key that is not included, so the APK is signed with Unity's debug key |

## Using it

1. Install `Builds/NorthStar-AIDirector.apk` on the Quest (Meta Quest Developer Hub → drag the APK in, or Unity →
   **Window → AI Director → Quest → Build and Run on Headset (USB)**).
2. Start NorthStar on the Quest. For 40 seconds a popup shows **`http://<quest-ip>:8090`**. Hold the left thumbstick
   button to show it again.
3. Viewers on the **same Wi-Fi** open that address in any browser (laptop, phone, tablet). They see the AI-directed
   feed, which camera is live, why the AI chose it, and the signals it is reading. Buttons 1–5 let a human take a
   shot (the AI learns from it), and "Let the AI direct" hands back control.
4. Over USB without Wi-Fi: Unity → **Window → AI Director → Quest → Watch Stream (USB)** (runs `adb forward` and opens
   `http://localhost:8090`).

Notes:
* The Quest pauses the game when the headset is taken off; the stream pauses too and the viewer page shows "Paused".
* Some school or office Wi-Fi networks block device-to-device traffic (client isolation). A phone hotspot or home
  router works.
* The video is MJPEG, 960×540, up to 24 fps (also at `/stream.mjpg` for OBS, VLC or ffmpeg).
* **Sound:** press **Sound on** on the viewer page (browsers only start audio after a click) to hear the game's audio,
  including the character voices, a fraction of a second behind the picture. The audio tap is attached to the game's
  audio listener only while a viewer has sound on and only reads the mix; the game's own audio is never changed. The
  voice recordings themselves are the generated placeholder voice-over that ships in Meta's open-source project.

## The five cameras

| # | Shot | Placement | Used when |
|---|---|---|---|
| 1 | Wide | Behind and above the Polaris's stern quarter, slow drift | Big moments (harpoon fired, boat starts/stops), storms, steering |
| 2 | Over-Shoulder | Behind the player's shoulder, looking where they look, or at the NPC talking, or down the harpoon barrel | Dialogue, aiming, walking |
| 3 | Close-Up | In front of the player, framing hands and face | Holding ropes, cranks, levers, objects |
| 4 | Cinematic | 6 m crane/orbit around the player | Calm sailing |
| 5 | POV | The player's own eyes, horizon levelled and head shake smoothed, 85° | Aiming, steering, walking, hands busy |

**The player's head.** NorthStar's player model contains a head, hair and eyes, but the game switches them off because the
player's own camera sits inside it. For the spectator cameras the director draws a second copy of those meshes on a
spectator-only layer (layer 30, unused by the game). The copy shares the model's own bones, so it follows the tracked head
exactly. The player's cameras never draw that layer, so the player's view is unchanged, and the POV camera hides it
(it sits inside the head).

They are ordinary off-screen cameras (`allowXRRendering = false`), so they never draw into the headset. On the Quest
they render only while at least one viewer is connected, and then only the live shot, at 960×540 and up to 24 fps.

## The AI

* **Signals from the game** (0–1): interaction, dialogue, steering, aiming, action (event pulses), locomotion,
  intensity (ship motion), scenic.
* **Model:** a softmax scorer over the five shots, `score = W·[1, signals] + v·[sees player, sees hands, framing]`. It
  starts from cinematography rules (hands busy → close-up; dialogue/aiming → over-shoulder; big event or storm → wide;
  calm → cinematic).
* **Learning:** when a viewer or operator takes a shot, that choice is a training example (online imitation learning).
  `Assets/AIDirector/Training~/train_director.py` trains the same model offline from logged sessions.
* **Pacing:** minimum shot length (3 s; 1 s after a big event; 7 s after a variety cut), hysteresis, no ping-pong,
  variety bonus, a penalty for holding a shot past 14 s, and an occlusion cut within 0.6 s if the camera loses the
  player. Each cut is explained ("dialogue", "scenic", "hands in view", …).

## Editor tools (Window → AI Director)

* **Open Panel**: live control, stream settings (also RTMP/MP4 from the editor through ffmpeg), model tools.
* **Quest**: Build APK; Build and Run on Headset (USB); Watch Stream (USB); Show Wi-Fi Viewer Address; Show Headset
  Frame Rate; Save Full Headset Log to File.
