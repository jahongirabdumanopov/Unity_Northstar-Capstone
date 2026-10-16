#!/usr/bin/env python3
"""Train the AI Director's shot-selection model offline from operator demonstrations.

Every Play session writes training.csv (one row per 0.5 s while a human operator was choosing shots: the signals,
each camera's view quality, and the shot the operator picked). This script gathers those files, holds out whole
sessions for testing, fits the same softmax model the game runs (starting from the cinematography prior), reports
accuracy against the prior, and writes director_model.json, which the game loads on the next Play.

usage:
  python3 train_director.py                       # searches <project>/ControlRoomSessions and AIDirectorSessions
  python3 train_director.py path/to/sessions ...  # or give folders / training.csv files
  options: --out FILE  --epochs N  --lr X  --l2 X  --holdout 0.25  --dry-run
needs: numpy  (pip install numpy)
"""
import argparse
import csv
import glob
import os
import sys

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from director_model import Model, SHOTS, SIGNALS, QUALITY, K, S, Q, fit  # noqa: E402

PROJECT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "..", ".."))


def find_training_files(paths):
    if not paths:
        paths = [os.path.join(PROJECT, "ControlRoomSessions"), os.path.join(PROJECT, "AIDirectorSessions")]
    files = []
    for p in paths:
        if os.path.isfile(p):
            files.append(p)
        else:
            files += glob.glob(os.path.join(p, "**", "training.csv"), recursive=True)
    return sorted(set(files))


def load(files):
    sessions = []
    for path in files:
        sig, qual, lab, wt = [], [], [], []
        with open(path, newline="") as f:
            for row in csv.DictReader(f):
                if row.get("label") not in SHOTS:
                    continue
                try:
                    sig.append([float(row["s_" + s] or 0) for s in SIGNALS])
                    qual.append([[float(row[f"q_{k}_{q}"] or 0) for q in QUALITY] for k in SHOTS])
                    lab.append(SHOTS.index(row["label"]))
                    wt.append(float(row.get("weight") or 1))
                except (KeyError, ValueError):
                    continue
        if lab:
            sessions.append((path, np.array(sig), np.array(qual), np.array(lab), np.array(wt)))
    return sessions


def stack(sessions):
    return (np.concatenate([s[1] for s in sessions]), np.concatenate([s[2] for s in sessions]),
            np.concatenate([s[3] for s in sessions]), np.concatenate([s[4] for s in sessions]))


def accuracy(model, data):
    sig, qual, lab, wt = data
    pred = model.predict(sig, qual)
    return float((pred == lab).mean()), pred


def confusion(lab, pred):
    m = np.zeros((K, K), dtype=int)
    for a, b in zip(lab, pred):
        m[a, b] += 1
    width = max(len(s) for s in SHOTS)
    lines = ["  operator \\ AI".ljust(width + 4) + " ".join(s[:8].rjust(9) for s in SHOTS)]
    for i, s in enumerate(SHOTS):
        lines.append("  " + s.ljust(width + 2) + " ".join(str(x).rjust(9) for x in m[i]))
    return "\n".join(lines)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("paths", nargs="*")
    ap.add_argument("--out", default=os.path.join(PROJECT, "AIDirectorData", "director_model.json"))
    ap.add_argument("--epochs", type=int, default=600)
    ap.add_argument("--lr", type=float, default=0.5)
    ap.add_argument("--l2", type=float, default=0.02)
    ap.add_argument("--holdout", type=float, default=0.25, help="fraction of sessions kept for testing")
    ap.add_argument("--seed", type=int, default=7)
    ap.add_argument("--dry-run", action="store_true")
    args = ap.parse_args()

    files = find_training_files(args.paths)
    sessions = load(files)
    if not sessions:
        print("No operator demonstrations found. Play, take shots with keys 1-4 for a few minutes, then run again.")
        print("Searched:", ", ".join(args.paths) if args.paths else f"{PROJECT}/ControlRoomSessions, {PROJECT}/AIDirectorSessions")
        return 1

    rng = np.random.default_rng(args.seed)
    order = rng.permutation(len(sessions))
    n_test = int(round(len(sessions) * args.holdout)) if len(sessions) > 1 else 0
    test = [sessions[i] for i in order[:n_test]]
    train = [sessions[i] for i in order[n_test:]]
    tr = stack(train)
    print(f"{len(sessions)} sessions, {len(tr[2])} training rows ({len(train)} sessions), "
          f"{sum(len(s[3]) for s in test)} test rows ({len(test)} sessions)")
    print("label balance:", {SHOTS[k]: int((tr[2] == k).sum()) for k in range(K)})

    prior = Model()
    model = fit(Model(), *tr, epochs=args.epochs, lr=args.lr, l2=args.l2)

    acc_prior, _ = accuracy(prior, tr)
    acc_model, pred = accuracy(model, tr)
    print(f"\ntrain accuracy: prior {acc_prior:.1%} -> trained {acc_model:.1%}")
    if test:
        te = stack(test)
        acc_prior_t, _ = accuracy(prior, te)
        acc_model_t, pred_t = accuracy(model, te)
        print(f"test accuracy:  prior {acc_prior_t:.1%} -> trained {acc_model_t:.1%}   (chance {1 / K:.0%})")
        print(confusion(te[2], pred_t))
    else:
        print(confusion(tr[2], pred))

    print("\nlargest changes from the prior (shot, input, prior -> learned):")
    from director_model import PRIOR_W
    names = ["bias"] + SIGNALS
    diff = model.W - PRIOR_W
    for idx in np.argsort(-np.abs(diff).reshape(-1))[:8]:
        k, j = divmod(int(idx), 1 + S)
        print(f"  {SHOTS[k]:<14} {names[j]:<12} {PRIOR_W[k, j]:+.2f} -> {model.W[k, j]:+.2f}")

    if args.dry_run:
        return 0
    os.makedirs(os.path.dirname(args.out), exist_ok=True)
    model.save(args.out)
    print(f"\nsaved {args.out}  (the game loads it on the next Play)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
