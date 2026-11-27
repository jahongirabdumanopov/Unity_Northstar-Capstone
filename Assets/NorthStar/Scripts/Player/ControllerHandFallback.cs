// Copyright (c) Meta Platforms, Inc. and affiliates.
using System.Collections.Generic;
using Oculus.Interaction;
using Oculus.Interaction.GrabAPI;
using Oculus.Interaction.Input;
using UnityEngine;
using UnityEngine.SceneManagement;
using XRCommonUsages = UnityEngine.XR.CommonUsages;
using XRInputDevices = UnityEngine.XR.InputDevices;
using XRNode = UnityEngine.XR.XRNode;
using XRSettings = UnityEngine.XR.XRSettings;

namespace NorthStar
{
    /// <summary>
    /// PC VR fallback for the player's hands.
    ///
    /// North Star draws hands, not controllers, and builds them from Meta hand-tracking data. While controllers are held,
    /// the Quest runtime turns them into hand poses ("controller driven hand poses"). Over Quest Link on a PC that data
    /// often never arrives (it needs developer runtime features), so the hands never appear and nothing can be grabbed.
    ///
    /// This modifier sits between each FromOVRHandDataSource and the rest of the hand chain. Real hand data passes
    /// through untouched. When there is none but the controller is tracked, it builds a hand from the controller:
    /// the wrist follows the controller, grip curls the middle, ring and pinky fingers, trigger curls the index finger.
    /// While it is synthesising, the grab detection of that hand reads grip / trigger directly instead of measuring
    /// finger joints.
    ///
    /// Installed at runtime on every scene load; no scene or prefab changes. Does nothing on Android (Quest builds).
    /// </summary>
    public class ControllerHandFallback : DataModifier<HandDataAsset>
    {
        // ---------------------------------------------------------------- bootstrap

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            if (Application.platform == RuntimePlatform.Android) return;
            SceneManager.sceneLoaded -= OnSceneLoaded;
            SceneManager.sceneLoaded += OnSceneLoaded;
            InstallAll();
        }

        private static void OnSceneLoaded(Scene scene, LoadSceneMode mode) => InstallAll();

        private static readonly bool[] s_synthesizing = new bool[2];
        private static bool s_loggedEnvironment;

        /// <summary>True while the given hand is being built from its controller.</summary>
        public static bool IsSynthesizing(Handedness handedness) => s_synthesizing[(int)handedness];

        private static void InstallAll()
        {
            LogEnvironmentOnce();

            var handSources = Object.FindObjectsByType<FromOVRHandDataSource>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            if (handSources.Length == 0) return;
            var controllerSources = Object.FindObjectsByType<FromOVRControllerDataSource>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            var modifiers = Object.FindObjectsByType<DataModifier<HandDataAsset>>(FindObjectsInactive.Include, FindObjectsSortMode.None);

            foreach (var handSource in handSources)
            {
                if (handSource.GetComponent<ControllerHandFallback>() != null) continue;
                var handedness = handSource.GetData().Config.Handedness;

                FromOVRControllerDataSource controller = null;
                foreach (var c in controllerSources)
                {
                    if (c.GetData().Config != null && c.GetData().Config.Handedness == handedness) { controller = c; break; }
                }

                var fallback = handSource.gameObject.AddComponent<ControllerHandFallback>();
                fallback.m_handedness = handedness;
                fallback.m_controller = controller;
                fallback.InjectAllDataModifier(UpdateModeFlags.AfterPreviousStep, handSource, handSource, true);

                // Everything that read the OVR hand source now reads the fallback instead.
                var rewired = 0;
                foreach (var modifier in modifiers)
                {
                    if (modifier == null || modifier == fallback) continue;
                    if (!ReferenceEquals(modifier.ModifyDataFromSource, handSource)) continue;
                    if (modifier.Started)
                    {
                        modifier.ResetSources(fallback, fallback, modifier.UpdateMode);
                    }
                    else
                    {
                        modifier.InjectModifyDataFromSource(fallback);
                        modifier.InjectUpdateAfter(fallback);
                    }
                    rewired++;
                }
                Debug.Log($"[ControllerHandFallback] Installed for {handedness} hand ({handSource.name}); controller source: {(controller != null ? controller.name : "none, Unity XR only")}; rewired {rewired} hand modifier(s).");
            }

            // Grab detection: read grip / trigger while a hand is synthesised.
            foreach (var api in Object.FindObjectsByType<HandGrabAPI>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (api.Hand == null) continue;
                if (api.GetComponent<FallbackGrabMarker>() != null) continue;
                api.gameObject.AddComponent<FallbackGrabMarker>();
                var handedness = api.Hand.Handedness;
                api.InjectOptionalFingerPinchAPI(new SwitchingFingerAPI(new FingerPinchGrabAPI(api.Hmd), new FingerRawPinchAPI(), handedness));
                api.InjectOptionalFingerGrabAPI(new SwitchingFingerAPI(new FingerPalmGrabAPI(), new FingerRawPinchAPI(), handedness));
            }
        }

        private static void LogEnvironmentOnce()
        {
            if (s_loggedEnvironment) return;
            s_loggedEnvironment = true;
            string loader = "none";
            try
            {
                var settings = UnityEngine.XR.Management.XRGeneralSettings.Instance;
                if (settings != null && settings.Manager != null && settings.Manager.activeLoader != null)
                    loader = settings.Manager.activeLoader.name;
            }
            catch (System.Exception) { }
            Debug.Log($"[ControllerHandFallback] XR loader: {loader}; XR device: {XRSettings.loadedDeviceName}; " +
                      $"OVRPlugin initialized: {OVRPlugin.initialized}; controllers: {OVRInput.GetConnectedControllers()}; " +
                      $"hand tracking enabled: {OVRPlugin.GetHandTrackingEnabled()}");
        }

        private sealed class FallbackGrabMarker : MonoBehaviour { }

        /// <summary>Uses the normal joint-based grab detection, or grip / trigger flags while the hand is synthesised.</summary>
        private sealed class SwitchingFingerAPI : IFingerAPI
        {
            private readonly IFingerAPI m_normal;
            private readonly IFingerAPI m_raw;
            private readonly Handedness m_handedness;

            public SwitchingFingerAPI(IFingerAPI normal, IFingerAPI raw, Handedness handedness)
            {
                m_normal = normal;
                m_raw = raw;
                m_handedness = handedness;
            }

            private IFingerAPI Active => IsSynthesizing(m_handedness) ? m_raw : m_normal;
            public bool GetFingerIsGrabbing(HandFinger finger) => Active.GetFingerIsGrabbing(finger);
            public bool GetFingerIsGrabbingChanged(HandFinger finger, bool targetPinchState) => Active.GetFingerIsGrabbingChanged(finger, targetPinchState);
            public float GetFingerGrabScore(HandFinger finger) => Active.GetFingerGrabScore(finger);
            public Vector3 GetWristOffsetLocal() => Active.GetWristOffsetLocal();

            public void Update(IHand hand)
            {
                m_normal.Update(hand);
                m_raw.Update(hand);
            }
        }

        // ---------------------------------------------------------------- per hand

        private Handedness m_handedness;
        private FromOVRControllerDataSource m_controller;
        private bool m_wasSynthesizing;

        // Where the wrist sits relative to the controller (controller space, metres). Mirrored in x for the left hand.
        private static readonly Vector3 s_wristOffsetRight = new(0.015f, -0.025f, -0.085f);
        // How far the fingers point down from the controller's forward axis.
        private const float WRIST_PITCH_DEGREES = 20f;

        private struct ControllerState
        {
            public Pose Pose;
            public Pose PointerPose;
            public float Grip;
            public float Trigger;
            public bool GripButton;
            public bool TriggerButton;
            public bool ThumbTouch;
            public bool IndexTouch;
            public bool IsDominant;
        }

        protected override void Apply(HandDataAsset data)
        {
            var hasRealHand = data.IsDataValid && data.IsConnected && data.IsTracked;
            var controller = default(ControllerState);
            var synthesize = !hasRealHand && TryGetController(out controller);

            if (synthesize) BuildHand(data, controller, m_handedness);

            s_synthesizing[(int)m_handedness] = synthesize;
            if (synthesize != m_wasSynthesizing)
            {
                m_wasSynthesizing = synthesize;
                Debug.Log($"[ControllerHandFallback] {m_handedness} hand: {(synthesize ? "no hand-tracking data, building the hand from the controller" : "using hand-tracking data")}");
            }
        }

        private bool TryGetController(out ControllerState state)
        {
            state = default;

            // 1. Meta input (OVRInput), the same source the rest of the game uses.
            if (m_controller != null && m_controller.isActiveAndEnabled)
            {
                var c = m_controller.GetData();
                if (c != null && c.IsDataValid && c.IsConnected && c.IsTracked)
                {
                    state.Pose = c.RootPose;
                    state.PointerPose = c.PointerPoseOrigin != PoseOrigin.None ? c.PointerPose : c.RootPose;
                    state.Grip = c.Input.Grip;
                    state.Trigger = c.Input.Trigger;
                    state.GripButton = c.Input.GripButton;
                    state.TriggerButton = c.Input.TriggerButton;
                    state.ThumbTouch = c.Input.PrimaryTouch || c.Input.SecondaryTouch || c.Input.Primary2DAxisTouch || c.Input.Thumbrest;
                    state.IndexTouch = c.Input.TriggerButton || c.Input.Trigger > 0.05f;
                    state.IsDominant = c.IsDominantHand;
                    return true;
                }
            }

            // 2. Unity XR input, in case Meta input is not running (for example a non-Meta OpenXR runtime).
            var device = XRInputDevices.GetDeviceAtXRNode(m_handedness == Handedness.Left ? XRNode.LeftHand : XRNode.RightHand);
            if (!device.isValid) return false;
            if (device.TryGetFeatureValue(XRCommonUsages.isTracked, out var tracked) && !tracked) return false;
            if (!device.TryGetFeatureValue(XRCommonUsages.devicePosition, out var position)) return false;
            if (!device.TryGetFeatureValue(XRCommonUsages.deviceRotation, out var rotation)) return false;
            state.Pose = new Pose(position, rotation);
            state.PointerPose = state.Pose;
            _ = device.TryGetFeatureValue(XRCommonUsages.grip, out state.Grip);
            _ = device.TryGetFeatureValue(XRCommonUsages.trigger, out state.Trigger);
            _ = device.TryGetFeatureValue(XRCommonUsages.gripButton, out state.GripButton);
            _ = device.TryGetFeatureValue(XRCommonUsages.triggerButton, out state.TriggerButton);
            _ = device.TryGetFeatureValue(XRCommonUsages.primaryTouch, out var primaryTouch);
            _ = device.TryGetFeatureValue(XRCommonUsages.secondaryTouch, out var secondaryTouch);
            _ = device.TryGetFeatureValue(XRCommonUsages.primary2DAxisTouch, out var stickTouch);
            state.ThumbTouch = primaryTouch || secondaryTouch || stickTouch;
            state.IndexTouch = state.TriggerButton || state.Trigger > 0.05f;
            state.IsDominant = m_handedness == Handedness.Right;
            return true;
        }

        /// <summary>The wrist rotation in controller space (before the OVR wrist fix-up).</summary>
        internal static Quaternion WristInControllerSpace(Handedness handedness)
        {
            // OVR hand joint axes: right hand distal +X, dorsal +Y, thumb side +Z; the left hand is mirrored.
            // Holding a controller: fingers point forward, the thumb points up, the back of the hand faces outwards.
            var basis = handedness == Handedness.Right
                ? Quaternion.LookRotation(Vector3.up, Vector3.right)    // X->forward, Y->right, Z->up
                : Quaternion.LookRotation(Vector3.down, Vector3.right); // X->back,    Y->right, Z->down
            return Quaternion.AngleAxis(WRIST_PITCH_DEGREES, Vector3.right) * basis;
        }

        internal static Vector3 WristOffset(Handedness handedness)
        {
            var offset = s_wristOffsetRight;
            if (handedness == Handedness.Left) offset.x = -offset.x;
            return offset;
        }

        /// <summary>Local joint rotations for a hand curled by the given amounts (0 = relaxed, 1 = closed).</summary>
        internal static void BuildJoints(HandSkeleton skeleton, Quaternion[] joints, float thumb, float index, float middle, float ring, float pinky)
        {
            for (var i = 0; i < joints.Length && i < skeleton.joints.Length; i++)
                joints[i] = skeleton.joints[i].pose.rotation;
            joints[(int)HandJointId.HandWristRoot] = FromOVRHandDataSource.WristFixupRotation;

            // Flexion is a rotation about the joint's local -Z on both hands (the palmar side is -Y right, +Y left).
            Curl(joints, HandJointId.HandThumb1, 5f + 20f * thumb);
            Curl(joints, HandJointId.HandThumb2, 5f + 30f * thumb);
            Curl(joints, HandJointId.HandThumb3, 5f + 35f * thumb);
            CurlFinger(joints, HandJointId.HandIndex1, index);
            CurlFinger(joints, HandJointId.HandMiddle1, middle);
            CurlFinger(joints, HandJointId.HandRing1, ring);
            CurlFinger(joints, HandJointId.HandPinky1, pinky);
        }

        private static void CurlFinger(Quaternion[] joints, HandJointId proximal, float amount)
        {
            Curl(joints, proximal, 10f + 65f * amount);
            Curl(joints, proximal + 1, 12f + 85f * amount);
            Curl(joints, proximal + 2, 8f + 55f * amount);
        }

        private static void Curl(Quaternion[] joints, HandJointId joint, float degrees)
        {
            joints[(int)joint] = joints[(int)joint] * Quaternion.AngleAxis(-degrees, Vector3.forward);
        }

        private static void BuildHand(HandDataAsset data, in ControllerState c, Handedness handedness)
        {
            var skeleton = data.Config?.HandSkeleton ?? HandSkeletonOVR.CreateSkeletonData(handedness);
            if (data.Config != null && data.Config.HandSkeleton == null) data.Config.HandSkeleton = skeleton;

            var gripCurl = Mathf.Clamp01(c.Grip);
            var indexCurl = Mathf.Max(Mathf.Clamp01(c.Trigger), c.IndexTouch ? 0.2f : 0f);
            var thumbCurl = Mathf.Max(c.ThumbTouch ? 0.5f : 0f, gripCurl * 0.5f, Mathf.Clamp01(c.Trigger) * 0.6f);
            BuildJoints(skeleton, data.Joints, thumbCurl, indexCurl, gripCurl, gripCurl, gripCurl);

            var wristRotation = c.Pose.rotation * WristInControllerSpace(handedness);
            var wristPosition = c.Pose.position + c.Pose.rotation * WristOffset(handedness);
            data.Root = new Pose(wristPosition, wristRotation * Quaternion.Inverse(FromOVRHandDataSource.WristFixupRotation));
            data.RootPoseOrigin = PoseOrigin.FilteredTrackedPose;
            data.HandScale = 1f;

            data.IsDataValid = true;
            data.IsConnected = true;
            data.IsTracked = true;
            data.IsHighConfidence = true;
            data.IsDominantHand = c.IsDominant;

            var pinch = c.TriggerButton || c.Trigger > 0.7f;
            var grab = c.GripButton || c.Grip > 0.7f;
            SetFinger(data, HandFinger.Thumb, pinch || grab, Mathf.Max(c.Trigger, c.Grip));
            SetFinger(data, HandFinger.Index, pinch, c.Trigger);
            SetFinger(data, HandFinger.Middle, grab, c.Grip);
            SetFinger(data, HandFinger.Ring, grab, c.Grip);
            SetFinger(data, HandFinger.Pinky, grab, c.Grip);

            data.PointerPose = c.PointerPose;
            data.PointerPoseOrigin = PoseOrigin.FilteredTrackedPose;
        }

        private static void SetFinger(HandDataAsset data, HandFinger finger, bool pinching, float strength)
        {
            data.IsFingerPinching[(int)finger] = pinching;
            data.FingerPinchStrength[(int)finger] = Mathf.Clamp01(strength);
            data.IsFingerHighConfidence[(int)finger] = true;
        }

        protected override void OnDisable()
        {
            s_synthesizing[(int)m_handedness] = false;
            base.OnDisable();
        }
    }
}
