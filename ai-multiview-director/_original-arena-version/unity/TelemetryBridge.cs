// TelemetryBridge.cs — sends game state + events to the bridge and receives director commands.
// ---------------------------------------------------------------------------------------------
// Works in Windows/Mac/Linux standalone builds and PC VR (not WebGL).
// Setup:
//   1. Add this component to an empty GameObject called "TelemetryBridge".
//   2. Add PlayerTelemetrySource to every player/avatar and fill in id, name, team.
//   3. From your game code, keep hp/kills/deaths/alive on PlayerTelemetrySource up to date,
//      keep the Match fields below up to date, and call the Report...() methods when things happen.
// The JSON matches docs/PROTOCOL.md and mock/arena.js exactly, so the dashboard needs no changes.
//
// Rendering is never blocked by the network: state is serialized on the main thread at sendRateHz,
// queued, and sent by a background task. Commands are queued the other way and applied in Update().
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Events;

public class TelemetryBridge : MonoBehaviour
{
    public static TelemetryBridge Instance { get; private set; }

    [Header("Connection")]
    [Tooltip("ws://<PC running the bridge>:8080/game")]
    public string url = "ws://127.0.0.1:8080/game";
    [Range(5, 60)] public float sendRateHz = 20f;

    [Header("Match (update these from your game code)")]
    [Tooltip("\"live\" during play, \"ended\" after the match")]
    public string matchStatus = "live";
    public float timeLeftSeconds = 180f;
    public List<TeamInfo> teams = new List<TeamInfo> {
        new TeamInfo { id = "V", name = "Vanta" },
        new TeamInfo { id = "E", name = "Ember" },
    };
    public bool coreContested;

    [Header("Players")]
    [Tooltip("Finds every PlayerTelemetrySource in the scene every 2 seconds. Turn off to use the list below.")]
    public bool findPlayersAutomatically = true;
    public List<PlayerTelemetrySource> players = new List<PlayerTelemetrySource>();

    [Header("Cameras (optional)")]
    public MultiViewCameraRig cameraRig;
    public FocusCameras focusCameras;

    [Header("Director commands (hook your own reactions here too)")]
    public UnityEvent<string> onSetActiveCamera;
    public UnityEvent<string> onSetFocus;

    [Serializable] public class TeamInfo { public string id; public string name; public int score; [Range(0, 100)] public float core; }

    // ---------- wire format (JsonUtility needs [Serializable] classes with public fields) ----------
    [Serializable] class PlayerDto { public string id, name, team; public int hp; public bool alive; public int kills, deaths; public float[] pos; public float yaw; public string engaged; }
    [Serializable] class MatchDto { public string status; public int timeLeft; }
    [Serializable] class TeamDto { public string id, name; public int score, core; }
    [Serializable] class CoreDto { public bool contested; }
    [Serializable] class StateMsg { public string type = "state"; public long seq; public long t; public int frame; public MatchDto match; public TeamDto[] teams; public CoreDto core; public string focus; public string activeCam; public PlayerDto[] players; }
    [Serializable] class CmdMsg { public string type, cmd, camId, playerId; }

    readonly ConcurrentQueue<string> _outbox = new ConcurrentQueue<string>();
    readonly ConcurrentQueue<string> _inbox = new ConcurrentQueue<string>();
    CancellationTokenSource _cts;
    long _seq;
    float _nextSend, _nextFind;
    public bool Connected { get; private set; }

    static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    static string Esc(string s) => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"");

    void Awake() { Instance = this; }
    void OnEnable() { _cts = new CancellationTokenSource(); _ = Task.Run(() => ConnectionLoop(_cts.Token)); }
    void OnDisable() { _cts?.Cancel(); }

    void Update()
    {
        while (_inbox.TryDequeue(out var json)) HandleCommand(json);

        if (findPlayersAutomatically && Time.unscaledTime >= _nextFind)
        {
            _nextFind = Time.unscaledTime + 2f;
            players.Clear();
            players.AddRange(FindObjectsByType<PlayerTelemetrySource>(FindObjectsSortMode.None)); // Unity 2021.3.18+ / 2022.2+
        }

        if (Time.unscaledTime < _nextSend) return;
        _nextSend = Time.unscaledTime + 1f / sendRateHz;

        var msg = new StateMsg
        {
            seq = Interlocked.Increment(ref _seq), t = NowMs(), frame = Time.frameCount,
            match = new MatchDto { status = matchStatus, timeLeft = Mathf.Max(0, Mathf.CeilToInt(timeLeftSeconds)) },
            teams = new TeamDto[teams.Count],
            core = new CoreDto { contested = coreContested },
            focus = focusCameras ? focusCameras.FocusId : "",
            activeCam = cameraRig ? cameraRig.ActiveCameraId : "",
            players = new PlayerDto[players.Count],
        };
        for (int i = 0; i < teams.Count; i++)
            msg.teams[i] = new TeamDto { id = teams[i].id, name = teams[i].name, score = teams[i].score, core = Mathf.RoundToInt(teams[i].core) };
        for (int i = 0; i < players.Count; i++)
        {
            var p = players[i]; if (!p) continue;
            var pos = p.transform.position;
            msg.players[i] = new PlayerDto
            {
                id = p.playerId, name = p.displayName, team = p.teamId, hp = Mathf.RoundToInt(p.hp), alive = p.alive,
                kills = p.kills, deaths = p.deaths, pos = new[] { pos.x, pos.y, pos.z },
                yaw = p.transform.eulerAngles.y * Mathf.Deg2Rad, engaged = p.engagedWith,
            };
        }
        Enqueue(JsonUtility.ToJson(msg));
    }

    // ---------------- events: call these from your game code ----------------
    public void ReportKill(string killerId, string victimId, int streak) =>
        SendEvent("kill", $"{{\"killer\":\"{Esc(killerId)}\",\"victim\":\"{Esc(victimId)}\",\"streak\":{streak}}}");
    public void ReportCapture(string teamId) => SendEvent("capture", $"{{\"team\":\"{Esc(teamId)}\"}}");
    public void ReportContest() => SendEvent("contest");
    /// winnerTeamId = null for a draw. score is shown in captions, e.g. "12–9".
    public void ReportMatchEnd(string winnerTeamId, string score) =>
        SendEvent("match_end", $"{{\"winner\":{(string.IsNullOrEmpty(winnerTeamId) ? "null" : "\"" + Esc(winnerTeamId) + "\"")},\"score\":\"{Esc(score)}\"}}");
    public void ReportMatchStart() => SendEvent("match_start");

    /// Any other event. dataJson must be a JSON object, e.g. "{\"player\":\"p3\"}".
    public void SendEvent(string name, string dataJson = "{}")
    {
        long seq = Interlocked.Increment(ref _seq);
        Enqueue($"{{\"type\":\"event\",\"seq\":{seq},\"t\":{NowMs()},\"name\":\"{Esc(name)}\",\"data\":{(string.IsNullOrEmpty(dataJson) ? "{}" : dataJson)}}}");
    }

    void Enqueue(string json)
    {
        while (_outbox.Count > 200) _outbox.TryDequeue(out _);   // offline: drop stale telemetry instead of growing forever
        _outbox.Enqueue(json);
    }

    void HandleCommand(string json)
    {
        CmdMsg c;
        try { c = JsonUtility.FromJson<CmdMsg>(json); } catch { return; }
        if (c == null || c.type != "cmd") return;
        if (c.cmd == "setActiveCamera" && !string.IsNullOrEmpty(c.camId))
        {
            if (cameraRig) cameraRig.SetActive(c.camId);
            onSetActiveCamera?.Invoke(c.camId);
        }
        else if (c.cmd == "setFocus" && !string.IsNullOrEmpty(c.playerId))
        {
            if (focusCameras) focusCameras.SetFocus(c.playerId);
            onSetFocus?.Invoke(c.playerId);
        }
    }

    // ---------------- background networking ----------------
    async Task ConnectionLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            using (var ws = new ClientWebSocket())
            {
                try
                {
                    await ws.ConnectAsync(new Uri(url), ct);
                    Connected = true;
                    Debug.Log("[TelemetryBridge] connected to " + url);
                    var recv = ReceiveLoop(ws, ct);
                    while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                    {
                        if (_outbox.TryDequeue(out var json))
                        {
                            var bytes = Encoding.UTF8.GetBytes(json);
                            await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
                        }
                        else await Task.Delay(2, ct);
                    }
                    await recv;
                }
                catch (Exception e) when (!(e is OperationCanceledException))
                {
                    Debug.LogWarning("[TelemetryBridge] " + e.Message + " (retrying in 2 s)");
                }
                Connected = false;
            }
            try { await Task.Delay(2000, ct); } catch { }
        }
    }

    async Task ReceiveLoop(ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[8192];
        var sb = new StringBuilder();
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                if (r.MessageType == WebSocketMessageType.Close) break;
                sb.Append(Encoding.UTF8.GetString(buf, 0, r.Count));
                if (r.EndOfMessage) { _inbox.Enqueue(sb.ToString()); sb.Clear(); }
            }
        }
        catch { /* ConnectionLoop reconnects */ }
    }
}
