// AI Director - the director itself: watches the game, scores the five shots, decides when to cut.
//
// Every frame:  adapter fills a DirectorFrame -> ShotRig moves the five cameras and measures what each can see.
// Every tick (10 Hz):
//   1. model scores each shot from the signals + view quality, smoothed over ~0.4 s so one noisy frame cannot cut
//   2. pacing rules turn scores into cuts, like a human vision mixer:
//        - the player's own view (POV) is the home shot; the other cameras are cutaways that return to it
//        - never cut before the minimum shot length (shorter right after a big event)
//        - only cut when another shot is clearly better (hysteresis margin)
//        - shots that have not been used for a while get a small variety bonus; a shot held too long gets a penalty
//        - if the live camera loses sight of the player, or is stuck against the player's body, go back to POV
//        - in a confined space (diving bell) only POV and the close-up are used
//   3. smooth blend for small camera moves, hard cut otherwise
//
// The director dashboard (ai-multiview-director/, served by its bridge on the computer) watches all of this live
// through DirectorWebServer: the program feed, a preview of each of the five shots, and the AI's reasoning.
//
// The human operator can take over at any time (keys 1-4 or click a preview). While they do, the AI keeps
// predicting in the background ("shadow" pick) so agreement can be measured, and every operator choice is a
// training example for the model (online imitation learning). The operator hands control back with 0 / A,
// or automatically after a few seconds without input.

using System;
using System.IO;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

namespace AICameraDirector
{
    [DefaultExecutionOrder(1050)] // after gameplay and the player rig have moved this frame
    public class AIDirector : MonoBehaviour
    {
        public static AIDirector Instance { get; private set; }

        [Header("Pacing (seconds)")]
        [SerializeField] private float m_minShot = 4.5f;
        [Tooltip("A shot chosen only for variety holds at least this long, so it does not bounce straight back.")]
        [SerializeField] private float m_minShotAfterVariety = 6.0f;
        [SerializeField] private float m_minShotAfterAction = 2.5f;
        [SerializeField] private float m_maxShot = 12f;
        [SerializeField] private float m_switchMargin = 0.7f;
        [Tooltip("Seconds the live camera may lose the player before the director cuts away.")]
        [SerializeField] private float m_occlusionCut = 1.0f;
        [SerializeField] private float m_scoreSmoothing = 1.2f;
        [SerializeField] private float m_tickRate = 10f;
        [SerializeField] private float m_varietyBonus = 0.5f;
        [SerializeField] private float m_overstayPenalty = 0.2f;
        [SerializeField] private float m_returnPenalty = 0.8f;

        [Header("Home shot (the player's view)")]
        [Tooltip("The shot the director comes back to between cutaways: the player's own view.")]
        [SerializeField] private ShotId m_homeShot = ShotId.Pov;
        [Tooltip("Extra score for the home shot, so the other cameras are cutaways rather than the main feed.")]
        [SerializeField] private float m_homeBias = 0.6f;
        [Tooltip("The home shot can hold this long before the director looks for a cutaway.")]
        [SerializeField] private float m_maxHomeShot = 30f;
        [Tooltip("After the player teleports, the stream shows their view (POV) for at least this long.")]
        [SerializeField] private float m_teleportPovHold = 4f;

        [Header("Transitions")]
        [SerializeField] private bool m_allowBlends = true;
        [SerializeField] private float m_blendMaxAngle = 55f;

        [Header("Operator & learning")]
        [SerializeField] private bool m_learnFromOperator = true;
        [Tooltip("Seconds without operator input before the AI takes over again. 0 = operator keeps control until 0/A is pressed.")]
        [SerializeField] private float m_overrideHoldSeconds = 15f;
        [SerializeField] private float m_trainingSampleInterval = 0.5f;

        [Header("Output")]
        [SerializeField] private bool m_showProgramOnScreen = true;
        [SerializeField] private bool m_showHud = true;

        public DirectorAdapter Adapter { get; private set; }
        public ShotRig Rig { get; private set; }
        public DirectorStreamer Streamer { get; private set; }
        public DirectorWebServer WebServer { get; private set; }
        public DirectorAddressPopup AddressPopup { get; private set; }
        /// <summary>Running inside a standalone headset build: no ffmpeg, no desktop HUD, render only for viewers.</summary>
        public bool DeviceMode => Application.isMobilePlatform;
        public DirectorModel Model { get; private set; }
        public DirectorLog Log { get; private set; }
        public DirectorFrame Frame { get; } = new();

        public DirectorMode Mode { get; private set; } = DirectorMode.Auto;
        public ShotId Live { get; private set; } = ShotId.Pov;
        public ShotId AiPick { get; private set; } = ShotId.Pov;
        public float LiveSince { get; private set; }
        public string LastReason { get; private set; } = "start";
        public float Confidence { get; private set; }
        public float SessionTime => Time.unscaledTime - m_startTime;
        public bool LearningEnabled { get => m_learnFromOperator; set => m_learnFromOperator = value; }
        public bool ShowProgramOnScreen { get => m_showProgramOnScreen; set => m_showProgramOnScreen = value; }
        public bool ShowHud { get => m_showHud; set => m_showHud = value; }
        public int CutCount { get; private set; }
        public int AgreementSamples { get; private set; }
        public int AgreementHits { get; private set; }
        public float Agreement => AgreementSamples > 0 ? AgreementHits / (float)AgreementSamples : float.NaN;
        public string ModelPath { get; private set; }

        public readonly float[] Scores = new float[DirectorConst.ShotCount];
        public readonly float[] Smoothed = new float[DirectorConst.ShotCount];
        public readonly float[] Probabilities = new float[DirectorConst.ShotCount];
        public readonly float[] Quality = new float[DirectorConst.ShotCount * DirectorModel.QualityCount];

        public event Action<CutInfo> Cut;

        private float m_liveMinHold = 3f;
        private float m_lastTeleport = -999f;
        private float m_startTime, m_nextTick, m_lastOperatorInput, m_nextTrainingSample, m_nextModelSave, m_nextFlush;
        private bool m_modelDirty, m_hasScores, m_operatorJustCut, m_logOpened, m_autoStartStream;

        public string LogDirectory { get; private set; } = "";

        // ---------------------------------------------------------------- setup

        public void Initialise(DirectorAdapter adapter)
        {
            Instance = this;
            Adapter = adapter;
            m_startTime = Time.unscaledTime;

            var settings = StreamSettings.Load();
            Rig = gameObject.AddComponent<ShotRig>();
            var resolution = DeviceMode ? new Vector2Int(960, 540) : new Vector2Int(Mathf.Max(320, settings.width), Mathf.Max(180, settings.height));
            Rig.Initialise(adapter, resolution);
            if (DeviceMode)
            {
                // The headset's GPU is busy rendering the game: no preview monitors, and the program camera renders at a
                // capped rate and only while a viewer is connected.
                Rig.RenderPreviews = false; // switched on below only while the dashboard's multiview is open
                Rig.PreviewFps = 5;
                Rig.ProgramMaxFps = 24;
                m_showHud = false;
                m_showProgramOnScreen = false;
            }

            WebServer = gameObject.AddComponent<DirectorWebServer>();
            WebServer.Initialise(this);
            // On the headset, tell the player where viewers can watch.
            if (DeviceMode) AddressPopup = DirectorAddressPopup.Create(WebServer);

            Streamer = gameObject.AddComponent<DirectorStreamer>();
            Streamer.Settings = settings;
            m_autoStartStream = settings.autoStart;

            Model = new DirectorModel();
            ModelPath = DefaultModelPath();
            if (Model.Load(ModelPath, out var error))
                Debug.Log($"[AIDirector] loaded model ({Model.TrainedSamples} training samples, {Model.TrainedBy}) from {ModelPath}");
            else if (Model.Load(Path.Combine(Application.streamingAssetsPath, "AIDirector", "director_model.json"), out _))
                Debug.Log("[AIDirector] loaded shipped model from StreamingAssets");
            else
                Debug.Log($"[AIDirector] using the built-in cinematography prior ({error}). It will learn from operator cuts.");

            Live = AiPick = m_homeShot;
            Rig.SetLive(Live, TransitionKind.HardCut);
            LiveSince = Time.unscaledTime;
            adapter.OnDirectorStarted(this);
            Debug.Log($"[AIDirector] running with {adapter.GameName}");
        }

        /// <summary>
        /// Logs open on the first frame rather than at spawn, so a game adapter can place them next to the game's own
        /// telemetry even if that telemetry starts up after the director.
        /// </summary>
        private void EnsureLog()
        {
            if (m_logOpened) return;
            m_logOpened = true;
            string logDir = null;
            try { logDir = Adapter.PreferredLogDirectory; } catch (Exception e) { Debug.LogException(e); }
            if (string.IsNullOrEmpty(logDir))
            {
                var root = Application.isEditor
                    ? Path.GetFullPath(Path.Combine(Application.dataPath, "..", "AIDirectorSessions"))
                    : Path.Combine(Application.persistentDataPath, "AIDirectorSessions");
                logDir = Path.Combine(root, DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            }
            LogDirectory = logDir;
            try { Log = new DirectorLog(logDir); }
            catch (Exception e) { Debug.LogWarning("[AIDirector] logging disabled: " + e.Message); }
            Streamer.Initialise(Rig.ProgramTexture, logDir);
            Debug.Log("[AIDirector] logging to " + logDir);
            if (m_autoStartStream) Streamer.StartStream();
        }

        public static string DefaultModelPath() =>
            Application.isEditor
                ? Path.GetFullPath(Path.Combine(Application.dataPath, "..", "AIDirectorData", "director_model.json"))
                : Path.Combine(Application.persistentDataPath, "director_model.json");

        private void OnDestroy()
        {
            if (m_modelDirty) SaveModel();
            Log?.Dispose();
            if (Instance == this) Instance = null;
        }

        private void OnApplicationPause(bool paused)
        {
            if (paused) Log?.Flush();
        }

        // ---------------------------------------------------------------- public controls (keys, HUD, editor window)

        /// <summary>Operator takes the shot. The AI learns from it and resumes later.</summary>
        public void OperatorSelect(ShotId shot)
        {
            m_lastOperatorInput = Time.unscaledTime;
            var wasAuto = Mode == DirectorMode.Auto;
            Mode = DirectorMode.Override;
            if (shot != Live || wasAuto)
            {
                m_operatorJustCut = true;
                m_nextTrainingSample = 0; // sample right away
            }
            CutTo(shot, ChooseTransition(Live, shot, false), wasAuto && shot == Live ? "operator confirmed" : "operator", Probabilities[(int)shot]);
        }

        public void ResumeAuto(string why = "operator returned control")
        {
            if (Mode == DirectorMode.Auto) return;
            Mode = DirectorMode.Auto;
            LastReason = why;
            Debug.Log("[AIDirector] AUTO - " + why);
        }

        public void SaveModel()
        {
            try
            {
                Model.Save(ModelPath);
                m_modelDirty = false;
            }
            catch (Exception e) { Debug.LogWarning("[AIDirector] could not save model: " + e.Message); }
        }

        public void ResetModel()
        {
            Model.ResetToPrior();
            m_modelDirty = true;
            Debug.Log("[AIDirector] model reset to the cinematography prior");
        }

        public bool ReloadModel()
        {
            var ok = Model.Load(ModelPath, out var error);
            Debug.Log(ok ? "[AIDirector] model reloaded" : "[AIDirector] reload failed: " + error);
            return ok;
        }

        public void ToggleStream()
        {
            if (Streamer.IsRunning) Streamer.StopStream();
            else Streamer.StartStream();
        }

        // ---------------------------------------------------------------- frame loop

        private void LateUpdate()
        {
            if (Adapter == null || Rig == null) return;
            var dt = Mathf.Min(Time.unscaledDeltaTime, 0.1f);

            EnsureLog();
            HandleKeyboard();

            Frame.Reset();
            try { Adapter.Fill(Frame, dt); }
            catch (Exception e)
            {
                Frame.HasSubject = false;
                Debug.LogException(e);
            }

            if (DeviceMode)
            {
                // Render only what someone is watching: the program feed, and the five previews while the dashboard shows them.
                Rig.ProgramActive = WebServer.StreamClients > 0 || Streamer.IsRunning;
                Rig.RenderPreviews = WebServer.PreviewClients > 0;
            }
            Rig.Tick(Frame, dt);

            var now = Time.unscaledTime;
            if (Frame.Teleported) m_lastTeleport = now;
            if (now >= m_nextFlush)
            {
                m_nextFlush = now + 2f;
                Log?.Flush();
            }
            if (m_modelDirty && now >= m_nextModelSave)
            {
                m_nextModelSave = now + 30f;
                SaveModel();
            }

            if (!Frame.HasSubject || Frame.Loading) return; // hold the shot through menus and loading
            if (now < m_nextTick) return;
            var tickDt = m_nextTick <= 0 ? 1f / m_tickRate : Mathf.Min(0.5f, now - (m_nextTick - 1f / m_tickRate));
            m_nextTick = now + 1f / Mathf.Max(1f, m_tickRate);
            DecisionTick(tickDt);
        }

        private void DecisionTick(float dt)
        {
            var now = Time.unscaledTime;
            var signals = Frame.Signals;

            // 1. score -------------------------------------------------------------------------------
            for (var k = 0; k < DirectorConst.ShotCount; k++)
            {
                var shot = Rig.Shots[k];
                Quality[k * DirectorModel.QualityCount + 0] = shot.SubjectVisible ? 1 : 0;
                Quality[k * DirectorModel.QualityCount + 1] = shot.FocusVisible ? 1 : 0;
                Quality[k * DirectorModel.QualityCount + 2] = shot.Framing;
            }
            Model.Score(signals, Quality, Scores);
            for (var k = 0; k < Scores.Length; k++)
                Smoothed[k] = m_hasScores ? Smooth.Toward(Smoothed[k], Scores[k], m_scoreSmoothing, dt) : Scores[k];
            m_hasScores = true;
            DirectorModel.Softmax(Smoothed, Probabilities);

            // 2. the AI's choice (computed in both modes - in override mode it is the "shadow" pick) ----------
            var dwell = now - LiveSince;
            var pick = Decide(now, dwell, out var reason);
            // In operator mode the "shadow" pick is the model's own opinion (no pacing rules), so agreement measures the model.
            AiPick = Mode == DirectorMode.Override ? (ShotId)ArgMax(Probabilities) : pick.shot;

            if (Mode == DirectorMode.Override)
            {
                AgreementSamples++;
                if (AiPick == Live) AgreementHits++;
                LearnFromOperator(now);
                if (m_overrideHoldSeconds > 0 && now - m_lastOperatorInput > m_overrideHoldSeconds)
                    ResumeAuto("operator idle for " + m_overrideHoldSeconds.ToString("0") + "s");
            }
            else if (pick.cut)
            {
                CutTo(pick.shot, ChooseTransition(Live, pick.shot, reason == "occluded" || reason == "teleport" || Frame[Signal.Action] > 0.75f), reason, Probabilities[(int)pick.shot]);
            }

            Log?.Tick(SessionTime, Mode, Live, AiPick, now - LiveSince, Probabilities, signals, Quality);
        }

        private (ShotId shot, bool cut) Decide(float now, float dwell, out string reason)
        {
            var live = (int)Live;
            var liveShot = Rig.Shots[live];
            var home = (int)m_homeShot;

            // Inside a diving bell (or anything as small) the outside cameras film walls or empty water:
            // stay on the player's view, or the close-up when the hands are busy and it can see them.
            if (Frame.Confined)
            {
                var want = Frame[Signal.Interaction] > 0.5f && Usable((int)ShotId.CloseUp) ? ShotId.CloseUp : ShotId.Pov;
                reason = "confined space";
                var mustLeave = Live != ShotId.Pov && Live != ShotId.CloseUp;
                return (want, want != Live && (mustLeave || dwell >= m_liveMinHold));
            }

            // Teleport: cut to the player's view straight away (the jump hides the cut) and stay there for a moment,
            // so the audience moves with the player instead of watching them pop across a wide shot.
            if (now - m_lastTeleport < m_teleportPovHold)
            {
                reason = "teleport";
                return (ShotId.Pov, Live != ShotId.Pov);
            }

            // Occlusion recovery overrides pacing: the audience must always see the player.
            // The player's own view can never be blocked, so it is where a lost shot goes back to.
            if ((liveShot.OccludedSeconds > m_occlusionCut || liveShot.Blocked) && dwell > 1f)
            {
                var bestVisible = -1;
                if (home != live && Usable(home)) bestVisible = home;
                else
                {
                    for (var k = 0; k < DirectorConst.ShotCount; k++)
                    {
                        if (k == live || !Usable(k)) continue;
                        if (bestVisible < 0 || Smoothed[k] > Smoothed[bestVisible]) bestVisible = k;
                    }
                }
                if (bestVisible >= 0)
                {
                    reason = "occluded";
                    return ((ShotId)bestVisible, true);
                }
            }

            var best = live; var bestValue = float.NegativeInfinity; var liveValue = 0f;
            for (var k = 0; k < DirectorConst.ShotCount; k++)
            {
                var value = Smoothed[k];
                if (k == home) value += m_homeBias;
                if (k == live)
                {
                    var maxShot = k == home ? m_maxHomeShot : m_maxShot;
                    value -= m_overstayPenalty * Mathf.Max(0, dwell - maxShot);
                    liveValue = value;
                }
                else
                {
                    // A camera that is stuck in a wall or hugging the player is never a candidate.
                    if (!Usable(k)) continue;
                    var sinceUsed = now - Rig.Shots[k].LastLiveTime;
                    if (k != home)
                    {
                        // Variety: a cutaway unused for 20-50 s earns up to m_varietyBonus.
                        value += m_varietyBonus * Mathf.Clamp01((sinceUsed - 20f) / 30f);
                        // No ping-pong: going straight back to the cutaway we just left costs extra for ~15 s.
                        value -= m_returnPenalty * Mathf.Clamp01(1f - sinceUsed / 15f);
                    }
                }
                if (value > bestValue) { bestValue = value; best = k; }
            }

            // A big event may shorten the hold, but never below m_minShotAfterAction.
            var minShot = Frame[Signal.Action] > 0.75f ? Mathf.Min(m_minShotAfterAction, m_liveMinHold) : m_liveMinHold;
            var cut = best != live && dwell >= minShot && bestValue - liveValue > m_switchMargin;
            var heldTooLong = dwell > (live == home ? m_maxHomeShot : m_maxShot);
            reason = heldTooLong && cut ? "variety (held " + dwell.ToString("0") + "s)"
                : best == home && cut ? "back to the player's view"
                : Model.Explain((ShotId)best, Live, Frame.Signals, Quality);
            return ((ShotId)best, cut);
        }

        private bool Usable(int k)
        {
            var shot = Rig.Shots[k];
            return shot.HasPose && shot.SubjectVisible && !shot.Blocked;
        }

        private static int ArgMax(float[] values)
        {
            var best = 0;
            for (var i = 1; i < values.Length; i++) if (values[i] > values[best]) best = i;
            return best;
        }

        private void LearnFromOperator(float now)
        {
            if (now < m_nextTrainingSample) return;
            m_nextTrainingSample = now + m_trainingSampleInterval;
            // The moment of a cut is the strongest evidence of the operator's intent; holding a shot is weaker evidence.
            var weight = m_operatorJustCut ? 2f : 0.5f;
            m_operatorJustCut = false;
            Log?.Training(SessionTime, Live, weight, Frame.Signals, Quality);
            if (!m_learnFromOperator) return;
            Model.Train(Frame.Signals, Quality, Live, weight);
            m_modelDirty = true;
        }

        private TransitionKind ChooseTransition(ShotId from, ShotId to, bool urgent)
        {
            if (!m_allowBlends || urgent || from == to) return TransitionKind.HardCut;
            var a = Rig[from]; var b = Rig[to];
            if (!a.HasPose || !b.HasPose) return TransitionKind.HardCut;
            var angle = Quaternion.Angle(a.Rotation, b.Rotation);
            var distance = Vector3.Distance(a.Position, b.Position);
            // A blend only reads as a camera move when the two cameras are close; otherwise it flies through walls.
            return angle < m_blendMaxAngle && distance < Mathf.Max(3f, Frame.AnchorSize * 0.35f) ? TransitionKind.SmoothBlend : TransitionKind.HardCut;
        }

        private void CutTo(ShotId shot, TransitionKind transition, string reason, float confidence)
        {
            var from = Live;
            LastReason = reason;
            Confidence = confidence;
            if (shot == Live) return;

            Rig.SetLive(shot, transition);
            Live = shot;
            LiveSince = Time.unscaledTime;
            m_liveMinHold = reason.StartsWith("variety") ? m_minShotAfterVariety : m_minShot;
            // An emergency cut (lost sight of the player) must still be watchable: hold it at least a normal shot length.
            if (reason == "occluded") m_liveMinHold = Mathf.Max(m_liveMinHold, m_minShot);
            CutCount++;

            var info = new CutInfo
            {
                Time = SessionTime, From = from, To = shot, Transition = transition, Mode = Mode, Reason = reason, Confidence = confidence,
            };
            Log?.Decision(info, Probabilities, Frame.Signals);
            try { Adapter.OnCut(info); } catch (Exception e) { Debug.LogException(e); }
            Cut?.Invoke(info);
        }

        // ---------------------------------------------------------------- keyboard (Game view must have focus)

        private int m_handledFrame = -1;
        private readonly System.Collections.Generic.HashSet<KeyCode> m_handled = new();

        private void HandleKeyboard()
        {
#if ENABLE_INPUT_SYSTEM
            var keyboard = Keyboard.current;
            if (keyboard == null) return;
            if (keyboard.digit1Key.wasPressedThisFrame) HandleKey(KeyCode.Alpha1);
            if (keyboard.digit2Key.wasPressedThisFrame) HandleKey(KeyCode.Alpha2);
            if (keyboard.digit3Key.wasPressedThisFrame) HandleKey(KeyCode.Alpha3);
            if (keyboard.digit4Key.wasPressedThisFrame) HandleKey(KeyCode.Alpha4);
            if (keyboard.digit5Key.wasPressedThisFrame) HandleKey(KeyCode.Alpha5);
            if (keyboard.digit0Key.wasPressedThisFrame) HandleKey(KeyCode.Alpha0);
            if (keyboard.aKey.wasPressedThisFrame) HandleKey(KeyCode.A);
            if (keyboard.hKey.wasPressedThisFrame) HandleKey(KeyCode.H);
            if (keyboard.lKey.wasPressedThisFrame) HandleKey(KeyCode.L);
            if (keyboard.rKey.wasPressedThisFrame) HandleKey(KeyCode.R);
            if (keyboard.gKey.wasPressedThisFrame) HandleKey(KeyCode.G);
#endif
        }

        // IMGUI sees Game-view key presses whatever the input settings are - fallback path.
        private void OnGUI()
        {
            var e = Event.current;
            if (e.type == EventType.KeyDown && e.keyCode != KeyCode.None) HandleKey(e.keyCode);
        }

        private void HandleKey(KeyCode key)
        {
            if (m_handledFrame != Time.frameCount) { m_handledFrame = Time.frameCount; m_handled.Clear(); }
            if (!m_handled.Add(key)) return;

            switch (key)
            {
                case KeyCode.Alpha1: case KeyCode.Keypad1: OperatorSelect(ShotId.Wide); break;
                case KeyCode.Alpha2: case KeyCode.Keypad2: OperatorSelect(ShotId.OverShoulder); break;
                case KeyCode.Alpha3: case KeyCode.Keypad3: OperatorSelect(ShotId.CloseUp); break;
                case KeyCode.Alpha4: case KeyCode.Keypad4: OperatorSelect(ShotId.Cinematic); break;
                case KeyCode.Alpha5: case KeyCode.Keypad5: OperatorSelect(ShotId.Pov); break;
                case KeyCode.Alpha0: case KeyCode.Keypad0: case KeyCode.A: ResumeAuto(); break;
                case KeyCode.H: m_showHud = !m_showHud; break;
                case KeyCode.G: m_showProgramOnScreen = !m_showProgramOnScreen; break;
                case KeyCode.L:
                    m_learnFromOperator = !m_learnFromOperator;
                    Debug.Log("[AIDirector] learning from operator: " + (m_learnFromOperator ? "on" : "off"));
                    break;
                case KeyCode.R: ToggleStream(); break;
            }
        }
    }
}
