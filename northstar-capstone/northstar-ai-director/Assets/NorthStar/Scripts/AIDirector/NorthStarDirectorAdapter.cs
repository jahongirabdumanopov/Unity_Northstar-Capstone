// AI Director <-> NorthStar.
//
// The only NorthStar-specific code of the AI Director. It does not change the game: it only READS game state and
// turns it into the director's signals. The player's own camera, models, audio and gameplay are untouched.
//
//   Interaction  holding any grabbable, or operating a lever / crank / button (not the wheel)
//   Steering     hands on the ship's wheel
//   Aiming       operating the harpoon gun (more when it is Armed); point of interest = down the barrel
//   Dialogue     a new subtitle line, for about as long as it takes to say it; point of interest = nearest NPC
//   Action       harpoon fired / bolt airborne, boat started or stopped, story task changes, teleports
//   Locomotion   the player walking around the deck
//   Intensity    how hard the ship is rolling, pitching and turning
//   Scenic       sailing along with nothing else going on
//
// It also gives the player a head for the spectator cameras (see NorthStarSpectatorHead) - on a layer the player's
// own camera never draws, so the player's view is unchanged.
//
// NorthStar keeps the ship still for physics and moves it only for rendering (FakeMovement), so camera poses are
// mapped into render space just before drawing.

using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AICameraDirector;
using Meta.Utilities.Narrative;
using Oculus.Interaction;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Scripting;

namespace NorthStar
{
    [Preserve] // found by reflection at start-up; keep it in stripped (IL2CPP) headset builds
    public class NorthStarDirectorAdapter : DirectorAdapter
    {
        public override int Priority => 100;
        public override string GameName => "NorthStar";
        /// <summary>No PC needed: the director runs inside the Quest build and serves the stream from the headset.</summary>
        public override bool RunOnDevice => true;

        [Tooltip("Rough length of the Polaris in metres; wide and cinematic shots scale with it.")]
        [SerializeField] private float m_shipSize = 18f;

        private static readonly string[] s_ignoredOcclusionLayers =
            { "Player", "PlayerTriggers", "Ignore Raycast", "TeleportLayer", "HiddenMesh", "NarrativeTrigggers", "Water", "Rope", "Character", "UI", "Overlay UI" };

        private static readonly FieldInfo s_harpoonState = typeof(Harpoon).GetField("m_state", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo s_wheelInteractable = typeof(WheelController).GetField("m_interactable", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo s_subtitleText = typeof(Subtitle).GetField("m_text", BindingFlags.Instance | BindingFlags.NonPublic);

        // Scene references (rescanned slowly, one kind per frame, so the headset never hitches).
        private Transform m_head, m_leftHand, m_rightHand;
        private Camera m_playerCamera;
        private WheelController m_wheel;
        private GameFlowController m_flow;
        private readonly List<Grabbable> m_grabbables = new();
        private readonly List<BaseJointInteractable<float>> m_joints = new();
        private readonly List<Harpoon> m_harpoons = new();
        private readonly List<NpcController> m_npcs = new();
        private readonly List<Subtitle> m_subtitles = new();
        private int m_scanStep;
        private float m_nextScan;
        private NorthStarSpectatorHead m_spectatorHead;
        private Camera[] m_cameraBuffer = new Camera[16];

        // Signal state.
        private readonly DecayingPulse m_action = new(1.5f);
        private readonly HashSet<int> m_hookedHarpoons = new();
        private readonly Dictionary<int, string> m_harpoonStates = new();
        private readonly HashSet<string> m_tasks = new();
        private float m_interaction, m_steering, m_aiming, m_dialogue, m_locomotion, m_intensity;
        private Vector3 m_lastHead;
        private bool m_hasLastHead, m_hasLastBoat, m_lastBoatStopped;
        private Quaternion m_lastBoatRotation = Quaternion.identity;
        private string m_lastLine = "";
        private float m_talkingUntil;

        private void Awake()
        {
            SceneManager.sceneLoaded += OnSceneLoaded;
            m_spectatorHead = new NorthStarSpectatorHead(transform);
        }

        private void OnDestroy()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            m_spectatorHead?.Clear();
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            m_nextScan = 0;
            m_scanStep = 0;
            m_hookedHarpoons.Clear();
            m_harpoonStates.Clear();
            m_hasLastHead = m_hasLastBoat = false;
            m_action.Fire(0.5f);
        }

        // ---------------------------------------------------------------- DirectorAdapter hooks

        public override Camera PlayerCamera
        {
            get
            {
                if (m_playerCamera == null) ScanRig();
                return m_playerCamera != null ? m_playerCamera : Camera.main;
            }
        }

        public override int OcclusionMask => ~LayerMask.GetMask(s_ignoredOcclusionLayers);

        public override void ConfigureShots(ShotProfile[] profiles)
        {
            foreach (var p in profiles)
            {
                switch (p.Shot)
                {
                    case ShotId.Wide:
                        // NorthStar only draws the ocean within a fixed radius of each camera: stay within ~45 m.
                        p.Offset = new Vector3(-0.75f, 0.42f, -0.9f);
                        p.FieldOfView = 55;
                        break;
                    case ShotId.Pov:
                        // Close to what the player sees (Quest FOV is ~100 deg), a little narrower for a 16:9 screen.
                        p.FieldOfView = 85;
                        break;
                    case ShotId.Cinematic:
                        p.Offset = new Vector3(6f, 0.6f, 3.5f);
                        p.OrbitSpeed = 6f;
                        p.OrbitAnchorBlend = 0.25f;
                        break;
                }
            }
        }

        public override void ToRenderSpace(ref Vector3 position, ref Quaternion rotation)
        {
            var boat = BoatController.Instance;
            var fake = boat != null ? boat.MovementSource : null;
            if (fake == null) return;
            var delta = fake.transform.rotation * Quaternion.Inverse(fake.OriginalRotation);
            position = delta * (position - fake.OriginalPosition) + fake.transform.position;
            rotation = delta * rotation;
        }

        // ---------------------------------------------------------------- per frame

        public override void Fill(DirectorFrame frame, float dt)
        {
            Rescan();
            m_spectatorHead?.Update();

            frame.Loading = m_flow != null && m_flow.IsLoading;
            if (m_head == null)
            {
                frame.HasSubject = false;
                return;
            }

            frame.HasSubject = true;
            frame.HeadPosition = m_head.position;
            frame.HeadRotation = m_head.rotation;

            var boat = BoatController.Instance;
            if (boat != null)
            {
                frame.AnchorPosition = boat.transform.position;
                frame.AnchorRotation = boat.transform.rotation;
                frame.AnchorSize = m_shipSize;
            }
            else
            {
                frame.AnchorPosition = m_head.position + Vector3.down * 1.5f;
                frame.AnchorRotation = frame.HeadYaw;
                frame.AnchorSize = 5f;
            }

            // --- what are the hands doing? ---------------------------------------------------------
            var held = 0; var heldCentre = Vector3.zero;
#pragma warning disable CS0618 // SelectingPointsCount is what NorthStar itself uses (BaseJointInteractable.IsGrabbing)
            foreach (var g in m_grabbables)
            {
                if (g == null || !g.isActiveAndEnabled || g.SelectingPointsCount == 0) continue;
                held++;
                heldCentre += g.transform.position;
            }
#pragma warning restore CS0618
            var wheelJoint = m_wheel != null && s_wheelInteractable != null ? s_wheelInteractable.GetValue(m_wheel) as BaseJointInteractable<float> : null;
            var wheelGrabbed = wheelJoint != null && wheelJoint.IsGrabbing();
            var otherJointGrabbed = false;
            foreach (var joint in m_joints)
            {
                if (joint == null || joint == wheelJoint || !joint.IsGrabbing()) continue;
                otherJointGrabbed = true;
                break;
            }

            if (held > 0) { frame.Focus = heldCentre / held; frame.HasFocus = true; }
            else if (m_leftHand != null && m_rightHand != null) { frame.Focus = (m_leftHand.position + m_rightHand.position) * 0.5f; frame.HasFocus = true; }

            var (harpoon, harpoonDistance) = NearestHarpoon(m_head.position);
            var harpoonState = harpoon != null && s_harpoonState != null ? s_harpoonState.GetValue(harpoon)?.ToString() ?? "" : "";
            var atHarpoon = harpoon != null && harpoonDistance < 1.6f && (held > 0 || otherJointGrabbed);
            var aimingTarget = atHarpoon ? harpoonState == "Armed" ? 1f : 0.6f : 0f;

            m_interaction = Rise(m_interaction, held > 0 || otherJointGrabbed ? 1f : 0f, 8f, 1.2f, dt);
            m_steering = Rise(m_steering, wheelGrabbed ? 1f : 0f, 6f, 0.8f, dt);
            m_aiming = Rise(m_aiming, aimingTarget, 6f, 0.8f, dt);
            if (atHarpoon && harpoon.BoltSpawnPoint != null)
            {
                frame.PointOfInterest = harpoon.BoltSpawnPoint.position + harpoon.BoltSpawnPoint.forward * 25f;
                frame.HasPointOfInterest = true;
            }

            // --- dialogue: a new subtitle line counts for about as long as it takes to say it --------
            var line = CurrentSubtitle();
            if (line != m_lastLine)
            {
                m_lastLine = line;
                if (line.Length > 0) m_talkingUntil = Time.unscaledTime + Mathf.Clamp(2f + line.Length * 0.065f, 2.5f, 12f);
            }
            var talking = line.Length > 0 && Time.unscaledTime < m_talkingUntil;
            m_dialogue = Rise(m_dialogue, talking ? 1f : 0f, 5f, 0.5f, dt);
            if (talking && !frame.HasPointOfInterest)
            {
                var npc = m_npcs.Where(n => n != null).OrderBy(n => (n.transform.position - m_head.position).sqrMagnitude).FirstOrDefault();
                if (npc != null)
                {
                    frame.PointOfInterest = npc.transform.position + Vector3.up * 1.55f;
                    frame.HasPointOfInterest = true;
                }
            }

            // --- events --------------------------------------------------------------------------------
            DetectEvents(boat);

            // --- motion ----------------------------------------------------------------------------------
            if (m_hasLastHead && dt > 1e-4f)
            {
                var delta = m_head.position - m_lastHead;
                delta.y = 0;
                if (delta.magnitude > 1.0f) m_action.Fire(0.6f); // teleport
                else m_locomotion = Smooth.Toward(m_locomotion, Mathf.InverseLerp(0.25f, 1.4f, delta.magnitude / dt), 2.5f, dt);
            }
            m_lastHead = m_head.position;
            m_hasLastHead = true;

            var fake = boat != null ? boat.MovementSource : null;
            if (fake != null)
            {
                var euler = fake.CurrentRotation.eulerAngles;
                var tilt = Mathf.Max(Mathf.Abs(Mathf.DeltaAngle(0, euler.x)), Mathf.Abs(Mathf.DeltaAngle(0, euler.z)));
                var turnRate = m_hasLastBoat && dt > 1e-4f ? Mathf.Abs(Mathf.DeltaAngle(m_lastBoatRotation.eulerAngles.y, euler.y)) / dt : 0;
                m_lastBoatRotation = fake.CurrentRotation;
                m_hasLastBoat = true;
                m_intensity = Smooth.Toward(m_intensity, Mathf.Clamp01(Mathf.Max(tilt / 10f, turnRate / 8f)), 0.8f, dt);
            }
            else
            {
                m_intensity = Smooth.Toward(m_intensity, 0, 0.8f, dt);
            }

            var action = m_action.Update(dt);
            frame[Signal.Interaction] = m_interaction;
            frame[Signal.Steering] = m_steering;
            frame[Signal.Aiming] = m_aiming;
            frame[Signal.Dialogue] = m_dialogue;
            frame[Signal.Action] = action;
            frame[Signal.Locomotion] = m_locomotion;
            frame[Signal.Intensity] = m_intensity;
            var busy = Mathf.Max(m_interaction, m_dialogue, m_steering * 0.6f, m_aiming, action, m_locomotion);
            frame[Signal.Scenic] = (1f - busy) * (boat != null && !boat.Stopped ? 1f : 0.6f);
        }

        private void DetectEvents(BoatController boat)
        {
            foreach (var harpoon in m_harpoons)
            {
                if (harpoon == null) continue;
                var id = harpoon.GetInstanceID();
                if (m_hookedHarpoons.Add(id)) harpoon.OnFire.AddListener(() => m_action.Fire(1f));
                var state = s_harpoonState != null ? s_harpoonState.GetValue(harpoon)?.ToString() ?? "" : "";
                if (m_harpoonStates.TryGetValue(id, out var was) && was != state && state == "Airborne") m_action.Fire(1f);
                m_harpoonStates[id] = state;
            }

            var stopped = boat != null && boat.Stopped;
            if (boat != null && stopped != m_lastBoatStopped) m_action.Fire(0.7f);
            m_lastBoatStopped = stopped;

            // Story beats: a narrative task starting or finishing is a small "something happened".
            try
            {
                var current = TaskManager.CurrentTasks;
                if (current != null)
                {
                    var changed = false;
                    var now = new HashSet<string>();
                    foreach (var task in current)
                    {
                        if (task == null) continue;
                        now.Add(task.ID);
                        if (!m_tasks.Contains(task.ID)) changed = true;
                    }
                    if (now.Count != m_tasks.Count) changed = true;
                    if (changed)
                    {
                        if (m_tasks.Count > 0) m_action.Fire(0.35f);
                        m_tasks.Clear();
                        m_tasks.UnionWith(now);
                    }
                }
            }
            catch
            {
                // TaskManager not initialised in this scene (e.g. the launch menu).
            }
        }

        // ---------------------------------------------------------------- scene references

        private void Rescan()
        {
            if (m_head == null) ScanRig();
            if (Time.unscaledTime < m_nextScan) return;

            // One FindObjectsByType per frame, cycling, so the headset never sees a long frame.
            switch (m_scanStep++)
            {
                case 0: ScanRig(); KeepSpectatorLayerOutOfPlayerCameras(); break;
                case 1: Refill(m_grabbables); break;
                case 2: Refill(m_joints); break;
                case 3: Refill(m_harpoons); break;
                case 4: Refill(m_npcs); break;
                case 5: Refill(m_subtitles); break;
                default:
                    m_wheel = FindAnyObjectByType<WheelController>();
                    m_flow = FindAnyObjectByType<GameFlowController>(); // not .Instance: that would create one
                    m_scanStep = 0;
                    m_nextScan = Time.unscaledTime + 3f;
                    break;
            }
        }

        private void ScanRig()
        {
            var rig = FindAnyObjectByType<OVRCameraRig>();
            if (rig != null)
            {
                m_head = rig.centerEyeAnchor;
                m_leftHand = rig.leftHandAnchor;
                m_rightHand = rig.rightHandAnchor;
                m_playerCamera = m_head != null ? m_head.GetComponent<Camera>() : null;
            }
            else
            {
                m_playerCamera = Camera.main;
                m_head = m_playerCamera != null ? m_playerCamera.transform : null;
                m_leftHand = m_rightHand = null;
            }
        }

        /// <summary>The spectator-only layer (the player's head) must never be drawn by the player's own cameras.</summary>
        private void KeepSpectatorLayerOutOfPlayerCameras()
        {
            var count = Camera.allCamerasCount;
            if (m_cameraBuffer.Length < count) m_cameraBuffer = new Camera[count + 8];
            count = Camera.GetAllCameras(m_cameraBuffer);
            for (var i = 0; i < count; i++)
            {
                var camera = m_cameraBuffer[i];
                if (camera == null || camera.GetComponentInParent<ShotRig>() != null) continue; // the director's own cameras draw it
                camera.cullingMask &= ~(1 << ShotRig.SpectatorLayer);
            }
        }

        private static void Refill<T>(List<T> list) where T : Object
        {
            list.Clear();
            list.AddRange(FindObjectsByType<T>(FindObjectsInactive.Exclude, FindObjectsSortMode.None));
        }

        private string CurrentSubtitle()
        {
            if (s_subtitleText == null) return "";
            foreach (var subtitle in m_subtitles)
            {
                if (subtitle == null) continue;
                if (s_subtitleText.GetValue(subtitle) is TMP_Text text && text != null && text.isActiveAndEnabled && !string.IsNullOrEmpty(text.text))
                    return subtitle.Id + ":" + text.text;
            }
            return "";
        }

        private (Harpoon, float) NearestHarpoon(Vector3 from)
        {
            Harpoon best = null; var bestDistance = float.MaxValue;
            foreach (var h in m_harpoons)
            {
                if (h == null) continue;
                var d = Vector3.Distance(from, h.transform.position);
                if (d < bestDistance) { best = h; bestDistance = d; }
            }
            return (best, bestDistance);
        }

        private static float Rise(float current, float target, float up, float down, float dt) =>
            Smooth.Toward(current, target, target > current ? up : down, dt);
    }
}
