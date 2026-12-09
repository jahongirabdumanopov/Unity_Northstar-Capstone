# North Star AI Director: training data

Data for `Assets/AIDirector/Training~/train_director.py`. Every `training.csv` uses the column layout
that `DirectorLog.cs` writes, so the trainer reads it without changes.

## What's inside

| Folder / file | What it is | Size |
|---|---|---|
| `real_sessions/` | Your own operator demonstrations: 18 sessions from `AIDirectorSessions/` plus 2 older `ControlRoomSessions/` ones converted to the current format | 20 sessions, 763 rows (about 6 min) |
| `synthetic_sessions/` | Generated North Star playthroughs labelled by a rule-based "operator" | 12 sessions, 11,781 rows (about 98 min) |
| `generate_training_data.py` | Makes more synthetic sessions (`--sessions`, `--minutes`, `--seed`) | |
| `director_model_synthetic.json` | Model trained on the synthetic set (demo only, see below) | |

Columns: `t, label, weight`, then 8 signals `s_interaction … s_intensity` (0–1), then 3 quality values per shot
`q_<shot>_subject_visible / focus_visible / framing` for wide, over_shoulder, close_up, cinematic, pov.
`label` is the shot the operator chose. `weight` is 2.0 on the tick when the operator cut and 0.5 otherwise, the same as `AIDirector.cs`.

## Train

```
cd Assets/AIDirector/Training~
python3 train_director.py /path/to/real_sessions /path/to/synthetic_sessions
```

Writes `AIDirectorData/director_model.json`, which the game loads on the next Play. Add `--dry-run` to see the scores without saving.

## Results (held-out sessions)

Trained on synthetic data and tested on unseen synthetic sessions: prior 34.7% → trained 69.4% (chance is 20%).

On your **real** sessions, 5-fold by session and repeated 4 times, every option stays near chance:

| Trained on | Accuracy on real held-out sessions |
|---|---|
| Prior only (no training) | 26.5% |
| Real sessions | 24.5% |
| Synthetic sessions | 27.6% |
| Real + synthetic (synthetic down-weighted) | 27.2% |

## Why the real data doesn't train: the signals are empty

In all 20 real sessions, `interaction`, `steering`, `aiming`, `action` and `locomotion` are **always 0**.
`scenic` is about 1 almost the whole time, and only `intensity` moves. The model's inputs are the same
whichever shot was picked, so nothing about the game situation predicts the label.

`NorthStarDirectorAdapter.cs` does have the logic for these signals (hands on the wheel, harpoon,
grabbables, subtitles, walking). If all of them read zero together, the sessions were most likely recorded
without a real player in the scene: Play mode on the Mac with no headset or hands. With no head movement
there's no locomotion, and with no hands there's no interaction, steering or aiming.

**To get usable real data:** record with the headset on (Quest Link on the Windows PC), or with Meta XR
Simulator driving the hands. Play the parts with the wheel, the harpoon, ropes and dialogue, and press 1–5 to
pick the shot you'd want a viewer to see. Check `s_interaction` / `s_steering` in the new `training.csv`
before training. Aim for 20–30 minutes in total.

## About the synthetic data

It covers eight North Star-style scene types (deck walk, NPC dialogue, rope rigging, ship wheel, harpoon
aiming, storm action, scenic sailing, below deck). The "operator" follows cinematography rules: close-up for
hand interaction, over-shoulder for dialogue and steering, POV for aiming, wide for action, cinematic for
scenery. It holds each shot for 2.5–4.5 s, cuts away from blocked cameras, and adds some random variation.
These rules are my design, not real viewer preferences. Use the synthetic data to test the pipeline, show the
training loop working, or warm-start the model, and report it as **synthetic** in the capstone report.
Final claims about how good the director is should rest on real demonstrations and the viewer survey.
