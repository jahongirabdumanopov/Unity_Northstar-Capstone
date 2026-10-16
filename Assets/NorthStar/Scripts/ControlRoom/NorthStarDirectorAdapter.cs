// AI Director <-> NorthStar.
//
// The AI Director package (Assets/AIDirector) is game-agnostic; this adapter is everything it needs to know about
// NorthStar. It reuses the control-room plumbing from Assignment 3 Task 1 (ControlRoomContext, the telemetry
// recorder's event stream) and turns NorthStar's game state into the director's semantic signals:
//
//   Interaction  holding any grabbable, or operating a lever / crank / button (not the wheel)
//   Steering     hands on the ship's wheel
//   Aiming       operating the harpoon gun (more when it is Armed); point of interest = down the barrel
//   Dialogue     a subtitle line is on screen; point of interest = the nearest NPC
//   Action       harpoon fired, bolt hit/airborne, boat started/stopped, task changes, levers, teleports
//   Locomotion   the player walking/teleporting around the deck
//   Intensity    how hard the ship is rolling / pitching / turning
//   Scenic       sailing along with nothing else going on
//
// It also handles NorthStar's "fake movement": the ship stays put for physics and only moves for rendering, so
// camera poses are mapped into render space just before drawing (same trick as SpectatorCameraRig).
// When the AI Director runs, the Task 1 rig keeps logging telemetry but stops drawing its own program output.

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using AICameraDirector;
using UnityEngine;
using UnityEngine.Scripting;

namespace NorthStar.ControlRoom
{
    [Preserve] // found by reflection at start-up; keep it in stripped (IL2CPP) headset builds
    public class NorthStarDirectorAdapter : DirectorAdapter
    {
        public override int Priority => 100;
        public override string GameName => "NorthStar";
        /// <summary>
        /// We have no Windows PC for Quest Link, so the director runs inside the Quest build as well: it directs and
        /// serves the program feed to browsers (Mac over USB, or anything on the same Wi-Fi). It renders only while
        /// someone is watching, so it costs nothing otherwise.
        /// </summary>
        public override bool RunOnDevice => true;

        [Tooltip("Turn off the Task 1 rig's program camera (the AI Director owns the screen now).")]
        [SerializeField] private bool m_disableLegacyProgram = true;
        [Tooltip("Stop rendering the 13 Task 1 monitor cameras (their telemetry is still logged). Saves a lot of GPU.")]
        [SerializeField] private bool m_disableLegacyMonitors = true;
        [Tooltip("Rough length of the Polaris in metres; wide and cinematic shots scale with it.")]
        [SerializeField] private float m_shipSize = 18f;

        private static readonly string[] s_ignoredOcclusionLayers =
            { "Player", "PlayerTriggers", "Ignore Raycast", "TeleportLayer", "HiddenMesh", "NarrativeTrigggers", "Water", "Rope", "Character", "UI" };

        private static readonly FieldInfo s_harpoonState = typeof(Harpoon).GetField("m_state", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo s_wheelInteractable = typeof(WheelController).GetField("m_interactable", BindingFlags.Instance | BindingFlags.NonPublic);

        private readonly DecayingPulse m_action = new(1.5f);
        private readonly HashSet<int> m_hookedHarpoons = new();
        private float m_interaction, m_steering, m_aiming, m_dialogue, m_locomotion, m_intensity;
        private Vector3 m_lastHead;
        private bool m_hasLastHead;
        private Quaternion m_lastBoatRotation = Quaternion.identity;
        private bool m_hasLastBoat;
        private float m_nextLegacyCheck;
        private bool m_recorderHooked;
        private string m_lastLine = "";
        private float m_talkingUntil;

        // ---------------------------------------------------------------- DirectorAdapter hooks

        public override Camera PlayerCamera
        {
            get
            {
                ControlRoomContext.UpdateFrame();
                return ControlRoomContext.PlayerCamera != null ? ControlRoomContext.PlayerCamera : Camera.main;
            }
        }

        public override int OcclusionMask => ~LayerMask.GetMask(s_ignoredOcclusionLayers);

        public override string PreferredLogDirectory
        {
            get
            {
                var recorder = ExhaustiveTelemetryRecorder.Instance;
                return recorder != null ? Path.Combine(recorder.SessionDirectory, "director") : null;
            }
        }

        public override void ConfigureShots(ShotProfile[] profiles)
        {
            foreach (var p in profiles)
            {
                switch (p.Shot)
                {
                    case ShotId.Wide:
                        // Behind and above the stern quarter. NorthStar only draws the ocean within a fixed radius of
                        // each camera, so wide shots must stay within ~45 m or the ship floats over an empty background.
                        p.Offset = new Vector3(-0.75f, 0.42f, -0.9f);
                        p.FieldOfView = 55;
                        break;
                    case ShotId.Cinematic:
                        p.Offset = new Vector3(6f, 0.6f, 3.5f); // radius 6 m, crane 0.6-3.5 m above the head
                        p.OrbitSpeed = 6f;
                        p.OrbitAnchorBlend = 0.25f;
                        break;
                }
            }
        }

        public override void ToRenderSpace(ref Vector3 position, ref Quaternion rotation)
        {
            var boat = ControlRoomContext.Boat;
            var fake = boat != null ? boat.MovementSource : null;
            if (fake == null) return;
            var delta = fake.transform.rotation * Quaternion.Inverse(fake.OriginalRotation);
            position = delta * (position - fake.OriginalPosition) + fake.transform.position;
            rotation = delta * rotation;
        }

        public override void OnCut(CutInfo cut)
        {
            ExhaustiveTelemetryRecorder.Instance?.LogEvent("AIDirector", cut.Mode == DirectorMode.Auto ? "ai_cut" : "operator_cut",
                $"{cut.From.Key()}->{cut.To.Key()} ({cut.Transition}) {cut.Reason} p={cut.Confidence:0.00}");
        }

        // ---------------------------------------------------------------- per frame

        public override void Fill(DirectorFrame frame, float dt)
        {
            ControlRoomContext.UpdateFrame();
            ConfigureLegacyRig();
            HookGameEvents();

            var head = ControlRoomContext.Head;
            var flow = ControlRoomContext.GameFlow;
            frame.Loading = flow != null && flow.IsLoading;
            if (head == null)
            {
                frame.HasSubject = false;
                return;
            }

            frame.HasSubject = true;
            frame.HeadPosition = head.position;
            frame.HeadRotation = head.rotation;
            frame.Focus = ControlRoomContext.InteractionFocus;
            frame.HasFocus = ControlRoomContext.HasInteractionFocus;

            var boat = ControlRoomContext.Boat;
            if (boat != null)
            {
                frame.AnchorPosition = boat.transform.position;
                frame.AnchorRotation = boat.transform.rotation;
                frame.AnchorSize = m_shipSize;
            }
            else
            {
                frame.AnchorPosition = head.position + Vector3.down * 1.5f;
                frame.AnchorRotation = frame.HeadYaw;
                frame.AnchorSize = 5f;
            }

            // --- what are the hands doing? ---------------------------------------------------------
            var wheelGrabbed = IsWheelGrabbed();
            var otherJointGrabbed = false;
            foreach (var joint in ControlRoomContext.JointInteractables)
            {
                if (joint == null || !joint.IsGrabbing()) continue;
                if (IsWheelJoint(joint)) continue;
                otherJointGrabbed = true;
                break;
            }
            var holding = ControlRoomContext.HeldGrabbables.Count > 0;

            var (harpoon, harpoonDistance) = NearestHarpoon(head.position);
            var harpoonState = harpoon != null && s_harpoonState != null ? s_harpoonState.GetValue(harpoon)?.ToString() ?? "" : "";
            var atHarpoon = harpoon != null && harpoonDistance < 1.6f && (holding || otherJointGrabbed);
            var aimingTarget = atHarpoon ? harpoonState == "Armed" ? 1f : 0.6f : 0f;

            m_interaction = Rise(m_interaction, holding || otherJointGrabbed ? 1f : 0f, 8f, 1.2f, dt);
            m_steering = Rise(m_steering, wheelGrabbed ? 1f : 0f, 6f, 0.8f, dt);
            m_aiming = Rise(m_aiming, aimingTarget, 6f, 0.8f, dt);

            if (atHarpoon && harpoon.BoltSpawnPoint != null)
            {
                frame.PointOfInterest = harpoon.BoltSpawnPoint.position + harpoon.BoltSpawnPoint.forward * 25f;
                frame.HasPointOfInterest = true;
            }

            // --- dialogue ------------------------------------------------------------------------------
            // A line counts as "someone is talking" for about as long as it takes to say it, from the moment it appears.
            // (Subtitles can stay on screen long after the voice line ends - FreeSailing even leaves a "TEST" line up.)
            var line = "";
            foreach (var subtitle in ControlRoomContext.Subtitles)
            {
                var text = ControlRoomContext.GetSubtitleText(subtitle);
                if (!string.IsNullOrEmpty(text)) { line = subtitle.Id + ":" + text; break; }
            }
            if (line != m_lastLine)
            {
                m_lastLine = line;
                if (line.Length > 0) m_talkingUntil = Time.unscaledTime + Mathf.Clamp(2f + line.Length * 0.065f, 2.5f, 12f);
            }
            var talking = line.Length > 0 && Time.unscaledTime < m_talkingUntil;
            m_dialogue = Rise(m_dialogue, talking ? 1f : 0f, 5f, 0.5f, dt);
            if (talking && !frame.HasPointOfInterest)
            {
                var npc = NearestNpc(head.position);
                if (npc != null)
                {
                    frame.PointOfInterest = npc.transform.position + Vector3.up * 1.55f;
                    frame.HasPointOfInterest = true;
                }
            }

            // --- motion ----------------------------------------------------------------------------------
            if (m_hasLastHead && dt > 1e-4f)
            {
                var delta = head.position - m_lastHead;
                delta.y = 0;
                if (delta.magnitude > 1.0f) m_action.Fire(0.6f); // teleport
                else m_locomotion = Smooth.Toward(m_locomotion, Mathf.InverseLerp(0.25f, 1.4f, delta.magnitude / dt), 2.5f, dt);
            }
            m_lastHead = head.position;
            m_hasLastHead = true;

            var fake = boat != null ? boat.MovementSource : null;
            if (fake != null)
            {
                var rotation = fake.CurrentRotation;
                var euler = rotation.eulerAngles;
                var tilt = Mathf.Max(Mathf.Abs(Mathf.DeltaAngle(0, euler.x)), Mathf.Abs(Mathf.DeltaAngle(0, euler.z)));
                var turnRate = m_hasLastBoat && dt > 1e-4f ? Mathf.Abs(Mathf.DeltaAngle(m_lastBoatRotation.eulerAngles.y, euler.y)) / dt : 0;
                m_lastBoatRotation = rotation;
                m_hasLastBoat = true;
                var target = Mathf.Clamp01(Mathf.Max(tilt / 10f, turnRate / 8f));
                m_intensity = Smooth.Toward(m_intensity, target, 0.8f, dt);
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
            var sailing = boat != null && !boat.Stopped ? 1f : 0.6f;
            frame[Signal.Scenic] = (1f - busy) * sailing;
        }

        // ---------------------------------------------------------------- helpers

        private static float Rise(float current, float target, float up, float down, float dt) =>
            Smooth.Toward(current, target, target > current ? up : down, dt);

        private void ConfigureLegacyRig()
        {
            if (Time.unscaledTime < m_nextLegacyCheck) return;
            m_nextLegacyCheck = Time.unscaledTime + 2f;
            var rig = SpectatorCameraRig.Instance;
            if (rig != null)
            {
                if (m_disableLegacyProgram) rig.ProgramOutputEnabled = false;
                if (m_disableLegacyMonitors) rig.MonitorsEnabled = false;
            }
            // The Task 1 number keys (views 1-10) would clash with the director's 1-4.
            var input = FindAnyObjectByType<ControlRoomInput>();
            if (input != null) input.KeyboardEnabled = false;
        }

        private void HookGameEvents()
        {
            foreach (var harpoon in ControlRoomContext.Harpoons)
            {
                if (harpoon == null || !m_hookedHarpoons.Add(harpoon.GetInstanceID())) continue;
                harpoon.OnFire.AddListener(() => m_action.Fire(1f));
            }

            var recorder = ExhaustiveTelemetryRecorder.Instance;
            if (!m_recorderHooked && recorder != null)
            {
                m_recorderHooked = true;
                recorder.EventLogged += OnGameEvent;
            }
        }

        /// <summary>Everything the Task 1 recorder sees (derived events + every UnityEvent in the game).</summary>
        private void OnGameEvent(float t, string source, string name, string args)
        {
            if (source == "AIDirector" || source == "ControlRoom" || source == "Operator") return;
            switch (name)
            {
                case "harpoon_state" when args.EndsWith("Airborne"):
                    m_action.Fire(1f);
                    return;
                case "boat_started":
                case "boat_stopped":
                    m_action.Fire(0.7f);
                    return;
                case "task_started":
                case "task_ended":
                    m_action.Fire(0.35f);
                    return;
                case "scene_loaded":
                    m_hookedHarpoons.Clear();
                    m_hasLastHead = m_hasLastBoat = false;
                    return;
            }
            // Raw UnityEvents (levers, buttons, splashes, hits...).
            var lower = name.ToLowerInvariant();
            if (lower.Contains("fire") || lower.Contains("hit") || lower.Contains("splash") || lower.Contains("impact") || lower.Contains("explode"))
                m_action.Fire(0.8f);
            else if (lower.Contains("press") || lower.Contains("pull") || lower.Contains("release") || lower.Contains("activate"))
                m_action.Fire(0.45f);
        }

        private static bool IsWheelGrabbed()
        {
            var wheel = ControlRoomContext.Wheel;
            if (wheel == null || s_wheelInteractable == null) return false;
            return s_wheelInteractable.GetValue(wheel) is BaseJointInteractable<float> joint && joint != null && joint.IsGrabbing();
        }

        private static bool IsWheelJoint(BaseJointInteractable<float> joint)
        {
            var wheel = ControlRoomContext.Wheel;
            return wheel != null && s_wheelInteractable != null && ReferenceEquals(s_wheelInteractable.GetValue(wheel), joint);
        }

        private static (Harpoon, float) NearestHarpoon(Vector3 from)
        {
            Harpoon best = null; var bestDistance = float.MaxValue;
            foreach (var h in ControlRoomContext.Harpoons)
            {
                if (h == null) continue;
                var d = Vector3.Distance(from, h.transform.position);
                if (d < bestDistance) { best = h; bestDistance = d; }
            }
            return (best, bestDistance);
        }

        private static NpcController NearestNpc(Vector3 from) =>
            ControlRoomContext.Npcs.Where(n => n != null).OrderBy(n => (n.transform.position - from).sqrMagnitude).FirstOrDefault();

        private void OnDestroy()
        {
            var recorder = ExhaustiveTelemetryRecorder.Instance;
            if (recorder != null) recorder.EventLogged -= OnGameEvent;
        }
    }
}
