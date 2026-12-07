#!/usr/bin/env python3
"""Generate synthetic operator-demonstration sessions for the North Star AI Director.

Writes <out>/<session>/training.csv in exactly the format DirectorLog.cs writes
(t,label,weight,s_*,q_<shot>_<quality>) so Training~/train_director.py reads it unchanged.

Each session is a sequence of North Star-style scenes (deck walking, NPC dialogue, rope/rigging work,
steering the ship's wheel, harpoon aiming, storm action, calm scenic sailing, below-deck exploration).
A simulated human operator picks shots by cinematography rules, holds each shot for a few seconds,
avoids cameras whose view is blocked, and sometimes makes a different call (human noise).

usage: python3 generate_training_data.py [--out DIR] [--sessions N] [--minutes M] [--seed S]
"""
import argparse
import csv
import os

import numpy as np

SHOTS = ["wide", "over_shoulder", "close_up", "cinematic", "pov"]
SIGNALS = ["interaction", "dialogue", "steering", "aiming", "action", "locomotion", "scenic", "intensity"]
QUALITY = ["subject_visible", "focus_visible", "framing"]
TICK = 0.5  # DirectorLog writes one training row every 0.5 s

# Scene: (mean signal levels, duration range in s, per-shot occlusion chance, has a focus object)
SCENES = {
    "deck_walk":     (dict(locomotion=.8, scenic=.4, intensity=.2), (20, 50), dict(close_up=.15), False),
    "npc_dialogue":  (dict(dialogue=.9, interaction=.2, scenic=.2, intensity=.1), (20, 60), dict(wide=.1), True),
    "rope_rigging":  (dict(interaction=.85, locomotion=.2, intensity=.3), (15, 40), dict(over_shoulder=.2), True),
    "ship_wheel":    (dict(steering=.9, scenic=.5, intensity=.3), (25, 70), dict(close_up=.1), True),
    "harpoon_aim":   (dict(aiming=.9, action=.4, intensity=.6), (10, 35), dict(wide=.15), True),
    "storm_action":  (dict(action=.85, intensity=.9, locomotion=.5, steering=.3), (20, 50), dict(over_shoulder=.25, close_up=.2), False),
    "scenic_sail":   (dict(scenic=.95, intensity=.1, steering=.2), (20, 60), {}, False),
    "below_deck":    (dict(locomotion=.6, interaction=.4, intensity=.2), (15, 40), dict(wide=.5, cinematic=.4), True),
}
# Rough story flow so sessions look like a playthrough rather than random scene soup
NEXT = {
    "deck_walk":    ["npc_dialogue", "rope_rigging", "ship_wheel", "below_deck", "scenic_sail"],
    "npc_dialogue": ["deck_walk", "rope_rigging", "ship_wheel"],
    "rope_rigging": ["deck_walk", "ship_wheel", "storm_action"],
    "ship_wheel":   ["scenic_sail", "storm_action", "harpoon_aim", "deck_walk"],
    "harpoon_aim":  ["storm_action", "deck_walk", "harpoon_aim"],
    "storm_action": ["harpoon_aim", "ship_wheel", "deck_walk", "rope_rigging"],
    "scenic_sail":  ["deck_walk", "npc_dialogue", "ship_wheel"],
    "below_deck":   ["deck_walk", "npc_dialogue"],
}

# The simulated operator's taste: score per shot from signals (a human style, not the model's prior)
OPERATOR = {
    "wide":          dict(action=2.2, intensity=1.2, locomotion=0.6, scenic=0.5),
    "over_shoulder": dict(dialogue=2.6, steering=1.4, locomotion=0.9, aiming=0.6),
    "close_up":      dict(interaction=2.8, dialogue=0.4),
    "cinematic":     dict(scenic=2.6, intensity=0.6, steering=0.5),
    "pov":           dict(aiming=2.8, interaction=0.5, action=0.4),
}


def scene_signals(rng, scene, n):
    """Smooth, noisy signal tracks (n, S) in 0..1 for one scene, with short event spikes."""
    means, _, _, _ = SCENES[scene]
    base = np.array([means.get(s, 0.03) for s in SIGNALS])
    out = np.empty((n, len(SIGNALS)))
    x = base.copy()
    for i in range(n):
        x += 0.25 * (base - x) + rng.normal(0, 0.06, len(SIGNALS))  # mean-reverting wobble
        out[i] = x
    # event spikes (a grab, a line of dialogue, a hit) that fire then decay
    for _ in range(rng.poisson(n / 30)):
        j, i0 = rng.integers(len(SIGNALS)), rng.integers(n)
        out[i0:, j] += 0.6 * np.exp(-np.arange(n - i0) / 3.0)
    return np.clip(out, 0, 1)


def shot_quality(rng, scene, n):
    """(n, K, Q): subject visible (0/1), focus object visible (0/1), framing 0..1."""
    _, _, occl, has_focus = SCENES[scene]
    q = np.zeros((n, len(SHOTS), len(QUALITY)))
    for k, shot in enumerate(SHOTS):
        p_block = occl.get(shot, 0.04)
        blocked = np.zeros(n, bool)
        i = 0
        while i < n:  # occlusions come in runs, not single frames
            if rng.random() < p_block / 6:
                L = rng.integers(3, 14)
                blocked[i:i + L] = True
                i += L
            else:
                i += 1
        subj = (~blocked).astype(float)
        focus = (subj * (rng.random(n) > 0.15)).astype(float) if has_focus else np.zeros(n)
        if shot == "pov":
            subj, focus = np.ones(n), np.full(n, 1.0 if has_focus else 0.0)  # mirrors ShotRig: POV always "sees"
            framing = np.full(n, 0.7)
        else:
            centre = {"wide": .55, "over_shoulder": .75, "close_up": .8, "cinematic": .65}[shot]
            framing = np.clip(centre + rng.normal(0, 0.1, n), 0, 1) * subj
        q[:, k, 0], q[:, k, 1], q[:, k, 2] = subj, focus, framing
    return q


def operator_labels(rng, sig, qual):
    """Simulated human: rule-based taste + quality awareness + hold times + occasional other call."""
    n = len(sig)
    W = np.array([[OPERATOR[s].get(x, 0.0) for x in SIGNALS] for s in SHOTS])
    score = sig @ W.T + 1.5 * qual[:, :, 0] + 0.4 * qual[:, :, 1] + 0.5 * qual[:, :, 2]
    labels, weights = np.empty(n, int), np.empty(n)
    live, held, min_hold = int(score[0].argmax()), 0.0, rng.uniform(2.5, 4.5)
    for i in range(n):
        held += TICK
        want = int(np.argmax(score[i] + rng.normal(0, 0.35, len(SHOTS))))
        lost_subject = qual[i, live, 0] == 0
        cut = False
        if (held >= min_hold and want != live and score[i, want] > score[i, live] + 0.4) or lost_subject:
            live, cut = (want if not lost_subject else int(score[i].argmax())), True
        elif held >= rng.uniform(12, 25):  # operators get bored of a long shot
            alt = np.argsort(-score[i])
            live, cut = int(alt[1] if alt[0] == live else alt[0]), True
        if cut:
            held, min_hold = 0.0, rng.uniform(2.5, 4.5)
        labels[i] = live
        weights[i] = 2.0 if cut else 0.5  # same weighting AIDirector.cs uses
    return labels, weights


def make_session(rng, minutes):
    scene = rng.choice(["deck_walk", "scenic_sail", "npc_dialogue"])
    sigs, quals, scenes = [], [], []
    total = 0.0
    while total < minutes * 60:
        lo, hi = SCENES[scene][1]
        n = int(rng.uniform(lo, hi) / TICK)
        sigs.append(scene_signals(rng, scene, n))
        quals.append(shot_quality(rng, scene, n))
        scenes += [scene] * n
        total += n * TICK
        scene = rng.choice(NEXT[scene])
    sig, qual = np.concatenate(sigs), np.concatenate(quals)
    lab, wt = operator_labels(rng, sig, qual)
    return sig, qual, lab, wt, scenes


def write_csv(path, sig, qual, lab, wt):
    header = ["t", "label", "weight"] + ["s_" + s for s in SIGNALS] + \
             [f"q_{k}_{q}" for k in SHOTS for q in QUALITY]
    with open(path, "w", newline="") as f:
        w = csv.writer(f)
        w.writerow(header)
        for i in range(len(lab)):
            row = [f"{i * TICK + 0.5:.2f}", SHOTS[lab[i]], f"{wt[i]:.1f}"]
            row += [f"{v:.3f}" for v in sig[i]]
            row += [f"{v:.3f}" for v in qual[i].reshape(-1)]
            w.writerow(row)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", default="ControlRoomSessions")
    ap.add_argument("--sessions", type=int, default=12)
    ap.add_argument("--minutes", type=float, default=8)
    ap.add_argument("--seed", type=int, default=2026)
    a = ap.parse_args()
    rng = np.random.default_rng(a.seed)
    for s in range(a.sessions):
        sig, qual, lab, wt, scenes = make_session(rng, rng.uniform(0.7, 1.3) * a.minutes)
        d = os.path.join(a.out, f"synthetic_session_{s + 1:02d}")
        os.makedirs(d, exist_ok=True)
        write_csv(os.path.join(d, "training.csv"), sig, qual, lab, wt)
        with open(os.path.join(d, "scenes.csv"), "w") as f:  # extra: scene per row, for analysis only
            f.write("t,scene\n" + "".join(f"{i * TICK + 0.5:.2f},{sc}\n" for i, sc in enumerate(scenes)))
        print(f"{d}: {len(lab)} rows, {len(lab) * TICK / 60:.1f} min")


if __name__ == "__main__":
    main()
