// AI Director - stream / recording settings.
//
// Stored as JSON outside Assets so the stream key never ends up in git:
//   Editor:  <project>/UserSettings/AIDirectorStream.json   (UserSettings/ is git-ignored by Unity's template)
//   Player:  <persistentDataPath>/AIDirectorStream.json

using System;
using System.IO;
using UnityEngine;

namespace AICameraDirector
{
    public enum StreamTarget { Rtmp, File }

    [Serializable]
    public class StreamSettings
    {
        public StreamTarget target = StreamTarget.File;
        [Tooltip("e.g. rtmp://a.rtmp.youtube.com/live2 or rtmp://live.twitch.tv/app")]
        public string rtmpUrl = "rtmp://a.rtmp.youtube.com/live2";
        public string streamKey = "";
        public int width = 1280;
        public int height = 720;
        public int fps = 30;
        public int videoBitrateKbps = 4500;
        public int audioBitrateKbps = 160;
        public bool captureGameAudio = true;
        [Tooltip("x264 preset: ultrafast, superfast, veryfast, faster, fast, medium")]
        public string x264Preset = "veryfast";
        [Tooltip("Empty = auto-detect (StreamingAssets, <project>/Tools/ffmpeg, Homebrew, PATH)")]
        public string ffmpegPath = "";
        [Tooltip("Flip the image vertically before encoding (GPU readback is bottom-up on most platforms).")]
        public bool flipVertically = true;
        [Tooltip("Start streaming/recording automatically when Play starts.")]
        public bool autoStart = false;

        public string FullRtmpUrl
        {
            get
            {
                var url = (rtmpUrl ?? "").Trim().TrimEnd('/');
                var key = (streamKey ?? "").Trim();
                return string.IsNullOrEmpty(key) ? url : url + "/" + key;
            }
        }

        public static string FilePath =>
            Application.isEditor
                ? Path.GetFullPath(Path.Combine(Application.dataPath, "..", "UserSettings", "AIDirectorStream.json"))
                : Path.Combine(Application.persistentDataPath, "AIDirectorStream.json");

        public static StreamSettings Load()
        {
            try
            {
                if (File.Exists(FilePath)) return JsonUtility.FromJson<StreamSettings>(File.ReadAllText(FilePath)) ?? new StreamSettings();
            }
            catch (Exception e)
            {
                Debug.LogWarning("[AIDirector] could not read stream settings: " + e.Message);
            }
            return new StreamSettings();
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllText(FilePath, JsonUtility.ToJson(this, true));
            }
            catch (Exception e)
            {
                Debug.LogWarning("[AIDirector] could not save stream settings: " + e.Message);
            }
        }

        public static string MaskKey(string text, string key) =>
            string.IsNullOrEmpty(key) || string.IsNullOrEmpty(text) ? text : text.Replace(key, "****");
    }
}
