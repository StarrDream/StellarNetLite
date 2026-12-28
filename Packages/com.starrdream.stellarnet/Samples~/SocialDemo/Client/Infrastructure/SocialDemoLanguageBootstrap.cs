using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace StellarNet.Lite.Game.Client.Infrastructure
{
    /// <summary>
    /// SocialDemo 运行时零 TMP 字体与中英文一键切换辅助组件。
    /// 自动为场景中所有内置 UnityEngine.UI.Text 注入支持中文/英文的系统动态字体，
    /// 并在右上角提供“中文 / EN”切换按钮，实时翻译常见面板文本。
    /// </summary>
    public sealed class SocialDemoLanguageBootstrap : MonoBehaviour
    {
        private static SocialDemoLanguageBootstrap _instance;
        private static Font _dynamicFont;

        private bool _isChinese = true;
        private Text _toggleBtnText;
        private float _scanTimer;

        private readonly Dictionary<Text, string> _originalZhMap = new Dictionary<Text, string>();

        private static readonly Dictionary<string, string> ZhToEnTable = new Dictionary<string, string>
        {
            { "登录", "Login" },
            { "进入大厅", "Enter Lobby" },
            { "账号", "Account" },
            { "请输入账号...", "Enter account..." },
            { "创建房间", "Create Room" },
            { "加入房间", "Join Room" },
            { "刷新列表", "Refresh" },
            { "房间列表", "Rooms" },
            { "在线玩家", "Players" },
            { "录像回放", "Replays" },
            { "发送", "Send" },
            { "准备", "Ready" },
            { "取消准备", "Unready" },
            { "开始游戏", "Start Game" },
            { "离开房间", "Leave Room" },
            { "返回大厅", "Back to Lobby" },
            { "确认", "Confirm" },
            { "取消", "Cancel" },
            { "关闭", "Close" },
            { "房间设置", "Room Settings" },
            { "重命名录像", "Rename Replay" },
            { "退出回放", "Exit Replay" },
            { "播放", "Play" },
            { "暂停", "Pause" },
            { "重试连接", "Reconnect" },
            { "已准备", "Ready" },
            { "未准备", "Not Ready" },
            { "房主", "Host" },
            { "空闲", "Idle" },
            { "游戏中", "In Game" },
            { "播放回放", "Watch" },
            { "下载回放", "Download" },
            { "请输入聊天内容...", "Type message..." },
            { "输入房间名称...", "Room name..." },
            { "自定义房间号(可选)", "Custom Room ID (Optional)" },
            { "社交动作 1", "Action 1" },
            { "社交动作 2", "Action 2" },
            { "结束对局", "End Match" }
        };

        public static void EnsureInstalled()
        {
            if (_instance != null) return;
            var go = new GameObject("[SocialDemo_LanguageAndFont]");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<SocialDemoLanguageBootstrap>();
        }

        private void Awake()
        {
            EnsureFont();
            BuildToggleButton();
        }

        private void Update()
        {
            _scanTimer += Time.unscaledDeltaTime;
            if (_scanTimer >= 0.35f)
            {
                _scanTimer = 0f;
                ApplyFontAndLanguageToAllTexts();
            }
        }

        private static Font EnsureFont()
        {
            if (_dynamicFont != null) return _dynamicFont;
            try
            {
                _dynamicFont = Font.CreateDynamicFontFromOSFont(
                    new[] { "Microsoft YaHei", "PingFang SC", "Noto Sans CJK SC", "SimHei", "Segoe UI", "Arial" },
                    16);
            }
            catch
            {
                _dynamicFont = null;
            }

            if (_dynamicFont == null)
            {
                _dynamicFont = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf")
                    ?? Resources.GetBuiltinResource<Font>("Arial.ttf");
            }

            return _dynamicFont;
        }

        private void BuildToggleButton()
        {
            var canvasGo = new GameObject("SocialDemoLangCanvas");
            canvasGo.transform.SetParent(transform, false);
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 999;

            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1280f, 720f);
            scaler.matchWidthOrHeight = 0.5f;
            canvasGo.AddComponent<GraphicRaycaster>();

            var btnGo = new GameObject("LangToggleBtn", typeof(RectTransform), typeof(Image), typeof(Button));
            btnGo.transform.SetParent(canvasGo.transform, false);
            var rt = btnGo.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(1f, 1f);
            rt.anchorMax = new Vector2(1f, 1f);
            rt.pivot = new Vector2(1f, 1f);
            rt.anchoredPosition = new Vector2(-14f, -14f);
            rt.sizeDelta = new Vector2(130f, 34f);

            btnGo.GetComponent<Image>().color = new Color(0.16f, 0.38f, 0.72f, 0.92f);
            var btn = btnGo.GetComponent<Button>();
            btn.onClick.AddListener(ToggleLanguage);

            var txtGo = new GameObject("Text", typeof(RectTransform), typeof(Text));
            txtGo.transform.SetParent(btnGo.transform, false);
            var txtRt = txtGo.GetComponent<RectTransform>();
            txtRt.anchorMin = Vector2.zero;
            txtRt.anchorMax = Vector2.one;
            txtRt.offsetMin = Vector2.zero;
            txtRt.offsetMax = Vector2.zero;

            _toggleBtnText = txtGo.GetComponent<Text>();
            _toggleBtnText.font = EnsureFont();
            _toggleBtnText.fontSize = 14;
            _toggleBtnText.fontStyle = FontStyle.Bold;
            _toggleBtnText.alignment = TextAnchor.MiddleCenter;
            _toggleBtnText.color = Color.white;
            _toggleBtnText.text = "中文 / EN";
        }

        public void ToggleLanguage()
        {
            _isChinese = !_isChinese;
            if (_toggleBtnText != null)
            {
                _toggleBtnText.text = _isChinese ? "中文 / EN" : "EN / 中文";
            }

            ApplyFontAndLanguageToAllTexts();
        }

        private void ApplyFontAndLanguageToAllTexts()
        {
            Font font = EnsureFont();
#if UNITY_2023_1_OR_NEWER
            Text[] texts = FindObjectsByType<Text>(FindObjectsInactive.Include, FindObjectsSortMode.None);
#else
            Text[] texts = Resources.FindObjectsOfTypeAll<Text>();
#endif
            for (int i = 0; i < texts.Length; i++)
            {
                Text t = texts[i];
                if (t == null || t == _toggleBtnText || !t.gameObject.scene.IsValid()) continue;

                if (font != null && t.font != font)
                {
                    t.font = font;
                }

                if (!_originalZhMap.ContainsKey(t) && !string.IsNullOrEmpty(t.text))
                {
                    _originalZhMap[t] = t.text;
                }

                if (_originalZhMap.TryGetValue(t, out string orig))
                {
                    if (_isChinese)
                    {
                        if (ZhToEnTable.TryGetValue(orig, out string enVal) && t.text == enVal)
                        {
                            t.text = orig;
                        }
                    }
                    else
                    {
                        if (ZhToEnTable.TryGetValue(orig, out string enVal) && t.text == orig)
                        {
                            t.text = enVal;
                        }
                    }
                }
            }
        }
    }
}
