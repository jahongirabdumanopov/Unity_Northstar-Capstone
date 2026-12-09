// AI Director - shared types.
//
// The director is game-agnostic. A game talks to it only through a DirectorAdapter, which fills one DirectorFrame
// per frame: where the player is, where their hands are busy, what the "vehicle"/play area is, and a fixed set of
// semantic signals (0..1) describing what is happening right now. Everything else (camera placement, scoring,
// learning, cutting, streaming) is shared by every game.

using System;
using UnityEngine;

namespace AICameraDirector
{
    /// <summary>The five spectator shots the director cuts between.</summary>
    public enum ShotId
    {
        Wide = 0,          // establishing shot of the whole play area / vehicle
        OverShoulder = 1,  // behind the player, looking where they look (or at whoever they talk to)
        CloseUp = 2,       // in front of the player, framing the hands and the object being used
        Cinematic = 3,     // slow orbit / crane move around the player
        Pov = 4,           // first person: the player's own eyes, steadied for a 16:9 stream
    }

    /// <summary>
    /// What is happening, as seen by the adapter. Fixed set so the learned model has a fixed size for every game.
    /// Each value is 0..1; adapters only fill the ones they can observe.
    /// </summary>
    public enum Signal
    {
        Interaction = 0, // hands are holding / operating something
        Dialogue = 1,    // a character is talking to the player
        Steering = 2,    // the player is driving the vehicle
        Aiming = 3,      // the player is aiming / about to shoot or throw
        Action = 4,      // a short spike: something just happened (shot fired, impact, teleport, big event)
        Locomotion = 5,  // the player is moving around
        Scenic = 6,      // nothing much is happening - a good moment to show the world
        Intensity = 7,   // the world is intense (storm, fast motion, danger)
    }

    public enum TransitionKind { HardCut, SmoothBlend }

    public enum DirectorMode
    {
        Auto,     // the AI chooses every shot
        Override, // a human operator chose the shot; the AI watches and learns from it
    }

    public static class DirectorConst
    {
        public const int ShotCount = 5;
        public static readonly int SignalCount = Enum.GetValues(typeof(Signal)).Length;

        public static readonly string[] ShotNames = { "Wide", "Over-Shoulder", "Close-Up", "Cinematic", "POV" };
        public static readonly string[] ShotKeys = { "wide", "over_shoulder", "close_up", "cinematic", "pov" };

        public static string Name(this ShotId shot) => ShotNames[(int)shot];
        public static string Key(this ShotId shot) => ShotKeys[(int)shot];

        public static string[] SignalNames()
        {
            var names = Enum.GetNames(typeof(Signal));
            for (var i = 0; i < names.Length; i++) names[i] = names[i].ToLowerInvariant();
            return names;
        }
    }

    /// <summary>One frame of game state, filled by the adapter.</summary>
    public class DirectorFrame
    {
        /// <summary>False while the game has no player to film (menus, loading). The director holds its shot.</summary>
        public bool HasSubject;
        /// <summary>True while the game is loading a level; the director freezes.</summary>
        public bool Loading;

        public Vector3 HeadPosition;
        public Quaternion HeadRotation = Quaternion.identity;

        /// <summary>Where the hands are doing something (held object, midpoint of hands).</summary>
        public Vector3 Focus;
        public bool HasFocus;

        /// <summary>Something worth looking at besides the player: the character talking, the aim target, ...</summary>
        public Vector3 PointOfInterest;
        public bool HasPointOfInterest;

        /// <summary>Centre of the play area or vehicle (boat, car, room). Defaults to the head.</summary>
        public Vector3 AnchorPosition;
        /// <summary>Heading of the play area / vehicle (yaw only is used).</summary>
        public Quaternion AnchorRotation = Quaternion.identity;
        /// <summary>Rough size of the play area / vehicle in metres. Wide and cinematic shots scale with it.</summary>
        public float AnchorSize = 4f;

        /// <summary>
        /// The player is shut inside something small (a diving bell, a cockpit): outside cameras only see its walls or
        /// empty water, so the director stays on the player's own view (POV) and the close-up.
        /// </summary>
        public bool Confined;

        /// <summary>The player teleported this frame. The director shows the player's view (POV) through the jump.</summary>
        public bool Teleported;

        public readonly float[] Signals = new float[DirectorConst.SignalCount];

        public float this[Signal s]
        {
            get => Signals[(int)s];
            set => Signals[(int)s] = Mathf.Clamp01(value);
        }

        public void Reset()
        {
            HasSubject = false;
            Loading = false;
            HasFocus = false;
            HasPointOfInterest = false;
            AnchorSize = 4f;
            Confined = false;
            Teleported = false;
            Array.Clear(Signals, 0, Signals.Length);
        }

        public Quaternion HeadYaw => YawOnly(HeadRotation);
        public Quaternion AnchorYaw => YawOnly(AnchorRotation);

        public static Quaternion YawOnly(Quaternion rotation)
        {
            var forward = rotation * Vector3.forward;
            forward.y = 0;
            if (forward.sqrMagnitude < 1e-6f)
            {
                forward = rotation * Vector3.up; // looking straight up or down
                forward.y = 0;
            }
            return forward.sqrMagnitude < 1e-6f ? Quaternion.identity : Quaternion.LookRotation(forward.normalized, Vector3.up);
        }
    }

    /// <summary>Raised on every program change.</summary>
    public struct CutInfo
    {
        public float Time;
        public ShotId From, To;
        public TransitionKind Transition;
        public DirectorMode Mode;
        public string Reason;
        public float Confidence;
    }

    /// <summary>Small helper for signals that should jump up instantly and fade out (events).</summary>
    [Serializable]
    public class DecayingPulse
    {
        public float HalfLife = 1.5f;
        public float Value;

        public DecayingPulse(float halfLife) { HalfLife = halfLife; }

        public void Fire(float strength = 1f) => Value = Mathf.Max(Value, Mathf.Clamp01(strength));

        public float Update(float dt)
        {
            if (HalfLife > 0) Value *= Mathf.Pow(0.5f, dt / HalfLife);
            if (Value < 0.001f) Value = 0;
            return Value;
        }
    }

    /// <summary>Exponential smoothing toward a target, framerate independent.</summary>
    public static class Smooth
    {
        public static float Toward(float current, float target, float rate, float dt) =>
            rate <= 0 ? target : Mathf.Lerp(current, target, 1f - Mathf.Exp(-rate * dt));
    }
}
