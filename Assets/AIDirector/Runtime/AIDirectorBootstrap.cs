// AI Director - plug-and-play start-up.
//
// Copy the AIDirector folder into any Unity VR project and press Play: this spawns a persistent "[AIDirector]"
// object, picks the best adapter for the game (a game-specific one if the project has it, otherwise
// GenericXRAdapter) and starts directing. Nothing has to be added to any scene.
//
// Switch it off with Window > AI Director > Enabled, or set PlayerPrefs "AIDirector.Enabled" to 0.
// On standalone headset builds (Android) it only starts if the game's adapter opts in (RunOnDevice) or PlayerPrefs
// "AIDirector.EnableOnDevice" is 1. It then runs in a light mode: one camera, rendered only while a browser watches.

using UnityEngine;

namespace AICameraDirector
{
    public static class AIDirectorBootstrap
    {
        public const string EnabledKey = "AIDirector.Enabled";
        public const string EnableOnDeviceKey = "AIDirector.EnableOnDevice";

        public static GameObject Root { get; private set; }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Init()
        {
            if (Root != null) return;
            if (PlayerPrefs.GetInt(EnabledKey, 1) == 0)
            {
                Debug.Log("[AIDirector] disabled (Window > AI Director > Enabled)");
                return;
            }
            if (Object.FindAnyObjectByType<AIDirector>() != null) return; // hand-placed in a scene

            var adapterType = DirectorAdapter.FindBestAdapterType(out var candidates, out var runOnDevice);
            if (Application.isMobilePlatform && !runOnDevice && PlayerPrefs.GetInt(EnableOnDeviceKey, 0) == 0) return;
            Spawn(adapterType, candidates);
        }

        public static AIDirector Spawn()
        {
            var adapterType = DirectorAdapter.FindBestAdapterType(out var candidates);
            return Spawn(adapterType, candidates);
        }

        private static AIDirector Spawn(System.Type adapterType, string candidates)
        {

            Root = new GameObject("[AIDirector]");
            Object.DontDestroyOnLoad(Root);
            var adapter = (DirectorAdapter)Root.AddComponent(adapterType);
            var director = Root.AddComponent<AIDirector>();
            if (!Application.isMobilePlatform) Root.AddComponent<DirectorHud>();
            Debug.Log($"[AIDirector] adapters found: {candidates}. Using {adapterType.Name}.");
            director.Initialise(adapter);
            return director;
        }
    }
}
