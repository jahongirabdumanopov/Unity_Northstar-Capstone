// AI Director - session logs (CSV, invariant culture) for evaluation and offline training.
//
//   decisions.csv  one row per cut: who decided (AI / operator), why, how confident, the inputs at that moment
//   ticks.csv      every decision tick: live shot, the AI's own pick, probabilities, signals, view quality
//   training.csv   operator demonstrations (label = the shot the human chose) - input to Training~/train_director.py

using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace AICameraDirector
{
    public sealed class DirectorLog : IDisposable
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private readonly StreamWriter m_decisions, m_ticks, m_training;
        private readonly StringBuilder m_sb = new();
        public string Directory { get; }
        public long TrainingRows { get; private set; }

        public DirectorLog(string directory)
        {
            Directory = directory;
            System.IO.Directory.CreateDirectory(directory);
            var signals = string.Join(",", Prefixed("s_", DirectorConst.SignalNames()));
            var quality = QualityHeader();

            m_decisions = Open("decisions.csv", "t,mode,from,to,transition,reason,confidence,p_wide,p_over_shoulder,p_close_up,p_cinematic," + signals);
            m_ticks = Open("ticks.csv", "t,mode,live,ai_pick,dwell,p_wide,p_over_shoulder,p_close_up,p_cinematic," + signals + "," + quality);
            m_training = Open("training.csv", "t,label,weight," + signals + "," + quality);
        }

        private StreamWriter Open(string name, string header)
        {
            var writer = new StreamWriter(Path.Combine(Directory, name), false, new UTF8Encoding(false), 1 << 14);
            writer.WriteLine(header);
            return writer;
        }

        private static string[] Prefixed(string prefix, string[] names)
        {
            var result = new string[names.Length];
            for (var i = 0; i < names.Length; i++) result[i] = prefix + names[i];
            return result;
        }

        private static string QualityHeader()
        {
            var sb = new StringBuilder();
            for (var k = 0; k < DirectorConst.ShotCount; k++)
            for (var q = 0; q < DirectorModel.QualityCount; q++)
            {
                if (sb.Length > 0) sb.Append(',');
                sb.Append("q_").Append(DirectorConst.ShotKeys[k]).Append('_').Append(DirectorModel.QualityNames[q]);
            }
            return sb.ToString();
        }

        private static string F(float v) => float.IsNaN(v) || float.IsInfinity(v) ? "" : v.ToString("0.####", Inv);

        private void Append(float[] values)
        {
            foreach (var v in values) m_sb.Append(',').Append(F(v));
        }

        public void Decision(CutInfo cut, float[] probabilities, float[] signals)
        {
            m_sb.Clear();
            m_sb.Append(F(cut.Time)).Append(',').Append(cut.Mode).Append(',').Append(cut.From.Key()).Append(',').Append(cut.To.Key())
                .Append(',').Append(cut.Transition).Append(',').Append(Csv(cut.Reason)).Append(',').Append(F(cut.Confidence));
            Append(probabilities);
            Append(signals);
            m_decisions.WriteLine(m_sb.ToString());
        }

        public void Tick(float t, DirectorMode mode, ShotId live, ShotId aiPick, float dwell, float[] probabilities, float[] signals, float[] quality)
        {
            m_sb.Clear();
            m_sb.Append(F(t)).Append(',').Append(mode).Append(',').Append(live.Key()).Append(',').Append(aiPick.Key()).Append(',').Append(F(dwell));
            Append(probabilities);
            Append(signals);
            Append(quality);
            m_ticks.WriteLine(m_sb.ToString());
        }

        public void Training(float t, ShotId label, float weight, float[] signals, float[] quality)
        {
            m_sb.Clear();
            m_sb.Append(F(t)).Append(',').Append(label.Key()).Append(',').Append(F(weight));
            Append(signals);
            Append(quality);
            m_training.WriteLine(m_sb.ToString());
            TrainingRows++;
        }

        private static string Csv(string value) =>
            string.IsNullOrEmpty(value) ? "" : value.IndexOfAny(new[] { ',', '"', '\n' }) < 0 ? value : "\"" + value.Replace("\"", "\"\"") + "\"";

        public void Flush()
        {
            m_decisions.Flush();
            m_ticks.Flush();
            m_training.Flush();
        }

        public void Dispose()
        {
            m_decisions.Dispose();
            m_ticks.Dispose();
            m_training.Dispose();
        }
    }
}
