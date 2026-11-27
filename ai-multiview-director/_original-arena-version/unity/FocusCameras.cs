// FocusCameras.cs — moves the "Follow" and "First person" spectator cameras onto the player the director picks.
// The dashboard sends {"cmd":"setFocus","playerId":"p3"}; TelemetryBridge calls SetFocus(), this script does the rest.
// The follow camera slides closer when a wall would block the view (same behaviour as the mock game).
using UnityEngine;

public class FocusCameras : MonoBehaviour
{
    public Camera followCamera;
    public Camera povCamera;

    [Header("Follow camera")]
    public float distance = 6.5f;
    public float height = 3.3f;
    public float lookAhead = 3f;
    [Tooltip("Higher = snappier")]
    public float smoothing = 5f;
    [Tooltip("Layers that block the follow camera (walls, rocks, cave roofs). Exclude players.")]
    public LayerMask obstacles = ~0;

    PlayerTelemetrySource _target;
    Vector3 _vel;

    public string FocusId => _target ? _target.playerId : "";

    public void SetFocus(string playerId)
    {
        foreach (var p in FindObjectsByType<PlayerTelemetrySource>(FindObjectsSortMode.None))
            if (p.playerId == playerId) { _target = p; return; }
        Debug.LogWarning("[FocusCameras] no player with id " + playerId);
    }

    void LateUpdate()
    {
        if (!_target)
        {
            var any = FindAnyObjectByType<PlayerTelemetrySource>();
            if (!any) return;
            _target = any;
        }
        var t = _target.transform;
        var fwd = Vector3.ProjectOnPlane(t.forward, Vector3.up).normalized;
        if (fwd.sqrMagnitude < 0.01f) fwd = Vector3.forward;

        if (followCamera)
        {
            var pivot = t.position + Vector3.up * 1.4f;
            var desired = t.position - fwd * distance + Vector3.up * height;
            // pull the camera in if something is between it and the player
            if (Physics.Linecast(pivot, desired, out var hit, obstacles, QueryTriggerInteraction.Ignore))
                desired = hit.point + (pivot - hit.point).normalized * 0.4f;
            var cam = followCamera.transform;
            cam.position = Vector3.SmoothDamp(cam.position, desired, ref _vel, 1f / Mathf.Max(0.1f, smoothing));
            cam.rotation = Quaternion.Slerp(cam.rotation, Quaternion.LookRotation(t.position + fwd * lookAhead + Vector3.up * 1.1f - cam.position), Time.deltaTime * smoothing * 2f);
        }
        if (povCamera)
        {
            var eye = _target.head ? _target.head : null;
            povCamera.transform.position = eye ? eye.position : t.position + Vector3.up * 1.65f;
            povCamera.transform.rotation = eye ? eye.rotation : t.rotation;
        }
    }
}
