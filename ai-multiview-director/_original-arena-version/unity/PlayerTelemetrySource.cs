// PlayerTelemetrySource.cs — put this on every player/avatar root. TelemetryBridge reads it 20 times a second.
// Keep hp, alive, kills, deaths (and engagedWith, if you can) updated from your own game code.
using UnityEngine;

public class PlayerTelemetrySource : MonoBehaviour
{
    [Tooltip("Unique id, e.g. p1. Used by the dashboard to pick who the Follow / POV cameras track.")]
    public string playerId = "p1";
    public string displayName = "Player";
    [Tooltip("Must match a team id in TelemetryBridge > Teams (e.g. V or E)")]
    public string teamId = "V";

    [Range(0, 100)] public float hp = 100;
    public bool alive = true;
    public int kills;
    public int deaths;

    [Tooltip("playerId of the enemy this player is fighting right now (empty if none). Lets the AI director pick duels.")]
    public string engagedWith = "";

    [Tooltip("Eye point for the first-person camera. If empty, 1.65 m above the player's position is used.")]
    public Transform head;
}
