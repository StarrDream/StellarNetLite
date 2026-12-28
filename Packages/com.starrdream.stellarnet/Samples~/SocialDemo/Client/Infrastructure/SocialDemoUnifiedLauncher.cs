using System;
using StellarNet.Lite.Runtime;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.Lite.Transports.KCP;
using StellarNet.Lite.Transports.TCP;
using StellarNet.UI;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace StellarNet.Lite.Game.Client.Infrastructure
{
    /// <summary>
    /// SocialDemo 统一启动入口控制器（零 TMP，纯内置 Text，支持 Build 出包后多开窗口联机与命令行启动）。
    /// 支持命令行参数：
    /// --mode host|client|server   --transport kcp|tcp   --ip 127.0.0.1   --port 7777
    /// </summary>
    public sealed class SocialDemoUnifiedLauncher : MonoBehaviour
    {
        private bool _isChinese = true;
        private bool _useKcp = true;
        private string _ip = "127.0.0.1";
        private int _port = 7777;
        private bool _started;

        private GameObject _launcherCanvasGo;
        private GameObject _serverMonitorGo;
        private Text _serverMonitorText;
        private InputField _ipInput;
        private InputField _portInput;
        private Text _transportBtnText;
        private Text _titleText;
        private Text _subText;
        private Text _langBtnText;
        private Text _hostBtnText;
        private Text _clientBtnText;
        private Text _serverBtnText;
        private Text _hintText;

        private StellarNetAppManager _activeApp;
        private Font _font;

        private string T(string zh, string en) => _isChinese ? zh : en;

        private void Awake()
        {
            Application.runInBackground = true;
            SocialDemoLanguageBootstrap.EnsureInstalled();
        }

        private void Start()
        {
            if (TryStartFromCommandLine())
            {
                return;
            }

            BuildLauncherUi();
            RefreshLocalization();
        }

        private bool TryStartFromCommandLine()
        {
            string[] args = Environment.GetCommandLineArgs();
            string modeArg = null;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.Equals(a, "--mode", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    modeArg = args[++i];
                }
                else if (string.Equals(a, "--transport", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    _useKcp = !string.Equals(args[++i], "tcp", StringComparison.OrdinalIgnoreCase);
                }
                else if (string.Equals(a, "--ip", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    _ip = args[++i];
                }
                else if (string.Equals(a, "--port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], out int parsedPort) && parsedPort > 0 && parsedPort <= 65535)
                    {
                        _port = parsedPort;
                    }
                }
            }

            if (string.IsNullOrEmpty(modeArg))
            {
                return false;
            }

            if (string.Equals(modeArg, "host", StringComparison.OrdinalIgnoreCase))
            {
                LaunchMode(ENetMode.Host);
                return true;
            }
            if (string.Equals(modeArg, "client", StringComparison.OrdinalIgnoreCase))
            {
                LaunchMode(ENetMode.Client);
                return true;
            }
            if (string.Equals(modeArg, "server", StringComparison.OrdinalIgnoreCase))
            {
                LaunchMode(ENetMode.Server);
                return true;
            }

            return false;
        }

        private void LaunchMode(ENetMode mode)
        {
            if (_started) return;
            _started = true;

            if (_ipInput != null && !string.IsNullOrWhiteSpace(_ipInput.text))
            {
                _ip = _ipInput.text.Trim();
            }

            if (_portInput != null && int.TryParse(_portInput.text.Trim(), out int parsedPort) && parsedPort > 0 && parsedPort <= 65535)
            {
                _port = parsedPort;
            }

            if (_launcherCanvasGo != null)
            {
                _launcherCanvasGo.SetActive(false);
            }

            // 创建传输层与 StellarNetAppManager
            var netRoot = new GameObject(_useKcp ? "KCPNetRoot" : "TCPNetRoot");
            if (_useKcp)
            {
                netRoot.AddComponent<KcpTransportProvider>();
            }
            else
            {
                netRoot.AddComponent<TcpTransportProvider>();
            }

            _activeApp = netRoot.AddComponent<StellarNetAppManager>();

            // 通过 GameLauncher 统一启动，确保所有原有 UI Panel 访问 GameLauncher.Instance / AppManager 完全正常
            var launcherGo = new GameObject("NetLauncher");
            var gameLauncher = launcherGo.AddComponent<GameLauncher>();
            gameLauncher.netMode = ENetMode.None;
            gameLauncher.LaunchDynamic(_activeApp, mode, _ip, _port);

            if (mode == ENetMode.Server)
            {
                ShowServerMonitor();
            }

            NetLogger.LogInfo("SocialDemoUnifiedLauncher",
                $"SocialDemo 已启动: Mode={mode}, Transport={(_useKcp ? "KCP" : "TCP")}, Endpoint={_ip}:{_port}");
        }

        private void OnDestroy()
        {
        }

        private void ShowServerMonitor()
        {
            if (Application.isBatchMode) return;
            EnsureEventSystem();
            _font = ResolveFont();

            _serverMonitorGo = new GameObject("SocialServerMonitorCanvas");
            var canvas = _serverMonitorGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            var scaler = _serverMonitorGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1280f, 720f);
            _serverMonitorGo.AddComponent<GraphicRaycaster>();

            RectTransform bg = CreatePanel(_serverMonitorGo.transform, "Bg", new Color(0.08f, 0.10f, 0.14f, 0.96f));
            Stretch(bg, 0f, 0f, 0f, 0f);

            _serverMonitorText = CreateText(bg, "", 20, new Color(0.42f, 0.92f, 0.65f), TextAnchor.MiddleCenter, FontStyle.Bold);
            Stretch(_serverMonitorText.rectTransform, 40f, 40f, 40f, 40f);
            _serverMonitorText.text = T(
                $"SocialDemo 独立服务端运行中 (Dedicated Server)\n协议: {(_useKcp ? "KCP" : "TCP")}   监听: {_ip}:{_port}\n请另开一个客户端窗口，选择 Client 模式连入本机！",
                $"SocialDemo Dedicated Server Running\nTransport: {(_useKcp ? "KCP" : "TCP")}   Listen: {_ip}:{_port}\nLaunch another window in Client mode to connect!");
        }

        private void BuildLauncherUi()
        {
            if (Camera.main == null)
            {
                var camGo = new GameObject("Main Camera");
                camGo.tag = "MainCamera";
                var cam = camGo.AddComponent<Camera>();
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0.07f, 0.09f, 0.13f);
            }

            EnsureEventSystem();
            _font = ResolveFont();

            _launcherCanvasGo = new GameObject("SocialDemoLauncherCanvas");
            var canvas = _launcherCanvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 50;
            var scaler = _launcherCanvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1280f, 720f);
            scaler.matchWidthOrHeight = 0.5f;
            _launcherCanvasGo.AddComponent<GraphicRaycaster>();

            RectTransform backdrop = CreatePanel(_launcherCanvasGo.transform, "Backdrop", new Color(0.07f, 0.09f, 0.14f, 0.96f));
            Stretch(backdrop, 0f, 0f, 0f, 0f);

            RectTransform card = CreatePanel(backdrop, "Card", new Color(0.12f, 0.15f, 0.22f, 1f));
            card.anchorMin = new Vector2(0.5f, 0.5f);
            card.anchorMax = new Vector2(0.5f, 0.5f);
            card.pivot = new Vector2(0.5f, 0.5f);
            card.sizeDelta = new Vector2(680f, 460f);

            // Language toggle
            Button langBtn = CreateButton(card, "", new Color(0.20f, 0.44f, 0.80f), () =>
            {
                _isChinese = !_isChinese;
                RefreshLocalization();
            });
            RectTransform langRt = langBtn.GetComponent<RectTransform>();
            langRt.anchorMin = new Vector2(1f, 1f);
            langRt.anchorMax = new Vector2(1f, 1f);
            langRt.pivot = new Vector2(1f, 1f);
            langRt.anchoredPosition = new Vector2(-18f, -18f);
            langRt.sizeDelta = new Vector2(130f, 34f);
            _langBtnText = langBtn.GetComponentInChildren<Text>();

            _titleText = CreateText(card, "", 24, Color.white, TextAnchor.UpperLeft, FontStyle.Bold);
            _titleText.rectTransform.anchorMin = new Vector2(0f, 1f);
            _titleText.rectTransform.anchorMax = new Vector2(1f, 1f);
            _titleText.rectTransform.pivot = new Vector2(0.5f, 1f);
            _titleText.rectTransform.anchoredPosition = new Vector2(0f, -20f);
            _titleText.rectTransform.sizeDelta = new Vector2(-180f, 36f);

            _subText = CreateText(card, "", 14, new Color(0.70f, 0.78f, 0.90f), TextAnchor.UpperLeft, FontStyle.Normal);
            _subText.rectTransform.anchorMin = new Vector2(0f, 1f);
            _subText.rectTransform.anchorMax = new Vector2(1f, 1f);
            _subText.rectTransform.pivot = new Vector2(0.5f, 1f);
            _subText.rectTransform.anchoredPosition = new Vector2(0f, -60f);
            _subText.rectTransform.sizeDelta = new Vector2(-48f, 42f);

            // Config row: Transport + IP + Port
            RectTransform cfgRow = CreatePanel(card, "ConfigRow", new Color(0.09f, 0.12f, 0.18f, 1f));
            cfgRow.anchorMin = new Vector2(0f, 1f);
            cfgRow.anchorMax = new Vector2(1f, 1f);
            cfgRow.pivot = new Vector2(0.5f, 1f);
            cfgRow.anchoredPosition = new Vector2(0f, -118f);
            cfgRow.sizeDelta = new Vector2(-48f, 56f);
            var hlg = cfgRow.gameObject.AddComponent<HorizontalLayoutGroup>();
            hlg.padding = new RectOffset(10, 10, 8, 8);
            hlg.spacing = 10f;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = true;
            hlg.childForceExpandHeight = true;

            Button trBtn = CreateButton(cfgRow, "", new Color(0.26f, 0.36f, 0.56f), () =>
            {
                _useKcp = !_useKcp;
                RefreshLocalization();
            });
            _transportBtnText = trBtn.GetComponentInChildren<Text>();

            _ipInput = CreateInputField(cfgRow, _ip);
            _portInput = CreateInputField(cfgRow, _port.ToString());

            // Launch buttons
            RectTransform btnCol = CreatePanel(card, "ModeButtons", new Color(0f, 0f, 0f, 0f));
            btnCol.anchorMin = new Vector2(0f, 1f);
            btnCol.anchorMax = new Vector2(1f, 1f);
            btnCol.pivot = new Vector2(0.5f, 1f);
            btnCol.anchoredPosition = new Vector2(0f, -192f);
            btnCol.sizeDelta = new Vector2(-48f, 178f);
            var vlg = btnCol.gameObject.AddComponent<VerticalLayoutGroup>();
            vlg.spacing = 12f;
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = true;

            Button hostBtn = CreateButton(btnCol, "", new Color(0.16f, 0.56f, 0.36f), () => LaunchMode(ENetMode.Host));
            _hostBtnText = hostBtn.GetComponentInChildren<Text>();

            Button clientBtn = CreateButton(btnCol, "", new Color(0.20f, 0.46f, 0.78f), () => LaunchMode(ENetMode.Client));
            _clientBtnText = clientBtn.GetComponentInChildren<Text>();

            Button serverBtn = CreateButton(btnCol, "", new Color(0.50f, 0.32f, 0.70f), () => LaunchMode(ENetMode.Server));
            _serverBtnText = serverBtn.GetComponentInChildren<Text>();

            _hintText = CreateText(card, "", 13, new Color(0.68f, 0.75f, 0.85f), TextAnchor.MiddleLeft, FontStyle.Normal);
            _hintText.rectTransform.anchorMin = new Vector2(0f, 0f);
            _hintText.rectTransform.anchorMax = new Vector2(1f, 0f);
            _hintText.rectTransform.pivot = new Vector2(0.5f, 0f);
            _hintText.rectTransform.anchoredPosition = new Vector2(0f, 18f);
            _hintText.rectTransform.sizeDelta = new Vector2(-48f, 44f);
        }

        private void RefreshLocalization()
        {
            if (_titleText != null) _titleText.text = T("SocialDemo — 3D 状态同步与录像回放", "SocialDemo — 3D StateSync & Replay");
            if (_subText != null) _subText.text = T(
                "复用 HumanF 3D 角色与动画状态机 · 支持 Build 出包多开窗口互联或直连导出的 .NET 8 服务端",
                "Real HumanF 3D Avatars & Animator · Build once & run multiple windows or connect to .NET 8 server");
            if (_langBtnText != null) _langBtnText.text = _isChinese ? "中文 / EN" : "EN / 中文";
            if (_transportBtnText != null) _transportBtnText.text = T("协议: ", "Transport: ") + (_useKcp ? "KCP" : "TCP");
            if (_hostBtnText != null) _hostBtnText.text = T("1. 启动主机 Host (同时开启服务端 + 本地 3D 客户端)", "1. Start Host (Server + Local 3D Client)");
            if (_clientBtnText != null) _clientBtnText.text = T("2. 启动客户端 Client (多开窗口连入 Host / 独立服)", "2. Start Client (Join Running Host / Server)");
            if (_serverBtnText != null) _serverBtnText.text = T("3. 启动纯服务端 Dedicated Server (无角色监听)", "3. Start Dedicated Server (Listen Only)");
            if (_hintText != null) _hintText.text = T(
                "多开测试方法：窗口 1 点「启动主机 Host」，窗口 2 点「启动客户端 Client」输入不同账号登录，即可在大厅建房并在 3D 场景同屏互动与录像回放。",
                "Multi-client guide: Launch Window 1 as Host, Window 2 as Client with a different account, create/join a room to interact & record replays.");
        }

        private static void EnsureEventSystem()
        {
#if UNITY_2023_1_OR_NEWER
            EventSystem es = FindFirstObjectByType<EventSystem>();
#else
            EventSystem es = FindObjectOfType<EventSystem>();
#endif
            if (es == null)
            {
                var esGo = new GameObject("EventSystem");
                esGo.AddComponent<EventSystem>();
                esGo.AddComponent<StandaloneInputModule>();
            }
        }

        private Font ResolveFont()
        {
            Font f = null;
            try
            {
                f = Font.CreateDynamicFontFromOSFont(
                    new[] { "Microsoft YaHei", "PingFang SC", "Noto Sans CJK SC", "SimHei", "Segoe UI", "Arial" },
                    16);
            }
            catch { f = null; }
            return f ?? Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf") ?? Resources.GetBuiltinResource<Font>("Arial.ttf");
        }

        private RectTransform CreatePanel(Transform parent, string name, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);
            go.GetComponent<Image>().color = color;
            return go.GetComponent<RectTransform>();
        }

        private Text CreateText(Transform parent, string content, int size, Color color, TextAnchor align, FontStyle style)
        {
            var go = new GameObject("Text", typeof(RectTransform), typeof(Text));
            go.transform.SetParent(parent, false);
            var txt = go.GetComponent<Text>();
            txt.font = _font;
            txt.text = content;
            txt.fontSize = size;
            txt.color = color;
            txt.alignment = align;
            txt.fontStyle = style;
            txt.horizontalOverflow = HorizontalWrapMode.Wrap;
            return txt;
        }

        private Button CreateButton(Transform parent, string label, Color bg, Action onClick)
        {
            var go = new GameObject("Button", typeof(RectTransform), typeof(Image), typeof(Button));
            go.transform.SetParent(parent, false);
            go.GetComponent<Image>().color = bg;
            var btn = go.GetComponent<Button>();
            btn.onClick.AddListener(() => onClick?.Invoke());
            Text txt = CreateText(go.transform, label, 15, Color.white, TextAnchor.MiddleCenter, FontStyle.Bold);
            Stretch(txt.rectTransform, 8f, 8f, 4f, 4f);
            return btn;
        }

        private InputField CreateInputField(Transform parent, string initialText)
        {
            var go = new GameObject("InputField", typeof(RectTransform), typeof(Image), typeof(InputField));
            go.transform.SetParent(parent, false);
            go.GetComponent<Image>().color = new Color(0.18f, 0.22f, 0.30f, 1f);
            var inp = go.GetComponent<InputField>();
            Text txt = CreateText(go.transform, initialText, 15, Color.white, TextAnchor.MiddleLeft, FontStyle.Normal);
            Stretch(txt.rectTransform, 10f, 10f, 4f, 4f);
            inp.textComponent = txt;
            inp.text = initialText;
            return inp;
        }

        private static void Stretch(RectTransform rt, float left, float right, float top, float bottom)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(left, bottom);
            rt.offsetMax = new Vector2(-right, -top);
        }
    }
}
