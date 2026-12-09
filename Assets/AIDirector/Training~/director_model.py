"""Python mirror of AICameraDirector.DirectorModel (Assets/AIDirector/Runtime/DirectorModel.cs).

score_k = W[k] . [1, signals]  +  v . quality_k        p = softmax(score)

Keep PRIOR in sync with DirectorModel.WritePrior().
"""
import json
import datetime as _dt
import numpy as np

SHOTS = ["wide", "over_shoulder", "close_up", "cinematic", "pov"]
SIGNALS = ["interaction", "dialogue", "steering", "aiming", "action", "locomotion", "scenic", "intensity"]
QUALITY = ["subject_visible", "focus_visible", "framing"]
K, S, Q = len(SHOTS), len(SIGNALS), len(QUALITY)

#                 bias  interact dialogue steer  aim   action locomo scenic intensity
PRIOR_W = np.array([
    [-0.4, -0.8, -0.4, 0.4, -0.6, 1.0, -0.2, 0.7, 1.0],   # wide
    [0.0, 0.4, 1.8, 0.5, 1.2, 0.3, 0.2, -0.3, 0.1],       # over_shoulder
    [-0.6, 2.4, -0.4, -0.2, 0.2, -0.2, -1.0, -0.8, -0.4],  # close_up
    [-0.3, -0.5, 0.2, 0.2, -0.6, 0.2, -0.4, 1.0, 0.3],    # cinematic
    [0.9, 1.2, 0.4, 1.6, 2.2, 0.6, 1.6, 0.2, 0.8],        # pov (the main shot)
], dtype=np.float64)
PRIOR_V = np.array([2.0, 0.6, 1.0], dtype=np.float64)
MODEL_VERSION = 2  # keep in sync with DirectorModel.Version


class Model:
    def __init__(self, W=None, v=None, trained_samples=0, trained_by="prior"):
        self.W = PRIOR_W.copy() if W is None else np.asarray(W, dtype=np.float64).reshape(K, 1 + S)
        self.v = PRIOR_V.copy() if v is None else np.asarray(v, dtype=np.float64)
        self.trained_samples = trained_samples
        self.trained_by = trained_by

    # signals: (N, S)   quality: (N, K, Q)
    def scores(self, signals, quality):
        x = np.concatenate([np.ones((signals.shape[0], 1)), signals], axis=1)  # (N, 1+S)
        return x @ self.W.T + quality @ self.v  # (N, K)

    def probs(self, signals, quality):
        z = self.scores(signals, quality)
        z -= z.max(axis=1, keepdims=True)
        e = np.exp(z)
        return e / e.sum(axis=1, keepdims=True)

    def predict(self, signals, quality):
        return self.probs(signals, quality).argmax(axis=1)

    @classmethod
    def load(cls, path):
        with open(path) as f:
            d = json.load(f)
        if d.get("shots") and list(d["shots"]) != SHOTS:
            raise ValueError(f"model shots {d['shots']} != {SHOTS}")
        return cls(d["W"], d["v"], d.get("trainedSamples", 0), d.get("trainedBy", "file"))

    def save(self, path, trained_by="offline"):
        d = {
            "version": MODEL_VERSION,
            "shots": SHOTS,
            "signals": SIGNALS,
            "quality": QUALITY,
            "W": [round(float(x), 6) for x in self.W.reshape(-1)],
            "v": [round(float(x), 6) for x in self.v],
            "trainedSamples": int(self.trained_samples),
            "trainedBy": trained_by,
            "updatedUtc": _dt.datetime.now(_dt.timezone.utc).isoformat(),
        }
        with open(path, "w") as f:
            json.dump(d, f, indent=4)


def fit(model, signals, quality, labels, weights, epochs=400, lr=0.5, l2=0.02, log=print):
    """Full-batch gradient descent on weighted cross-entropy + l2 * ||theta - prior||^2 / 2."""
    N = len(labels)
    Y = np.zeros((N, K))
    Y[np.arange(N), labels] = 1
    w = weights / weights.sum()
    X = np.concatenate([np.ones((N, 1)), signals], axis=1)
    for epoch in range(epochs):
        P = model.probs(signals, quality)
        E = (P - Y) * w[:, None]                     # (N, K)
        gW = E.T @ X + l2 * (model.W - PRIOR_W)      # (K, 1+S)
        gv = np.einsum("nk,nkq->q", E, quality) + l2 * (model.v - PRIOR_V)
        model.W -= lr * gW
        model.v -= lr * gv
        if log and (epoch % 100 == 0 or epoch == epochs - 1):
            loss = -(w * np.log(np.clip(P[np.arange(N), labels], 1e-9, 1))).sum()
            log(f"  epoch {epoch:4d}  loss {loss:.4f}")
    model.trained_samples = N
    return model
