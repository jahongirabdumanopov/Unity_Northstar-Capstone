// AI Director - in-headset popup with the live-stream address.
//
// On a standalone headset the director serves its viewer page from the headset itself. This popup tells the player
// which address to give to viewers: http://<headset Wi-Fi IP>:8090/. It floats in front of the player for a while
// after start-up (and whenever the address changes), then hides itself, so the game looks exactly as before.
// Hold the left thumbstick button for one second to show it again.
//
// The popup lives on its own layer (ShotRig.PopupLayer, unused by the game) that the spectator cameras never render,
// so viewers never see it.

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.XR;

namespace AICameraDirector
{
    public class DirectorAddressPopup : MonoBehaviour
    {
        [SerializeField] private float m_showSeconds = 40f;
        [SerializeField] private float m_distance = 1.25f;
        [SerializeField] private float m_belowEye = 0.12f;

        private DirectorWebServer m_server;
        private Canvas m_canvas;
        private CanvasGroup m_group;
        private TextMeshProUGUI m_url, m_footer;
        private Transform m_head;
        private float m_hideAt, m_nextIpCheck, m_holdStart = -1;
        private string m_address = "";
        private bool m_placed;
        private readonly List<InputDevice> m_devices = new();

        public string Address => m_address;

        public static DirectorAddressPopup Create(DirectorWebServer server)
        {
            var go = new GameObject("[AIDirector address popup]");
            DontDestroyOnLoad(go);
            var popup = go.AddComponent<DirectorAddressPopup>();
            popup.m_server = server;
            popup.Build();
            return popup;
        }

        // ---------------------------------------------------------------- UI

        private void Build()
        {
            m_canvas = gameObject.AddComponent<Canvas>();
            m_canvas.renderMode = RenderMode.WorldSpace;
            m_canvas.sortingOrder = 32000;
            m_group = gameObject.AddComponent<CanvasGroup>();
            m_group.interactable = false;
            m_group.blocksRaycasts = false;
            var rect = (RectTransform)transform;
            rect.sizeDelta = new Vector2(900, 420);
            transform.localScale = Vector3.one * 0.001f; // 1 unit = 1 mm -> 0.9 m x 0.42 m

            var background = new GameObject("Background", typeof(RectTransform), typeof(Image));
            background.transform.SetParent(transform, false);
            Stretch((RectTransform)background.transform);
            background.GetComponent<Image>().color = new Color(0.05f, 0.06f, 0.08f, 0.92f);

            var accent = new GameObject("Accent", typeof(RectTransform), typeof(Image));
            accent.transform.SetParent(transform, false);
            var accentRect = (RectTransform)accent.transform;
            accentRect.anchorMin = new Vector2(0, 1); accentRect.anchorMax = new Vector2(1, 1);
            accentRect.pivot = new Vector2(0.5f, 1); accentRect.sizeDelta = new Vector2(0, 10);
            accent.GetComponent<Image>().color = new Color(0.9f, 0.28f, 0.3f, 1f);

            Label("Title", "<b>LIVE</b>  AI-directed spectator stream", 40, new Color(0.95f, 0.95f, 0.97f), 0.84f);
            Label("Hint", "Viewers on the same Wi-Fi: open this address in a browser", 30, new Color(0.62f, 0.66f, 0.72f), 0.66f);
            m_url = Label("Url", "finding the headset's address...", 64, new Color(0.45f, 0.78f, 1f), 0.43f);
            m_url.fontStyle = FontStyles.Bold;
            m_footer = Label("Footer", "", 26, new Color(0.62f, 0.66f, 0.72f), 0.14f);

            foreach (var t in GetComponentsInChildren<Transform>(true)) t.gameObject.layer = ShotRig.PopupLayer;
            m_group.alpha = 0;
            ShowFor(m_showSeconds);
        }

        private TextMeshProUGUI Label(string name, string text, float size, Color color, float y)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(transform, false);
            var r = (RectTransform)go.transform;
            r.anchorMin = new Vector2(0.04f, y - 0.1f); r.anchorMax = new Vector2(0.96f, y + 0.1f);
            r.offsetMin = r.offsetMax = Vector2.zero;
            var label = go.AddComponent<TextMeshProUGUI>();
            label.text = text;
            label.fontSize = size;
            label.color = color;
            label.alignment = TextAlignmentOptions.Center;
            label.textWrappingMode = TextWrappingModes.NoWrap;
            label.overflowMode = TextOverflowModes.Overflow;
            label.raycastTarget = false;
            return label;
        }

        private static void Stretch(RectTransform r)
        {
            r.anchorMin = Vector2.zero; r.anchorMax = Vector2.one;
            r.offsetMin = r.offsetMax = Vector2.zero;
        }

        public void ShowFor(float seconds)
        {
            m_hideAt = Time.unscaledTime + seconds;
            m_placed = false; // re-centre in front of the player
        }

        // ---------------------------------------------------------------- per frame

        private void LateUpdate()
        {
            var now = Time.unscaledTime;
            if (now >= m_nextIpCheck)
            {
                m_nextIpCheck = now + 5f;
                var ip = LocalIPv4();
                var address = ip != null ? $"http://{ip}:{m_server.Port}" : "";
                if (address != m_address)
                {
                    m_address = address;
                    m_url.text = address.Length > 0 ? address : "Connect the headset to Wi-Fi";
                    if (address.Length > 0) Debug.Log("[AIDirector] viewers can watch at " + address);
                    ShowFor(m_showSeconds);
                }
            }

            CheckRecallGesture(now);

            var visible = now < m_hideAt;
            var remaining = Mathf.CeilToInt(m_hideAt - now);
            var viewers = m_server.StreamClients;
            m_footer.text = (viewers == 1 ? "1 viewer watching" : $"{viewers} viewers watching")
                            + (visible ? $"   ·   hides in {remaining}s   ·   hold left stick to show again" : "");
            m_group.alpha = Mathf.MoveTowards(m_group.alpha, visible ? 1 : 0, Time.unscaledDeltaTime * 3f);
            m_canvas.enabled = m_group.alpha > 0.001f;
            if (!m_canvas.enabled) return;

            FollowHead();
        }

        /// <summary>Lazy follow: stays put while the player looks around a little, re-centres when they turn away.</summary>
        private void FollowHead()
        {
            if (m_head == null)
            {
                var cam = Camera.main;
                if (cam == null) return;
                m_head = cam.transform;
                cam.cullingMask |= 1 << ShotRig.PopupLayer; // the layer is otherwise unused, so nothing else changes
            }
            // Live in the head's parent space so the popup moves with the player rig (and with a moving ship).
            if (transform.parent != m_head.parent) transform.SetParent(m_head.parent, true);

            var forward = m_head.forward; forward.y = 0;
            if (forward.sqrMagnitude < 1e-4f) forward = Vector3.forward;
            forward.Normalize();
            var target = m_head.position + forward * m_distance + Vector3.down * m_belowEye;
            var toPopup = transform.position - m_head.position; toPopup.y = 0;
            var angle = Vector3.Angle(forward, toPopup);

            if (!m_placed || angle > 35f || Vector3.Distance(transform.position, target) > 0.8f)
            {
                var k = m_placed ? 1f - Mathf.Exp(-4f * Time.unscaledDeltaTime) : 1f;
                transform.position = Vector3.Lerp(transform.position, target, k);
                m_placed = true;
            }
            transform.rotation = Quaternion.LookRotation(transform.position - m_head.position, Vector3.up);
        }

        private void CheckRecallGesture(float now)
        {
            m_devices.Clear();
            InputDevices.GetDevicesAtXRNode(XRNode.LeftHand, m_devices);
            var pressed = m_devices.Count > 0 && m_devices[0].TryGetFeatureValue(CommonUsages.primary2DAxisClick, out var click) && click;
            if (!pressed) { m_holdStart = -1; return; }
            if (m_holdStart < 0) m_holdStart = now;
            if (now - m_holdStart > 1f) { ShowFor(20f); m_holdStart = float.MaxValue; }
        }

        // ---------------------------------------------------------------- network address

        /// <summary>The address other devices on the LAN can reach (no packets are sent).</summary>
        public static string LocalIPv4()
        {
            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                socket.Connect("8.8.8.8", 53); // picks the outgoing interface; UDP connect sends nothing
                if (socket.LocalEndPoint is IPEndPoint ep && !IPAddress.IsLoopback(ep.Address) && !ep.Address.Equals(IPAddress.Any))
                    return ep.Address.ToString();
            }
            catch { /* no route (Wi-Fi off) - fall through */ }

            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                        if (unicast.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(unicast.Address))
                            return unicast.Address.ToString();
                }
            }
            catch (Exception) { /* not supported on this platform */ }
            return null;
        }
    }
}
