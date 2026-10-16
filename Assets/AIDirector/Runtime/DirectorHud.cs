// AI Director - desktop output and operator HUD.
//
// The Game view / desktop window shows the PROGRAM feed (what the audience sees) instead of the player's own view;
// the headset is unaffected. On top, a HUD for the operator: the four live previews with their AI scores, the
// signals the AI is reading, why it made the last cut, learning stats and the stream controls.
// The HUD is drawn on screen only - the stream is read from the program texture, so viewers never see it.
//
// Keys (click the Game view first): 1-4 take a shot, 0/A back to AI, H hide HUD, G program/player view,
// L learning on/off, R start/stop stream. Clicking a preview also takes that shot.

using UnityEngine;

namespace AICameraDirector
{
    public class DirectorHud : MonoBehaviour
    {
        private AIDirector m_director;
        private GUIStyle m_small, m_bold, m_big, m_box, m_button;
        private Texture2D m_white;

        private static readonly Color s_live = new(0.93f, 0.16f, 0.16f);
        private static readonly Color s_aiPick = new(1f, 0.75f, 0.1f);
        private static readonly Color s_panel = new(0, 0, 0, 0.62f);

        private void Awake() => m_director = GetComponent<AIDirector>();

        private void OnGUI()
        {
            if (m_director == null || m_director.Rig == null) return;
            if (Event.current.type == EventType.Layout) return;
            EnsureStyles();
            GUI.depth = -1000;

            var rig = m_director.Rig;
            if (m_director.ShowProgramOnScreen && rig.ProgramTexture != null)
            {
                GUI.color = Color.black;
                GUI.DrawTexture(new Rect(0, 0, Screen.width, Screen.height), m_white);
                GUI.color = Color.white;
                GUI.DrawTexture(new Rect(0, 0, Screen.width, Screen.height), rig.ProgramTexture, ScaleMode.ScaleToFit, false);
            }

            if (!m_director.ShowHud) return;
            var scale = Mathf.Clamp(Screen.height / 800f, 0.85f, 1.8f);
            DrawPreviews(scale);
            DrawStatus(scale);
        }

        private void DrawPreviews(float scale)
        {
            var d = m_director;
            var rig = d.Rig;
            var count = DirectorConst.ShotCount;
            var margin = 8 * scale;
            var width = Mathf.Min(260 * scale, (Screen.width - margin * (count + 1)) / count);
            var height = width * 9f / 16f;
            var y = Screen.height - height - 34 * scale - margin;
            var x0 = (Screen.width - (width * count + margin * (count - 1))) / 2f;

            for (var k = 0; k < count; k++)
            {
                var shot = rig.Shots[k];
                var id = (ShotId)k;
                var rect = new Rect(x0 + k * (width + margin), y, width, height);
                var live = id == d.Live;
                var aiPick = id == d.AiPick && d.Mode == DirectorMode.Override;

                Fill(new Rect(rect.x - 3, rect.y - 3, rect.width + 6, rect.height + 6 + 30 * scale), live ? s_live : aiPick ? s_aiPick : s_panel);
                if (shot.Preview != null) GUI.DrawTexture(rect, shot.Preview, ScaleMode.ScaleToFit, false);

                GUI.Label(new Rect(rect.x + 6, rect.y + 4, rect.width, 20 * scale), $"{k + 1}  {id.Name()}{(live ? "   LIVE" : "")}", m_bold);
                if (!shot.SubjectVisible) GUI.Label(new Rect(rect.x + 6, rect.yMax - 22 * scale, rect.width, 20 * scale), "player hidden", m_small);

                // Probability bar.
                var p = d.Probabilities[k];
                var bar = new Rect(rect.x, rect.yMax + 6 * scale, rect.width, 10 * scale);
                Fill(bar, new Color(1, 1, 1, 0.15f));
                Fill(new Rect(bar.x, bar.y, bar.width * p, bar.height), live ? s_live : new Color(0.4f, 0.8f, 1f));
                GUI.Label(new Rect(bar.x, bar.yMax, rect.width, 18 * scale), $"AI {p * 100:0}%  · framing {shot.Framing:0.00}", m_small);

                var e = Event.current;
                if (e.type == EventType.MouseDown && e.button == 0 && rect.Contains(e.mousePosition))
                {
                    d.OperatorSelect(id);
                    e.Use();
                }
            }
        }

        private void DrawStatus(float scale)
        {
            var d = m_director;
            var w = 340 * scale;
            var lineH = 18 * scale;
            var signalNames = DirectorConst.SignalNames();
            var h = (9 + signalNames.Length) * lineH + 92 * scale;
            var panel = new Rect(10, 10, w, h);
            Fill(panel, s_panel);

            var x = panel.x + 10; var y = panel.y + 8;
            var modeText = d.Mode == DirectorMode.Auto ? "AI DIRECTING" : "OPERATOR (AI learning)";
            GUI.color = d.Mode == DirectorMode.Auto ? new Color(0.5f, 1f, 0.6f) : s_aiPick;
            GUI.Label(new Rect(x, y, w, 26 * scale), modeText, m_big);
            GUI.color = Color.white;
            y += 28 * scale;

            Line(ref y, x, w, lineH, $"Live: {d.Live.Name()}  ({Time.unscaledTime - d.LiveSince:0.0}s)   cuts: {d.CutCount}");
            Line(ref y, x, w, lineH, $"Why: {d.LastReason}   confidence {d.Confidence * 100:0}%");
            if (d.Mode == DirectorMode.Override) Line(ref y, x, w, lineH, $"AI would show: {d.AiPick.Name()}");
            var agreement = float.IsNaN(d.Agreement) ? "-" : (d.Agreement * 100).ToString("0") + "%";
            Line(ref y, x, w, lineH, $"Learning: {(d.LearningEnabled ? "on" : "off")} · {d.Model.TrainedSamples} samples · agree {agreement}");
            Line(ref y, x, w, lineH, $"Game: {d.Adapter.GameName}");

            y += 4;
            for (var i = 0; i < signalNames.Length; i++)
            {
                var value = d.Frame.Signals[i];
                GUI.Label(new Rect(x, y, 90 * scale, lineH), signalNames[i], m_small);
                var bar = new Rect(x + 92 * scale, y + 4 * scale, w - 120 * scale, lineH - 8 * scale);
                Fill(bar, new Color(1, 1, 1, 0.12f));
                Fill(new Rect(bar.x, bar.y, bar.width * value, bar.height), new Color(0.55f, 0.85f, 1f));
                y += lineH;
            }

            // Stream controls.
            y += 6;
            var s = d.Streamer;
            GUI.color = s.IsRunning ? s_live : Color.white;
            var status = s.IsRunning
                ? $"{(s.Settings.target == StreamTarget.Rtmp ? "LIVE" : "REC")} {FormatTime(s.SecondsRunning)} · {s.FramesSent} frames{(s.Settings.captureGameAudio ? s.AudioConnected ? " · audio" : " · audio waiting" : "")}"
                : s.Status;
            GUI.Label(new Rect(x, y, w - 20, lineH * 2), status, m_small);
            GUI.color = Color.white;
            y += lineH * 1.6f;
            var label = s.IsRunning ? "Stop" : s.Settings.target == StreamTarget.Rtmp ? "Go live (R)" : "Record (R)";
            if (GUI.Button(new Rect(x, y, 120 * scale, 24 * scale), label, m_button)) d.ToggleStream();
            if (GUI.Button(new Rect(x + 128 * scale, y, 90 * scale, 24 * scale), "AI auto (0)", m_button)) d.ResumeAuto();
            if (GUI.Button(new Rect(x + 226 * scale, y, 90 * scale, 24 * scale), "Hide (H)", m_button)) d.ShowHud = false;
        }

        private void Line(ref float y, float x, float w, float h, string text)
        {
            GUI.Label(new Rect(x, y, w - 20, h), text, m_small);
            y += h;
        }

        private void Fill(Rect rect, Color color)
        {
            var previous = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(rect, m_white);
            GUI.color = previous;
        }

        private static string FormatTime(float seconds)
        {
            var t = (int)seconds;
            return $"{t / 3600:0}:{t / 60 % 60:00}:{t % 60:00}";
        }

        private void EnsureStyles()
        {
            m_white ??= Texture2D.whiteTexture;
            if (m_small != null) return;
            var scale = Mathf.Clamp(Screen.height / 800f, 0.85f, 1.8f);
            m_small = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(12 * scale), normal = { textColor = Color.white }, wordWrap = true };
            m_bold = new GUIStyle(m_small) { fontStyle = FontStyle.Bold, fontSize = Mathf.RoundToInt(13 * scale), wordWrap = false };
            m_big = new GUIStyle(m_bold) { fontSize = Mathf.RoundToInt(17 * scale) };
            m_box = new GUIStyle(GUI.skin.box);
            m_button = new GUIStyle(GUI.skin.button) { fontSize = Mathf.RoundToInt(12 * scale) };
        }
    }
}
