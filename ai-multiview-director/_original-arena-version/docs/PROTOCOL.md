# Message protocol

All messages are JSON over WebSocket to the bridge (`ws://<bridge-pc>:8080/<role>`).
Video never goes through the bridge. It goes game → MediaMTX → browser.

| Endpoint | Who connects |
|---|---|
| `/game` | The game (Unity `TelemetryBridge.cs`, or `mock/arena.html`) |
| `/dashboard` | Director dashboards |
| `/viewer` | Viewer pages |

Times (`t`) are Unix milliseconds. The bridge adds `srvT` (its own receive time) to everything it relays from the game.

---

## Game → bridge

### `state` (20 times a second)
```json
{
  "type": "state", "seq": 812, "t": 1729650000000, "frame": 7290,
  "match": { "status": "live", "timeLeft": 142 },
  "teams": [
    { "id": "V", "name": "Vanta", "score": 7, "core": 40 },
    { "id": "E", "name": "Ember", "score": 5, "core": 0 }
  ],
  "core": { "contested": false },
  "focus": "p2",
  "activeCam": "cam2",
  "players": [
    { "id": "p1", "name": "Nova", "team": "V", "hp": 64, "alive": true, "kills": 3, "deaths": 1,
      "pos": [-4.2, 1.6, 7.9], "yaw": 1.57, "engaged": "p5" }
  ]
}
```
- `match.status`: `"live"` or `"ended"`. The AI director only cuts while live.
- `teams[].core`: capture progress 0–100 for the objective zone.
- `focus`: player the game's Follow / First person cameras track right now.
- `pos`: world position `[x, y, z]`; `yaw`: heading in radians (0 = +z, π/2 = +x).
  The dashboard's telemetry preview assumes the arena spans −20…20 on x and z (change with `?arena=30`).
- `engaged`: id of the enemy this player is fighting, or empty. Used by the AI director to pick duels.

### `event` (when something happens)
```json
{ "type": "event", "seq": 813, "t": 1729650000040, "name": "kill", "data": { "killer": "p1", "victim": "p5", "streak": 2 } }
```
| `name` | `data` | Dashboard reaction |
|---|---|---|
| `kill` | `{ killer, victim, streak }` | AI cuts to Follow on the killer. Auto caption "Nova takes down Kite!" (streak ≥ 2: "Nova is on fire, 2 in a row!") |
| `capture` | `{ team }` | AI cuts to Overhead. Caption "Vanta capture the Core, plus two!" |
| `contest` | `{}` | AI cuts to Overhead. Caption "The Core is contested…" |
| `match_end` | `{ winner, score }` (`winner` null = draw, `score` like `"12–9"`) | AI cuts to Wide. Caption "Vanta win the match, 12–9!" |
| `match_start` | `{}` | Caption "New match, here we go!" |

Unknown event names are shown in the event log and otherwise ignored.

## Bridge → game

### `cmd` (forwarded from a dashboard)
```json
{ "type": "cmd", "cmd": "setActiveCamera", "camId": "cam2", "srvT": 1729650001000 }
{ "type": "cmd", "cmd": "setFocus", "playerId": "p3", "srvT": 1729650001000 }
```
- `setActiveCamera`: the director cut to this camera (the game may render it at full rate).
- `setFocus`: move the Follow / First person cameras to this player.

---

## Dashboard / viewer → bridge

| Message | From | Meaning |
|---|---|---|
| `{"type":"langs","langs":["ko","fr"]}` | dashboard, viewer | Languages this page wants subtitles in. The bridge translates into the union of all pages' languages. |
| `{"type":"cmd", …}` | dashboard | Forwarded to the game (see above). |
| `{"type":"program","camId":"cam2","camIndex":1,"reason":"Elimination: Nova on Kite","by":"ai"}` | dashboard | The on-air camera changed. Viewers switch to it. |
| `{"type":"say","text":"와, 대박!"}` | dashboard | A commentator line (typed or from the microphone) to caption and translate. |
| `{"type":"ping","id":123.4}` | any | Answered with `{"type":"pong","id":123.4,"srvT":…}`. |

## Bridge → dashboard / viewer

| Message | Meaning |
|---|---|
| `hello` | Sent on connect: `{ id, role, game: "connected"\|"disconnected", translation: {engine, model, builtin}, program }`, followed by the last `state` and the current caption. |
| `state`, `event` | Relayed from the game, plus `srvT`. |
| `status` | `{ "game": "connected" }` / `"disconnected"`. |
| `program` | Current on-air camera (see above). |
| `audience` | Dashboards only: `{ viewers: 3, langs: { "ko": 2, "fr": 1 } }`. |
| `caption` | See below. |

### `caption`
```json
{
  "type": "caption", "id": 41, "kind": "auto", "pri": 1, "t": 1729650000045, "eventT": 1729650000040,
  "source": "en", "text": "Nova takes down Kite!",
  "translations": { "ko": "Nova, Kite 처치!", "ja": "NovaがKiteを撃破！", "fr": "Nova élimine Kite !" },
  "pending": [], "latencyMs": 0, "update": false
}
```
- `kind`: `"auto"` (made from a game event, so pages hold it back by the video delay) or `"commentator"` (shown at once).
- A caption is sent immediately with the translations that are ready. When the API finishes the others, the same `id`
  is sent again with `"update": true` and the full `translations`. `pending` lists languages still being translated.
- `offline: true` means some requested languages could not be translated (no API key).
