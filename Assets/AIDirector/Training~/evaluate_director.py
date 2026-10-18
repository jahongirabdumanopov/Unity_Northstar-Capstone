#!/usr/bin/env python3
"""Evaluate AI Director sessions: pacing, shot usage, occlusion, and AI-vs-operator agreement.

Reads ticks.csv + decisions.csv from each session folder and prints a Markdown report (also saved as
director_report.md next to the newest session unless --out is given).

usage:  python3 evaluate_director.py [session folders or roots ...] [--out report.md]
needs:  only the Python standard library
"""
import argparse
import csv
import glob
import os
import statistics
import sys
from collections import Counter

PROJECT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "..", ".."))
SHOTS = ["wide", "over_shoulder", "close_up", "cinematic"]


def find_sessions(paths):
    if not paths:
        paths = [os.path.join(PROJECT, "ControlRoomSessions"), os.path.join(PROJECT, "AIDirectorSessions")]
    found = []
    for p in paths:
        if os.path.isfile(os.path.join(p, "ticks.csv")):
            found.append(p)
        else:
            found += [os.path.dirname(f) for f in glob.glob(os.path.join(p, "**", "ticks.csv"), recursive=True)]
    return sorted(set(found))


def read(path):
    if not os.path.exists(path):
        return []
    with open(path, newline="") as f:
        return list(csv.DictReader(f))


def analyse(folder):
    ticks = read(os.path.join(folder, "ticks.csv"))
    cuts = read(os.path.join(folder, "decisions.csv"))
    if len(ticks) < 2:
        return None
    t0, t1 = float(ticks[0]["t"]), float(ticks[-1]["t"])
    duration = max(1e-6, t1 - t0)
    dt = duration / max(1, len(ticks) - 1)

    time_on = Counter()
    hidden = 0
    auto_ticks = override_ticks = agree = 0
    for row in ticks:
        live = row["live"]
        time_on[live] += dt
        if row.get(f"q_{live}_subject_visible") == "0":
            hidden += 1
        if row["mode"] == "Override":
            override_ticks += 1
            agree += row["ai_pick"] == live
        else:
            auto_ticks += 1

    # Shot lengths from the sequence of cuts.
    times = [t0] + [float(c["t"]) for c in cuts] + [t1]
    lengths = [b - a for a, b in zip(times, times[1:]) if b > a]
    ai_cuts = [c for c in cuts if c["mode"] == "Auto"]
    reasons = Counter(c["reason"].split(" (")[0] for c in ai_cuts)
    transitions = Counter(c["transition"] for c in cuts)
    return {
        "folder": folder,
        "duration": duration,
        "cuts": len(cuts),
        "ai_cuts": len(ai_cuts),
        "cuts_per_min": len(cuts) / duration * 60,
        "mean_shot": statistics.mean(lengths) if lengths else duration,
        "median_shot": statistics.median(lengths) if lengths else duration,
        "time_on": {s: time_on[s] / duration for s in SHOTS},
        "hidden": hidden / len(ticks),
        "auto_share": auto_ticks / len(ticks),
        "agreement": agree / override_ticks if override_ticks else None,
        "override_ticks": override_ticks,
        "reasons": reasons.most_common(6),
        "transitions": dict(transitions),
    }


def report(results):
    out = ["# AI Director evaluation", ""]
    out.append("| Session | Length | Cuts/min | Mean shot | AI share | Player hidden | AI-operator agreement |")
    out.append("|---|---|---|---|---|---|---|")
    for r in results:
        agree = f"{r['agreement']:.0%} ({r['override_ticks']} ticks)" if r["agreement"] is not None else "-"
        out.append(f"| {os.path.basename(os.path.dirname(r['folder'])) if r['folder'].endswith('director') else os.path.basename(r['folder'])} "
                   f"| {r['duration'] / 60:.1f} min | {r['cuts_per_min']:.1f} | {r['mean_shot']:.1f} s | {r['auto_share']:.0%} "
                   f"| {r['hidden']:.1%} | {agree} |")
    out.append("")
    for r in results:
        out.append(f"## {r['folder']}")
        out.append("Screen time: " + ", ".join(f"{s} {v:.0%}" for s, v in r["time_on"].items()))
        out.append(f"Median shot {r['median_shot']:.1f} s · transitions {r['transitions']}")
        if r["reasons"]:
            out.append("Why the AI cut: " + ", ".join(f"{k} ×{v}" for k, v in r["reasons"]))
        out.append("")
    out.append("Agreement = share of operator-controlled ticks where the AI's own choice matched the operator's.")
    out.append("Player hidden = share of time the live camera had no line of sight to the player (lower is better).")
    return "\n".join(out)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("paths", nargs="*")
    ap.add_argument("--out")
    args = ap.parse_args()
    folders = find_sessions(args.paths)
    results = [r for r in (analyse(f) for f in folders) if r]
    if not results:
        print("No director sessions found (ticks.csv). Press Play in Unity first.")
        return 1
    text = report(results)
    print(text)
    out = args.out or os.path.join(results[-1]["folder"], "director_report.md")
    with open(out, "w") as f:
        f.write(text + "\n")
    print(f"\nsaved {out}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
