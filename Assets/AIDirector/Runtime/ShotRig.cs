// AI Director - the five spectator cameras and the program output.
//
// Each shot is an ordinary (non-XR) Unity camera that never renders into the headset. It renders a small preview
// into its own RenderTexture a few times per second (for the operator HUD). A separate "program" camera copies the
// pose of whichever shot is live and renders it every frame into the program RenderTexture - that texture is what
// is shown on the desktop and what is sent to the stream.
//
// Every shot also measures how good it is right now (can it see the player? the hands? is the player well framed?)
// and those measurements are features for the director's model.

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
#if AIDIRECTOR_URP
using UnityEngine.Rendering.Universal;
#endif

namespace AICameraDirector
{
    [Serializable]
    public class ShotProfile
    {
        public ShotId Shot;
        public float FieldOfView = 60;
        [Tooltip("Shot-specific placement (see ShotRig.ComputePose). Distances in metres or multiples of the anchor size.")]
        public Vector3 Offset;
        [Tooltip("Exponential smoothing of the camera move (1/s). 0 = locked.")]
        public float Smoothing = 3;
        [Tooltip("Camera rotation smoothing (1/s). Negative = same as Smoothing. POV uses a stronger value to steady head shake.")]
        public float RotationSmoothing = -1;
        [Tooltip("Cinematic only: orbit speed in degrees per second.")]
        public float OrbitSpeed = 7;
        [Tooltip("Cinematic only: 0 = orbit the player, 1 = orbit the anchor (vehicle).")]
        public float OrbitAnchorBlend = 0;

        public ShotProfile(ShotId shot, float fov, Vector3 offset, float smoothing)
        {
            Shot = shot; FieldOfView = fov; Offset = offset; Smoothing = smoothing;
        }

        public static ShotProfile[] Defaults() => new[]
        {
            // Wide: offset in multiples of AnchorSize, in the anchor's yaw frame (behind-left, high).
            new ShotProfile(ShotId.Wide, 55, new Vector3(-0.75f, 0.45f, -0.85f), 1.2f),
            // Over-shoulder: metres in the look frame (right, up, back).
            new ShotProfile(ShotId.OverShoulder, 62, new Vector3(0.35f, 0.18f, -0.95f), 4f),
            // Close-up: metres from the focus in the player's yaw frame (right, up, forward) - in front, looking back.
            new ShotProfile(ShotId.CloseUp, 45, new Vector3(0.45f, 0.3f, 0.75f), 4f),
            // Cinematic: x = radius (m), y = min height, z = max height above the head.
            new ShotProfile(ShotId.Cinematic, 50, new Vector3(4.5f, 0.3f, 2.5f), 2f),
            // POV: metres from the head in the head's yaw frame (right, up, forward). The eye position follows the head
            // tightly; the view direction is steadied (roll removed, rotation smoothed) so it is watchable on a screen.
            new ShotProfile(ShotId.Pov, 82, new Vector3(0f, 0.03f, 0.1f), 30f) { RotationSmoothing = 7f },
        };
    }

    public class ShotCamera
    {
        public ShotProfile Profile;
        public ShotId Id => Profile.Shot;
        public Camera Camera;
        public RenderTexture Preview;

        public Vector3 Position;
        public Quaternion Rotation = Quaternion.identity;
        public bool HasPose;

        // Quality measurements (features for the model).
        public bool SubjectVisible;
        public bool FocusVisible;
        public float Framing;        // 0..1: player near the centre/upper third and in frame
        public float OccludedSeconds;
        public float LastLiveTime = -999;

        internal float NextPreviewTime;
    }

    [DefaultExecutionOrder(1050)]
    public class ShotRig : MonoBehaviour
    {
        /// <summary>Layer for things only the player should see (the address popup). Spectator cameras never render it.</summary>
        public const int PopupLayer = 31;
        /// <summary>
        /// Layer for things only spectators should see (e.g. the player's own head, which the game hides from the player).
        /// The adapter keeps it out of the player's camera; every spectator shot renders it except POV, which sits inside it.
        /// </summary>
        public const int SpectatorLayer = 30;

        [Header("Program output")]
        [SerializeField] private Vector2Int m_programResolution = new(1280, 720);
        [SerializeField] private float m_blendDuration = 0.9f;

        [Header("Previews (operator HUD)")]
        [SerializeField] private bool m_renderPreviews = true;
        [SerializeField] private Vector2Int m_previewResolution = new(320, 180);
        [SerializeField] private float m_previewFps = 8;

        [SerializeField] private ShotProfile[] m_profiles = ShotProfile.Defaults();

        private readonly ShotCamera[] m_shots = new ShotCamera[DirectorConst.ShotCount];
        private Camera m_program;
        private RenderTexture m_programTexture;
        private DirectorAdapter m_adapter;
        private int m_occlusionMask;
        private float m_time;

        private ShotCamera m_live, m_blendFrom;
        private float m_blendStart, m_blendLength;
        private Vector3 m_programPosition;
        private Quaternion m_programRotation = Quaternion.identity;

        public IReadOnlyList<ShotCamera> Shots => m_shots;
        public ShotCamera Live => m_live;
        public ShotCamera this[ShotId id] => m_shots[(int)id];
        public RenderTexture ProgramTexture => m_programTexture;
        public Camera ProgramCamera => m_program;
        public bool IsBlending => m_blendFrom != null;
        public bool RenderPreviews { get => m_renderPreviews; set => m_renderPreviews = value; }

        /// <summary>False = the program camera does not render at all (on the headset: nobody is watching).</summary>
        public bool ProgramActive { get; set; } = true;
        /// <summary>Cap on how often the program camera renders (0 = every frame). Used on the headset to save GPU.</summary>
        public float ProgramMaxFps { get; set; }
        /// <summary>Time.frameCount of the last frame the program camera rendered.</summary>
        public int ProgramRenderedFrame { get; private set; } = -1;
        private float m_nextProgramRender;

        public void Initialise(DirectorAdapter adapter, Vector2Int programResolution)
        {
            m_adapter = adapter;
            m_programResolution = programResolution;
            adapter.ConfigureShots(m_profiles);
            m_occlusionMask = adapter.OcclusionMask;

            foreach (var profile in m_profiles)
            {
                var shot = new ShotCamera { Profile = profile };
                shot.Camera = CreateCamera("Shot_" + profile.Shot.Key(), profile.Shot);
                shot.Camera.fieldOfView = profile.FieldOfView;
                shot.Preview = CreateTexture("Preview_" + profile.Shot.Key(), m_previewResolution);
                shot.Camera.targetTexture = shot.Preview;
                shot.NextPreviewTime = Time.unscaledTime + (int)profile.Shot * 0.03f;
                m_shots[(int)profile.Shot] = shot;
            }

            m_programTexture = CreateTexture("AIDirector_Program", m_programResolution);
            m_program = CreateCamera("Program", null);
            m_program.targetTexture = m_programTexture;
            m_program.depth = 100;
            m_live = m_shots[(int)ShotId.Wide];
        }

        private void OnEnable() => RenderPipelineManager.beginContextRendering += OnBeginContextRendering;
        private void OnDisable() => RenderPipelineManager.beginContextRendering -= OnBeginContextRendering;

        private void OnDestroy()
        {
            foreach (var shot in m_shots)
                if (shot?.Preview != null) shot.Preview.Release();
            if (m_programTexture != null) m_programTexture.Release();
        }

        /// <summary>Switch the program feed. A smooth blend interpolates position, rotation and FOV.</summary>
        public void SetLive(ShotId id, TransitionKind transition)
        {
            var next = m_shots[(int)id];
            if (next == m_live) return;
            m_blendFrom = transition == TransitionKind.SmoothBlend && m_live != null && m_live.HasPose ? m_live : null;
            m_blendStart = Time.unscaledTime;
            m_blendLength = Mathf.Max(0.05f, m_blendDuration);
            if (m_live != null) m_live.LastLiveTime = Time.unscaledTime;
            m_live = next;
        }

        // ---------------------------------------------------------------- per frame (called by AIDirector)

        public void Tick(DirectorFrame frame, float dt)
        {
            if (m_program == null) return;
            m_time += dt;

            foreach (var shot in m_shots)
            {
                if (frame.HasSubject)
                {
                    ComputePose(shot, frame, out var position, out var rotation);
                    ApplySmoothing(shot, position, rotation, dt);
                    Measure(shot, frame, dt);
                }
                shot.Camera.transform.SetPositionAndRotation(shot.Position, shot.Rotation);

                var due = m_renderPreviews && Time.unscaledTime >= shot.NextPreviewTime;
                shot.Camera.enabled = due && shot.HasPose;
                if (due) shot.NextPreviewTime = Time.unscaledTime + 1f / Mathf.Max(1f, m_previewFps);
            }
            if (m_live != null) m_live.LastLiveTime = Time.unscaledTime;

            UpdateProgram();
        }

        private void UpdateProgram()
        {
            if (m_live == null || !m_live.HasPose) return;
            var position = m_live.Position;
            var rotation = m_live.Rotation;
            var fov = m_live.Profile.FieldOfView;

            if (m_blendFrom != null)
            {
                var t = Mathf.Clamp01((Time.unscaledTime - m_blendStart) / m_blendLength);
                var eased = t * t * (3 - 2 * t);
                position = Vector3.Lerp(m_blendFrom.Position, position, eased);
                rotation = Quaternion.Slerp(m_blendFrom.Rotation, rotation, eased);
                fov = Mathf.Lerp(m_blendFrom.Profile.FieldOfView, fov, eased);
                if (t >= 1f) m_blendFrom = null;
            }

            // The program camera must draw what the live shot draws (POV hides the player's head; during a blend from or
            // to POV, hide it too so the camera is never inside the head).
            var mask = m_live.Camera.cullingMask;
            if (m_blendFrom != null) mask &= m_blendFrom.Camera.cullingMask;
            m_program.cullingMask = mask;

            m_programPosition = position;
            m_programRotation = rotation;
            m_program.transform.SetPositionAndRotation(position, rotation);
            m_program.fieldOfView = fov;

            var now = Time.unscaledTime;
            var due = ProgramActive && (ProgramMaxFps <= 0 || now >= m_nextProgramRender);
            if (due && ProgramMaxFps > 0) m_nextProgramRender = Mathf.Max(m_nextProgramRender + 1f / ProgramMaxFps, now - 0.5f / ProgramMaxFps);
            m_program.enabled = due;
            if (due) ProgramRenderedFrame = Time.frameCount;
        }

        /// <summary>Just before cameras render, map poses from simulation space into render space (adapter hook).</summary>
        private void OnBeginContextRendering(ScriptableRenderContext context, List<Camera> cameras)
        {
            if (m_adapter == null || m_program == null) return;
            foreach (var shot in m_shots)
            {
                if (!shot.HasPose) continue;
                var p = shot.Position; var r = shot.Rotation;
                m_adapter.ToRenderSpace(ref p, ref r);
                shot.Camera.transform.SetPositionAndRotation(p, r);
            }
            var pp = m_programPosition; var pr = m_programRotation;
            m_adapter.ToRenderSpace(ref pp, ref pr);
            m_program.transform.SetPositionAndRotation(pp, pr);
        }

        // ---------------------------------------------------------------- shot placement

        private void ComputePose(ShotCamera shot, DirectorFrame f, out Vector3 position, out Quaternion rotation)
        {
            var p = shot.Profile;
            var head = f.HeadPosition;
            var headYaw = f.HeadYaw;
            var anchorYaw = f.AnchorYaw;
            var size = Mathf.Max(1f, f.AnchorSize);

            switch (p.Shot)
            {
                case ShotId.Wide:
                {
                    // Slow lateral drift keeps the wide shot alive without distracting.
                    var drift = Quaternion.Euler(0, Mathf.Sin(m_time * 0.05f) * 8f, 0);
                    position = f.AnchorPosition + anchorYaw * drift * Vector3.Scale(p.Offset, new Vector3(size, size, size));
                    var target = Vector3.Lerp(f.AnchorPosition + Vector3.up * size * 0.08f, head, 0.35f);
                    rotation = Quaternion.LookRotation(target - position, Vector3.up);
                    break;
                }

                case ShotId.OverShoulder:
                {
                    // Look where the player looks - or at the character / target they are engaging with.
                    var engaged = f.HasPointOfInterest && (f[Signal.Dialogue] > 0.3f || f[Signal.Aiming] > 0.3f);
                    var lookTarget = engaged ? f.PointOfInterest : head + headYaw * Vector3.forward * 5f + Vector3.down * 0.4f;
                    var flat = lookTarget - head; flat.y = 0;
                    var frameYaw = flat.sqrMagnitude > 0.01f ? Quaternion.LookRotation(flat.normalized, Vector3.up) : headYaw;
                    position = PullIn(head, head + frameYaw * p.Offset);
                    rotation = Quaternion.LookRotation(lookTarget - position, Vector3.up);
                    break;
                }

                case ShotId.CloseUp:
                {
                    var focus = f.HasFocus ? f.Focus : head + headYaw * new Vector3(0, -0.35f, 0.4f);
                    // Aim between hands and face so both read on screen.
                    var target = Vector3.Lerp(focus, head, 0.3f);
                    position = PullIn(focus, focus + headYaw * p.Offset);
                    rotation = Quaternion.LookRotation(target - position, Vector3.up);
                    break;
                }

                case ShotId.Pov:
                {
                    // The player's eyes. Level the horizon (no head roll) but keep where they look.
                    position = head + headYaw * p.Offset;
                    var forward = f.HeadRotation * Vector3.forward;
                    rotation = forward.sqrMagnitude > 1e-4f ? Quaternion.LookRotation(forward, Vector3.up) : headYaw;
                    break;
                }

                case ShotId.Cinematic:
                default:
                {
                    var centre = Vector3.Lerp(head, f.AnchorPosition + Vector3.up * (head.y - f.AnchorPosition.y), p.OrbitAnchorBlend);
                    var angle = m_time * p.OrbitSpeed;
                    var height = Mathf.Lerp(p.Offset.y, p.Offset.z, 0.5f + 0.5f * Mathf.Sin(m_time * 0.11f)); // crane up/down
                    var desired = centre + Quaternion.Euler(0, angle, 0) * anchorYaw * Vector3.back * p.Offset.x + Vector3.up * height;
                    position = PullIn(centre, desired);
                    rotation = Quaternion.LookRotation(head + Vector3.down * 0.15f - position, Vector3.up);
                    break;
                }
            }
        }

        private static void ApplySmoothing(ShotCamera shot, Vector3 position, Quaternion rotation, float dt)
        {
            var rate = shot.Profile.Smoothing;
            var rotationRate = shot.Profile.RotationSmoothing >= 0 ? shot.Profile.RotationSmoothing : rate;
            // Snap instead of gliding across the world after a teleport or level load.
            if (!shot.HasPose || rate <= 0 || dt <= 0 || (shot.Position - position).sqrMagnitude > 400f)
            {
                shot.Position = position;
                shot.Rotation = rotation;
                shot.HasPose = true;
                return;
            }
            shot.Position = Vector3.Lerp(shot.Position, position, 1f - Mathf.Exp(-rate * dt));
            shot.Rotation = Quaternion.Slerp(shot.Rotation, rotation, 1f - Mathf.Exp(-rotationRate * dt));
        }

        /// <summary>Keep player-relative cameras on the near side of walls, sails and furniture.</summary>
        private Vector3 PullIn(Vector3 subject, Vector3 desired)
        {
            var direction = desired - subject;
            var distance = direction.magnitude;
            if (distance < 1e-3f) return desired;
            return Physics.SphereCast(subject, 0.12f, direction / distance, out var hit, distance, m_occlusionMask, QueryTriggerInteraction.Ignore)
                ? subject + direction / distance * Mathf.Max(0.25f, hit.distance - 0.08f)
                : desired;
        }

        private void Measure(ShotCamera shot, DirectorFrame f, float dt)
        {
            var head = f.HeadPosition;
            if (shot.Id == ShotId.Pov)
            {
                // Looking out of the player's head: never occluded, the hands are what the player sees, and it is framed by definition.
                shot.SubjectVisible = true;
                shot.FocusVisible = f.HasFocus;
                shot.OccludedSeconds = 0;
                shot.Framing = 0.7f;
                return;
            }
            shot.SubjectVisible = !Physics.Linecast(shot.Position, head, m_occlusionMask, QueryTriggerInteraction.Ignore);
            shot.FocusVisible = f.HasFocus && !Physics.Linecast(shot.Position, f.Focus, m_occlusionMask, QueryTriggerInteraction.Ignore);
            shot.OccludedSeconds = shot.SubjectVisible ? 0 : shot.OccludedSeconds + dt;

            // Framing: is the head on screen, roughly in the upper-centre region, and not too tiny?
            var toHead = head - shot.Position;
            var local = Quaternion.Inverse(shot.Rotation) * toHead;
            if (local.z <= 0.05f) { shot.Framing = 0; return; }
            var tanHalf = Mathf.Tan(shot.Profile.FieldOfView * 0.5f * Mathf.Deg2Rad);
            var aspect = m_programResolution.x / (float)m_programResolution.y;
            var vx = local.x / (local.z * tanHalf * aspect); // -1..1 across the frame
            var vy = local.y / (local.z * tanHalf);
            var centred = 1f - Mathf.Clamp01(new Vector2(vx, (vy - 0.15f) * 1.3f).magnitude);
            var onScreen = Mathf.Abs(vx) < 1 && Mathf.Abs(vy) < 1 ? 1f : 0f;
            var size = Mathf.Clamp01(0.4f / (toHead.magnitude * tanHalf)); // ~1 when the head is big in frame
            var sizeScore = Mathf.Clamp01(0.3f + size); // wide shots are allowed a small player
            shot.Framing = onScreen * (0.7f * centred + 0.3f * sizeScore);
        }

        // ---------------------------------------------------------------- camera creation

        private Camera CreateCamera(string name, ShotId? shot)
        {
            var go = new GameObject(name);
            go.transform.SetParent(transform, false);
            var camera = go.AddComponent<Camera>();
            camera.nearClipPlane = 0.05f;
            camera.farClipPlane = 3000f;
            camera.stereoTargetEye = StereoTargetEyeMask.None; // never render into the headset (built-in RP)

            var player = m_adapter != null ? m_adapter.PlayerCamera : Camera.main;
            if (player != null)
            {
                camera.cullingMask = player.cullingMask & ~(1 << PopupLayer);
                camera.clearFlags = player.clearFlags;
                camera.backgroundColor = player.backgroundColor;
                camera.farClipPlane = Mathf.Max(player.farClipPlane, 100f);
            }
#if AIDIRECTOR_URP
            var data = camera.GetUniversalAdditionalCameraData();
            data.allowXRRendering = false; // URP's way of keeping the camera out of the headset
            data.renderPostProcessing = player != null && player.GetUniversalAdditionalCameraData().renderPostProcessing;
            data.antialiasing = AntialiasingMode.FastApproximateAntialiasing;
#endif
            camera.cullingMask &= ~(1 << PopupLayer);
            // The player's head is drawn for every spectator camera except the one that looks out of it.
            if (shot == ShotId.Pov) camera.cullingMask &= ~(1 << SpectatorLayer);
            else camera.cullingMask |= 1 << SpectatorLayer;
            camera.enabled = false;
            return camera;
        }

        private static RenderTexture CreateTexture(string name, Vector2Int size)
        {
            var rt = new RenderTexture(new RenderTextureDescriptor(size.x, size.y, RenderTextureFormat.ARGB32, 24) { sRGB = true })
            {
                name = name,
            };
            rt.Create();
            return rt;
        }
    }
}
