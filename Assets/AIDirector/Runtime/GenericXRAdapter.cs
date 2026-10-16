// AI Director - fallback adapter that works with any Unity VR game, with no game-specific code.
//
// It only uses what every XR game has: the main (head) camera, and the controllers reported by UnityEngine.XR.
// From head/hand motion and controller buttons it derives the semantic signals:
//   Interaction  - a grip is held, or the hands are working in front of the body
//   Aiming       - a trigger is half-pressed with the arm extended and steady
//   Action       - fast hand swings / trigger pulls / teleports (decaying pulse)
//   Locomotion   - the head is moving horizontally
//   Intensity    - overall motion energy
//   Scenic       - nothing much is happening
// Dialogue and Steering need game knowledge, so they stay at 0 here; a game adapter can fill them.

using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Scripting;
using UnityEngine.XR;

namespace AICameraDirector
{
    [Preserve]
    public class GenericXRAdapter : DirectorAdapter
    {
        public override int Priority => 0;
        public override string GameName => "Generic XR game";

        [SerializeField] private float m_playAreaSize = 4f;

        private Camera m_head;
        private Transform m_origin;
        private float m_nextScan;

        private Vector3 m_lastHead, m_lastLeft, m_lastRight;
        private bool m_hasLast;
        private float m_energy;
        private readonly DecayingPulse m_action = new(1.2f);
        private float m_interaction, m_aiming, m_locomotion;
        private readonly List<InputDevice> m_devices = new();

        public override Camera PlayerCamera => m_head != null ? m_head : Camera.main;

        public override void Fill(DirectorFrame frame, float dt)
        {
            if (m_head == null || Time.unscaledTime >= m_nextScan)
            {
                m_nextScan = Time.unscaledTime + 2f;
                m_head = Camera.main;
                if (m_head == null)
                {
                    // Some rigs do not tag the head camera; take the first camera that renders to the headset.
                    foreach (var cam in Camera.allCameras)
                    {
                        if (cam.stereoTargetEye != StereoTargetEyeMask.None && cam.targetTexture == null) { m_head = cam; break; }
                    }
                }
                m_origin = m_head != null ? m_head.transform.parent : null;
            }

            if (m_head == null)
            {
                frame.HasSubject = false;
                return;
            }

            var head = m_head.transform;
            frame.HasSubject = true;
            frame.HeadPosition = head.position;
            frame.HeadRotation = head.rotation;

            // Controllers / hands, in tracking space -> world via the camera's parent (the XR origin).
            var hasLeft = TryGetHand(XRNode.LeftHand, out var left, out var leftGrip, out var leftTrigger);
            var hasRight = TryGetHand(XRNode.RightHand, out var right, out var rightGrip, out var rightTrigger);

            if (hasLeft && hasRight) { frame.Focus = (left + right) * 0.5f; frame.HasFocus = true; }
            else if (hasLeft) { frame.Focus = left; frame.HasFocus = true; }
            else if (hasRight) { frame.Focus = right; frame.HasFocus = true; }
            else frame.Focus = head.position + frame.HeadYaw * new Vector3(0, -0.35f, 0.4f);

            // If something is held, focus on whichever hand is gripping.
            if (hasRight && rightGrip > 0.5f && !(hasLeft && leftGrip > 0.5f)) frame.Focus = right;
            else if (hasLeft && leftGrip > 0.5f && !(hasRight && rightGrip > 0.5f)) frame.Focus = left;

            // Play area: the XR origin (or the head if there is none).
            frame.AnchorPosition = m_origin != null ? new Vector3(m_origin.position.x, head.position.y - 1.2f, m_origin.position.z) : head.position;
            frame.AnchorRotation = m_origin != null ? m_origin.rotation : frame.HeadYaw;
            frame.AnchorSize = m_playAreaSize;

            // --- signals from motion -------------------------------------------------------------
            var headSpeed = 0f; var handSpeed = 0f;
            if (m_hasLast && dt > 1e-4f)
            {
                var headDelta = head.position - m_lastHead;
                var horizontal = new Vector3(headDelta.x, 0, headDelta.z).magnitude;
                if (horizontal > 0.75f) m_action.Fire(0.8f); // teleport / snap move
                headSpeed = horizontal / dt;
                if (hasLeft) handSpeed = Mathf.Max(handSpeed, (left - m_lastLeft).magnitude / dt);
                if (hasRight) handSpeed = Mathf.Max(handSpeed, (right - m_lastRight).magnitude / dt);
                if (handSpeed > 2.5f && handSpeed < 20f) m_action.Fire(Mathf.InverseLerp(2.5f, 5f, handSpeed));
            }
            m_lastHead = head.position;
            if (hasLeft) m_lastLeft = left;
            if (hasRight) m_lastRight = right;
            m_hasLast = true;

            var grip = Mathf.Max(leftGrip, rightGrip);
            var trigger = Mathf.Max(leftTrigger, rightTrigger);
            if (trigger > 0.9f) m_action.Fire(0.4f);

            var handsForward = frame.HasFocus && Vector3.Dot(frame.Focus - head.position, head.forward) > 0.25f;
            var interactionTarget = Mathf.Max(grip > 0.5f ? 1f : 0f, handsForward && handSpeed > 0.15f && handSpeed < 2f ? 0.6f : 0f);
            m_interaction = Smooth.Toward(m_interaction, interactionTarget, interactionTarget > m_interaction ? 6f : 1.5f, dt);

            var armExtended = frame.HasFocus && Vector3.Distance(frame.Focus, head.position) > 0.45f;
            var aimingTarget = trigger > 0.2f && armExtended && handSpeed < 0.8f ? 1f : 0f;
            m_aiming = Smooth.Toward(m_aiming, aimingTarget, aimingTarget > m_aiming ? 4f : 1f, dt);

            m_locomotion = Smooth.Toward(m_locomotion, Mathf.InverseLerp(0.2f, 1.5f, headSpeed), 2f, dt);
            m_energy = Smooth.Toward(m_energy, Mathf.Clamp01(headSpeed * 0.4f + handSpeed * 0.25f), 0.7f, dt);
            var action = m_action.Update(dt);

            frame[Signal.Interaction] = m_interaction;
            frame[Signal.Aiming] = m_aiming;
            frame[Signal.Action] = action;
            frame[Signal.Locomotion] = m_locomotion;
            frame[Signal.Intensity] = m_energy;
            frame[Signal.Scenic] = 1f - Mathf.Max(m_interaction, m_aiming, action, m_locomotion, m_energy);
        }

        private bool TryGetHand(XRNode node, out Vector3 world, out float grip, out float trigger)
        {
            world = default; grip = 0; trigger = 0;
            m_devices.Clear();
            InputDevices.GetDevicesAtXRNode(node, m_devices);
            if (m_devices.Count == 0) return false;
            var device = m_devices[0];
            if (!device.TryGetFeatureValue(CommonUsages.devicePosition, out var local)) return false;
            device.TryGetFeatureValue(CommonUsages.grip, out grip);
            device.TryGetFeatureValue(CommonUsages.trigger, out trigger);
            world = m_origin != null ? m_origin.TransformPoint(local) : local;
            return true;
        }
    }
}
