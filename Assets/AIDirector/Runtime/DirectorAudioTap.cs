// AI Director - forwards the final game audio mix (what the AudioListener hears) to the streamer.
// Added at runtime to whichever GameObject holds the active AudioListener.

using UnityEngine;

namespace AICameraDirector
{
    /// <summary>Sits on the AudioListener and forwards the final game mix to the streamer.</summary>
    public class DirectorAudioTap : MonoBehaviour
    {
        public DirectorStreamer Streamer;
        private void OnAudioFilterRead(float[] data, int channels) => Streamer?.PushAudio(data, channels);
    }

    /// <summary>
    /// Sits on the AudioListener while someone is listening on the viewer page and forwards the final game mix to the
    /// web server. It only reads the buffer; the game's own audio is unchanged.
    /// </summary>
    public class DirectorWebAudioTap : MonoBehaviour
    {
        public DirectorWebServer Server;
        private void OnAudioFilterRead(float[] data, int channels) => Server?.PushAudio(data, channels);
    }
}
