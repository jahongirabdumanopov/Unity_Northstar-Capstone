// AI Director - the only thing a game has to provide.
//
// To support a new game, subclass DirectorAdapter, override Fill() and (optionally) the other hooks, and give it a
// higher Priority than GenericXRAdapter. The bootstrap finds every DirectorAdapter subclass by reflection, asks each
// one whether it can attach to the current game, and uses the one with the highest priority. No scene edits needed.

using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace AICameraDirector
{
    public abstract class DirectorAdapter : MonoBehaviour
    {
        /// <summary>Higher wins when several adapters can attach. GenericXRAdapter is 0.</summary>
        public virtual int Priority => 0;

        public virtual string GameName => GetType().Name;

        /// <summary>
        /// Start the director inside standalone headset builds too (it then serves the feed to browsers over USB/Wi-Fi
        /// and renders only while someone watches). Off by default; PlayerPrefs "AIDirector.EnableOnDevice" = 1 also enables it.
        /// </summary>
        public virtual bool RunOnDevice => false;

        /// <summary>Called once before the adapter is added; return false if this game is not the one you support.</summary>
        public virtual bool CanAttach() => true;

        /// <summary>Fill the frame for this frame. Called once per frame from the director's LateUpdate.</summary>
        public abstract void Fill(DirectorFrame frame, float deltaTime);

        /// <summary>The player's own camera; spectator cameras copy its culling mask, clear flags and post-processing.</summary>
        public virtual Camera PlayerCamera => Camera.main;

        /// <summary>Layers that never block the view of the player (their own body, triggers, water, ...).</summary>
        public virtual int OcclusionMask => Physics.DefaultRaycastLayers & ~LayerMask.GetMask("Ignore Raycast", "UI");

        /// <summary>
        /// Some games simulate in one place and render somewhere else (NorthStar keeps the ship still for physics and
        /// moves it only for rendering). Map a pose from simulation space to render space. Identity by default.
        /// </summary>
        public virtual void ToRenderSpace(ref Vector3 position, ref Quaternion rotation) { }

        /// <summary>Let the game tune the four shots (distances, heights, FOV) before cameras are created.</summary>
        public virtual void ConfigureShots(ShotProfile[] profiles) { }

        /// <summary>Folder for decision/training logs. Null = the director picks its own.</summary>
        public virtual string PreferredLogDirectory => null;

        /// <summary>Called once the director exists (e.g. to switch off a game's own spectator camera).</summary>
        public virtual void OnDirectorStarted(AIDirector director) { }

        /// <summary>Called on every program change (e.g. to log it into the game's own telemetry).</summary>
        public virtual void OnCut(CutInfo cut) { }

        // ---------------------------------------------------------------- discovery

        public static Type FindBestAdapterType(out string log) => FindBestAdapterType(out log, out _);

        public static Type FindBestAdapterType(out string log, out bool runOnDevice)
        {
            var candidates = new List<(Type type, int priority)>();
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = assembly.GetTypes(); }
                catch (System.Reflection.ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                catch { continue; }

                foreach (var type in types)
                {
                    if (type.IsAbstract || !typeof(DirectorAdapter).IsAssignableFrom(type)) continue;
                    candidates.Add((type, 0));
                }
            }

            // Priority/CanAttach are instance members: probe on a temporary inactive object.
            var probe = new GameObject("[AIDirector adapter probe]") { hideFlags = HideFlags.HideAndDontSave };
            probe.SetActive(false);
            try
            {
                Type best = null;
                var bestPriority = int.MinValue;
                runOnDevice = false;
                var lines = new List<string>();
                foreach (var (type, _) in candidates)
                {
                    var adapter = (DirectorAdapter)probe.AddComponent(type);
                    var ok = false;
                    try { ok = adapter.CanAttach(); }
                    catch (Exception e) { Debug.LogWarning($"[AIDirector] {type.Name}.CanAttach threw: {e.Message}"); }
                    lines.Add($"{type.Name} (priority {adapter.Priority}){(ok ? "" : " - not this game")}");
                    if (ok && adapter.Priority > bestPriority)
                    {
                        best = type;
                        bestPriority = adapter.Priority;
                        runOnDevice = adapter.RunOnDevice;
                    }
                    DestroyImmediate(adapter);
                }
                log = string.Join(", ", lines);
                return best ?? typeof(GenericXRAdapter);
            }
            finally
            {
                DestroyImmediate(probe);
            }
        }
    }
}
