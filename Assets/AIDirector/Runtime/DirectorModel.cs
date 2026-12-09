// AI Director - the "brain": a small, explainable learned model.
//
// For every shot k it computes a score
//
//     score_k = W[k] · [1, signals...]  +  v · [subject_visible_k, focus_visible_k, framing_k]
//
// and turns the five scores into probabilities with a softmax (multinomial logistic regression).
//   * W (shot x signal) says which shot suits which situation ("hands busy -> close-up").
//   * v (shared) says how much the camera's own view quality matters (can it see the player?).
//
// Hybrid: the parameters start from a hand-written PRIOR (cinematography rules), so the director works on day one.
// Every time a human operator picks a shot, that choice is a training example: one step of gradient descent on the
// cross-entropy loss pulls the model toward the operator's taste, with L2 regularisation toward the prior so a few
// odd examples cannot wreck it. The same model can be trained offline from the logged training.csv with
// Training~/train_director.py, which writes the identical JSON format.

using System;
using System.IO;
using UnityEngine;

namespace AICameraDirector
{
    [Serializable]
    public class DirectorModelData
    {
        public int version = DirectorModel.Version;
        public string[] shots;
        public string[] signals;
        public string[] quality;
        /// <summary>Row-major [shot][1 + signal].</summary>
        public float[] W;
        public float[] v;
        public int trainedSamples;
        public string trainedBy = "prior";
        public string updatedUtc = "";
    }

    public class DirectorModel
    {
        /// <summary>
        /// Bumped when the prior changes meaning. v2: the player's view (POV) is the main shot, Wide is a rare cutaway.
        /// Models saved by an older version learned the old habits and are not loaded; the new prior is used instead.
        /// </summary>
        public const int Version = 2;
        public const int QualityCount = 3;
        public static readonly string[] QualityNames = { "subject_visible", "focus_visible", "framing" };

        public static int SignalCount => DirectorConst.SignalCount;
        public static int RowLength => 1 + SignalCount;

        public readonly float[] W = new float[DirectorConst.ShotCount * RowLength];
        public readonly float[] V = new float[QualityCount];
        public int TrainedSamples;
        public string TrainedBy = "prior";

        private readonly float[] m_priorW = new float[DirectorConst.ShotCount * RowLength];
        private readonly float[] m_priorV = new float[QualityCount];

        public float LearningRate = 0.05f;
        public float PriorRegularisation = 0.02f;

        public DirectorModel()
        {
            WritePrior(m_priorW, m_priorV);
            ResetToPrior();
        }

        public void ResetToPrior()
        {
            Array.Copy(m_priorW, W, W.Length);
            Array.Copy(m_priorV, V, V.Length);
            TrainedSamples = 0;
            TrainedBy = "prior";
        }

        public float Weight(ShotId shot, int column) => W[(int)shot * RowLength + column];

        // ---------------------------------------------------------------- the prior (cinematography rules)

        private static void WritePrior(float[] w, float[] v)
        {
            void Set(ShotId shot, float bias, float interaction, float dialogue, float steering, float aiming,
                     float action, float locomotion, float scenic, float intensity)
            {
                var row = (int)shot * RowLength;
                w[row + 0] = bias;
                w[row + 1 + (int)Signal.Interaction] = interaction;
                w[row + 1 + (int)Signal.Dialogue] = dialogue;
                w[row + 1 + (int)Signal.Steering] = steering;
                w[row + 1 + (int)Signal.Aiming] = aiming;
                w[row + 1 + (int)Signal.Action] = action;
                w[row + 1 + (int)Signal.Locomotion] = locomotion;
                w[row + 1 + (int)Signal.Scenic] = scenic;
                w[row + 1 + (int)Signal.Intensity] = intensity;
            }

            // The player's view carries the stream; the other shots are cutaways for moments that suit them:
            // over-shoulder for conversations, close-up for detailed hand work, wide/cinematic now and then for scenery.
            // Events no longer throw the stream to the wide shot (that was most of the "random" ship views).
            //                 bias  interact dialogue steer  aim   action  locomo scenic intensity
            Set(ShotId.Wide,        -0.4f, -0.8f,  -0.4f,  0.4f, -0.6f,  1.0f, -0.2f,  0.7f,  1.0f);
            Set(ShotId.OverShoulder, 0.0f,  0.4f,   1.8f,  0.5f,  1.2f,  0.3f,  0.2f, -0.3f,  0.1f);
            Set(ShotId.CloseUp,     -0.6f,  2.4f,  -0.4f, -0.2f,  0.2f, -0.2f, -1.0f, -0.8f, -0.4f);
            Set(ShotId.Cinematic,   -0.3f, -0.5f,   0.2f,  0.2f, -0.6f,  0.2f, -0.4f,  1.0f,  0.3f);
            Set(ShotId.Pov,          0.9f,  1.2f,   0.4f,  1.6f,  2.2f,  0.6f,  1.6f,  0.2f,  0.8f);

            v[0] = 2.0f; // can see the player
            v[1] = 0.6f; // can see the hands / object
            v[2] = 1.0f; // player well framed
        }

        // ---------------------------------------------------------------- inference

        /// <summary>Raw (pre-softmax) scores. quality is [shot][QualityCount] flattened.</summary>
        public void Score(float[] signals, float[] quality, float[] scores)
        {
            for (var k = 0; k < DirectorConst.ShotCount; k++)
            {
                var row = k * RowLength;
                var s = W[row];
                for (var j = 0; j < SignalCount; j++) s += W[row + 1 + j] * signals[j];
                for (var q = 0; q < QualityCount; q++) s += V[q] * quality[k * QualityCount + q];
                scores[k] = s;
            }
        }

        public static void Softmax(float[] scores, float[] probabilities, float temperature = 1f)
        {
            var max = float.NegativeInfinity;
            foreach (var s in scores) max = Mathf.Max(max, s);
            var sum = 0f;
            for (var k = 0; k < scores.Length; k++)
            {
                probabilities[k] = Mathf.Exp((scores[k] - max) / Mathf.Max(0.05f, temperature));
                sum += probabilities[k];
            }
            for (var k = 0; k < scores.Length; k++) probabilities[k] /= sum;
        }

        private static readonly string[] s_qualityReasons = { "clear view of the player", "hands in view", "better framing" };

        /// <summary>
        /// Why <paramref name="shot"/> beats <paramref name="against"/>: the input whose contribution differs most in its
        /// favour (score_shot - score_against, term by term). Used for the HUD and the decision log.
        /// </summary>
        public string Explain(ShotId shot, ShotId against, float[] signals, float[] quality)
        {
            int a = (int)shot, b = (int)against;
            int rowA = a * RowLength, rowB = b * RowLength;
            var names = DirectorConst.SignalNames();
            var best = "default preference"; var bestValue = W[rowA] - W[rowB];
            for (var j = 0; j < SignalCount; j++)
            {
                var c = (W[rowA + 1 + j] - W[rowB + 1 + j]) * signals[j];
                if (c > bestValue) { bestValue = c; best = names[j]; }
            }
            for (var q = 0; q < QualityCount; q++)
            {
                var c = V[q] * (quality[a * QualityCount + q] - quality[b * QualityCount + q]);
                if (c > bestValue) { bestValue = c; best = s_qualityReasons[q]; }
            }
            return best;
        }

        // ---------------------------------------------------------------- learning

        private readonly float[] m_scores = new float[DirectorConst.ShotCount];
        private readonly float[] m_probs = new float[DirectorConst.ShotCount];

        /// <summary>One SGD step on the cross-entropy loss for "the operator picked <paramref name="label"/>". Returns the loss.</summary>
        public float Train(float[] signals, float[] quality, ShotId label, float weight = 1f)
        {
            Score(signals, quality, m_scores);
            Softmax(m_scores, m_probs);
            var y = (int)label;
            var loss = -Mathf.Log(Mathf.Max(1e-6f, m_probs[y]));
            var lr = LearningRate * weight;

            for (var k = 0; k < DirectorConst.ShotCount; k++)
            {
                var error = m_probs[k] - (k == y ? 1f : 0f); // d loss / d score_k
                var row = k * RowLength;
                W[row] -= lr * (error + PriorRegularisation * (W[row] - m_priorW[row]));
                for (var j = 0; j < SignalCount; j++)
                {
                    var i = row + 1 + j;
                    W[i] -= lr * (error * signals[j] + PriorRegularisation * (W[i] - m_priorW[i]));
                }
                for (var q = 0; q < QualityCount; q++)
                {
                    V[q] -= lr * (error * quality[k * QualityCount + q]) / DirectorConst.ShotCount;
                }
            }
            for (var q = 0; q < QualityCount; q++) V[q] -= lr * PriorRegularisation * (V[q] - m_priorV[q]);

            TrainedSamples++;
            TrainedBy = "online";
            return loss;
        }

        // ---------------------------------------------------------------- persistence

        public DirectorModelData ToData() => new()
        {
            shots = DirectorConst.ShotKeys,
            signals = DirectorConst.SignalNames(),
            quality = QualityNames,
            W = (float[])W.Clone(),
            v = (float[])V.Clone(),
            trainedSamples = TrainedSamples,
            trainedBy = TrainedBy,
            updatedUtc = DateTime.UtcNow.ToString("o"),
        };

        public bool FromData(DirectorModelData data, out string error)
        {
            error = null;
            if (data == null) { error = "empty"; return false; }
            if (data.version < Version)
            {
                error = $"model file is version {data.version}, this build uses version {Version} (new prior)";
                return false;
            }
            if (data.W == null || data.W.Length != W.Length || data.v == null || data.v.Length != V.Length)
            {
                error = $"shape mismatch (W {data.W?.Length}, v {data.v?.Length}; expected {W.Length}, {V.Length})";
                return false;
            }
            Array.Copy(data.W, W, W.Length);
            Array.Copy(data.v, V, V.Length);
            TrainedSamples = data.trainedSamples;
            TrainedBy = string.IsNullOrEmpty(data.trainedBy) ? "file" : data.trainedBy;
            return true;
        }

        public void Save(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonUtility.ToJson(ToData(), true));
        }

        public bool Load(string path, out string error)
        {
            error = null;
            if (!File.Exists(path)) { error = "not found"; return false; }
            try { return FromData(JsonUtility.FromJson<DirectorModelData>(File.ReadAllText(path)), out error); }
            catch (Exception e) { error = e.Message; return false; }
        }
    }
}
