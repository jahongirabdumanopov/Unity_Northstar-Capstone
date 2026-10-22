// AI Director <-> NorthStar: the player's head, for spectators only.
//
// NorthStar's player model (SK_PlayerCharacter) contains a full head (skin, hair, eyes, lashes) but the game switches
// it off, because the player's own camera sits inside it. The spectator cameras therefore film a headless body.
//
// This adds a second copy of the head meshes on a layer only the spectator cameras draw (ShotRig.SpectatorLayer). The
// copies share the model's own meshes and bones, so they follow the tracked head exactly. Nothing in the game changes:
// the original (disabled) head objects are only read, and the layer is removed from every non-director camera, so the
// player's view is identical to the original game.

using System.Collections.Generic;
using AICameraDirector;
using UnityEngine;
using UnityEngine.Rendering;

namespace NorthStar
{
    internal sealed class NorthStarSpectatorHead
    {
        // Mesh name -> look. "Head" keeps the model's own skin material; the rest of the model's head parts only have the
        // placeholder body material in the open-source project, so they get a simple solid look.
        private enum Look { Original, Hair, Eye, Lash }

        private static readonly Dictionary<string, Look> s_parts = new()
        {
            { "Head", Look.Original }, { "Hair", Look.Hair },
            { "L_Eye", Look.Eye }, { "R_Eye", Look.Eye },
            { "L_Lash", Look.Lash }, { "R_Lash", Look.Lash },
        };

        private readonly Transform m_parent;
        private readonly List<SkinnedMeshRenderer> m_sources = new();
        private readonly List<GameObject> m_clones = new();
        private readonly List<Material> m_ownMaterials = new();
        private float m_nextTry;

        public bool Built => m_clones.Count > 0;

        public NorthStarSpectatorHead(Transform parent) => m_parent = parent;

        /// <summary>Call every frame. Cheap once built; retries every 2 s until the player model exists, and rebuilds after a scene change.</summary>
        public void Update()
        {
            if (Built)
            {
                foreach (var source in m_sources)
                    if (source == null) { Clear(); break; } // the model was destroyed (scene change)
                if (Built) return;
            }
            if (Time.unscaledTime < m_nextTry) return;
            m_nextTry = Time.unscaledTime + 2f;
            TryBuild();
        }

        public void Clear()
        {
            foreach (var clone in m_clones) if (clone != null) Object.Destroy(clone);
            foreach (var material in m_ownMaterials) if (material != null) Object.Destroy(material);
            m_clones.Clear(); m_sources.Clear(); m_ownMaterials.Clear();
        }

        private void TryBuild()
        {
            var body = BodyPositions.Instance != null ? BodyPositions.Instance : Object.FindAnyObjectByType<BodyPositions>(FindObjectsInactive.Include);
            if (body == null) return;

            // The model's head renderers sit under ".../Head_Geo/<part>" (active or not).
            var found = new List<SkinnedMeshRenderer>();
            foreach (var smr in body.transform.root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (smr == null || smr.sharedMesh == null || smr.transform.parent == null) continue;
                if (smr.transform.parent.name != "Head_Geo" || !s_parts.ContainsKey(smr.name)) continue;
                if (!IsPlayerModel(smr.transform, body)) continue; // never the NPCs' heads
                found.Add(smr);
            }
            if (found.Count == 0) return;

            Material hair = null, eye = null, lash = null;
            foreach (var source in found)
            {
                var look = s_parts[source.name];
                var materials = source.sharedMaterials;
                switch (look)
                {
                    case Look.Hair: materials = Fill(materials, hair ??= Make("SpectatorHair", new Color(0.13f, 0.085f, 0.055f), 0.25f)); break;
                    case Look.Eye: materials = Fill(materials, eye ??= Make("SpectatorEye", new Color(0.09f, 0.06f, 0.045f), 0.9f)); break;
                    case Look.Lash: materials = Fill(materials, lash ??= Make("SpectatorLash", new Color(0.03f, 0.025f, 0.02f), 0.1f)); break;
                }

                var go = new GameObject(source.name + "_Spectator") { layer = ShotRig.SpectatorLayer };
                go.transform.SetParent(m_parent, false);
                var r = go.AddComponent<SkinnedMeshRenderer>();
                r.sharedMesh = source.sharedMesh;
                r.bones = source.bones;
                r.rootBone = source.rootBone;
                r.localBounds = source.localBounds;
                r.sharedMaterials = materials;
                r.quality = source.quality;
                r.shadowCastingMode = ShadowCastingMode.Off; // the model's own head_shadow already casts the head's shadow
                r.receiveShadows = true;
                r.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
                r.lightProbeUsage = source.lightProbeUsage;
                r.reflectionProbeUsage = source.reflectionProbeUsage;
                r.renderingLayerMask = source.renderingLayerMask;
                r.updateWhenOffscreen = false;
                m_clones.Add(go);
                m_sources.Add(source);
            }
            Debug.Log($"[AIDirector] spectator head built from {found.Count} meshes of the player model (drawn only for spectator cameras)");
        }

        private static bool IsPlayerModel(Transform t, BodyPositions body)
        {
            for (var p = t; p != null; p = p.parent)
            {
                if (p == body.transform || p.name.StartsWith("SK_PlayerCharacter")) return true;
            }
            return false;
        }

        private static Material[] Fill(Material[] slots, Material material)
        {
            var result = new Material[Mathf.Max(1, slots.Length)];
            for (var i = 0; i < result.Length; i++) result[i] = material;
            return result;
        }

        private Material Make(string name, Color color, float smoothness)
        {
            var shader = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Universal Render Pipeline/Simple Lit") ?? Shader.Find("Sprites/Default");
            var material = new Material(shader) { name = name };
            material.SetColor("_BaseColor", color);
            material.SetColor("_Color", color);
            if (material.HasProperty("_Smoothness")) material.SetFloat("_Smoothness", smoothness);
            if (material.HasProperty("_Metallic")) material.SetFloat("_Metallic", 0f);
            m_ownMaterials.Add(material);
            return material;
        }
    }
}
