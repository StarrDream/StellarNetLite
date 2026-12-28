using System;
using System.Collections.Generic;
using System.Text;
using StellarNet.Lite.Lockstep.Client;
using StellarNet.Lite.Lockstep.Server;
using StellarNet.Lite.Lockstep.Shared;
using StellarNet.Lite.Lockstep.Shared.Math;
using StellarNet.Lite.Lockstep.Shared.Physics;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace StellarNet.Lite.Samples.LockstepDemo
{
    /// <summary>
    /// 独立可运行的 3D 定点数帧同步示例（零 TMP 依赖，纯 Unity 内置 Text 组件，支持右上角一键切换中英文）。
    /// 演示：Q32.32 Fix64 定点数数学、DeterministicCollisionWorld 碰撞求解、双端实时 StateHash 校验、100 帧极速追帧、反作弊不同步告警。
    /// </summary>
    public sealed class LockstepSampleBehaviour : MonoBehaviour
    {
        private sealed class ArenaSimulation : ILockstepSimulation
        {
            public readonly DeterministicCollisionWorld World = new DeterministicCollisionWorld
            {
                EnableWorldBounds = true,
                WorldMin = new FixVec3(Fix64.FromInt(-7), Fix64.Zero, Fix64.FromInt(-4)),
                WorldMax = new FixVec3(Fix64.FromInt(7), Fix64.Zero, Fix64.FromInt(4))
            };

            private readonly Fix64 _speed = Fix64.FromInt(5);

            public ArenaSimulation()
            {
                World.AddBody(new LockstepBody { EntityId = 1, Position = new FixVec3(Fix64.FromInt(-3), Fix64.Zero, Fix64.Zero), Radius = Fix64.One });
                World.AddBody(new LockstepBody { EntityId = 2, Position = new FixVec3(Fix64.FromInt(3), Fix64.Zero, Fix64.Zero), Radius = Fix64.One });
            }

            public void StepFrame(LockstepFrameData frame, Fix64 fixedDeltaTime)
            {
                for (int i = 0; i < frame.Inputs.Count; i++)
                {
                    LockstepPlayerInput input = frame.Inputs[i];
                    LockstepBody body = World.GetBody(input.PlayerId);
                    if (body == null) continue;
                    var dir = new FixVec3(Fix64.FromRaw(input.MoveXRaw), Fix64.Zero, Fix64.FromRaw(input.MoveZRaw));
                    body.Velocity = (dir.SqrMagnitude.RawValue > 0L ? dir.Normalized : FixVec3.Zero) * _speed;
                }

                World.Step(fixedDeltaTime);
            }

            public ulong ComputeStateHash() => World.ComputeStateHash();
        }

        private LockstepFrameServer _server;
        private ArenaSimulation _simA;
        private ArenaSimulation _simB;
        private LockstepSimulationRunner _runnerA;
        private LockstepSimulationRunner _runnerB;

        private float _accumulator;
        private const float FixedStepSec = 0.05f; // 20Hz 逻辑帧
        private bool _isChinese = true;
        private bool _autoPilot = true;
        private bool _desyncDetected;
        private string _desyncDetail = string.Empty;

        private Transform _visualA1;
        private Transform _visualA2;
        private Transform _visualB1;
        private Transform _visualB2;

        private Font _font;
        private Text _hudText;
        private Text _hashBadgeText;
        private Image _hashBadgeBg;
        private Text _logText;
        private readonly List<string> _logs = new List<string>();
        private readonly List<Action> _locRefreshers = new List<Action>();

        private string T(string zh, string en) => _isChinese ? zh : en;

        private void Start()
        {
            Build3DArena();
            BuildUi();
            ResetSimulation();
            RefreshLocalization();
        }

        private void ResetSimulation()
        {
            _server = new LockstepFrameServer(randomSeed: 2026UL, logicTickRate: 20);
            _server.RegisterPlayer(1);
            _server.RegisterPlayer(2);
            _server.OnDesyncDetected += report =>
            {
                _desyncDetected = true;
                _desyncDetail = $"Frame #{report.FrameId}: P{report.PlayerA}={report.HashA:X16} vs P{report.PlayerB}={report.HashB:X16}";
                AppendLog(T(
                    $"[不同步告警] 检测到状态哈希分裂! {_desyncDetail}",
                    $"[DESYNC ALARM] StateHash diverged! {_desyncDetail}"));
            };

            _simA = new ArenaSimulation();
            _simB = new ArenaSimulation();
            _runnerA = new LockstepSimulationRunner(_simA, 20);
            _runnerB = new LockstepSimulationRunner(_simB, 20);
            _desyncDetected = false;
            _desyncDetail = string.Empty;
            _accumulator = 0f;

            SyncVisuals();
            UpdateHud();
            AppendLog(T(
                "[就绪] 20Hz 定点数帧同步竞技场已启动。绿色=客户端A，橙色=客户端B（两者完全重叠证明比特级一致）。可按 WASD 控制移动。",
                "[Ready] 20Hz Fix64 Lockstep arena started. Green=Client A, Orange=Client B (exact overlap proves bit-exact sync). Use WASD to steer."));
        }

        private void Update()
        {
            if (_server == null) return;

            int manualH = Mathf.RoundToInt(Input.GetAxisRaw("Horizontal"));
            int manualV = Mathf.RoundToInt(Input.GetAxisRaw("Vertical"));
            if (manualH != 0 || manualV != 0)
            {
                _autoPilot = false;
            }

            _accumulator += Time.deltaTime;
            while (_accumulator >= FixedStepSec)
            {
                _accumulator -= FixedStepSec;
                StepOneLogicFrame(manualH, manualV);
            }

            SyncVisuals();
            UpdateHud();
        }

        private void StepOneLogicFrame(int manualH, int manualV)
        {
            int h = manualH;
            int v = manualV;

            if (_autoPilot)
            {
                int phase = (_server.CurrentFrameId / 25) % 4;
                if (phase == 0) { h = 1; v = 1; }
                else if (phase == 1) { h = 1; v = -1; }
                else if (phase == 2) { h = -1; v = -1; }
                else { h = -1; v = 1; }
            }

            _server.SubmitInput(new LockstepPlayerInput
            {
                PlayerId = 1,
                MoveXRaw = Fix64.FromInt(h).RawValue,
                MoveZRaw = Fix64.FromInt(v).RawValue
            });
            _server.SubmitInput(new LockstepPlayerInput
            {
                PlayerId = 2,
                MoveXRaw = Fix64.FromInt(-h).RawValue,
                MoveZRaw = Fix64.FromInt(-v).RawValue
            });

            LockstepFrameData frame = _server.SealNextFrame();
            _runnerA.EnqueueFrame(frame);
            _runnerB.EnqueueFrame(frame);
            _runnerA.PumpAvailableFrames();
            _runnerB.PumpAvailableFrames();

            if (frame.FrameId % 10 == 0)
            {
                _server.ReportClientStateHash(frame.FrameId, 1, _runnerA.LastStateHash, out _);
                _server.ReportClientStateHash(frame.FrameId, 2, _runnerB.LastStateHash, out _);
            }
        }

        private void RunCatchUp100Frames()
        {
            int startFrame = _server.CurrentFrameId;
            for (int i = 0; i < 100; i++)
            {
                int dir = ((i / 20) % 2 == 0) ? 1 : -1;
                _server.SubmitInput(new LockstepPlayerInput { PlayerId = 1, MoveXRaw = Fix64.FromInt(dir).RawValue, MoveZRaw = Fix64.FromInt(1).RawValue });
                _server.SubmitInput(new LockstepPlayerInput { PlayerId = 2, MoveXRaw = Fix64.FromInt(-dir).RawValue, MoveZRaw = Fix64.FromInt(-1).RawValue });
                LockstepFrameData frame = _server.SealNextFrame();
                _runnerA.EnqueueFrame(frame);
                _runnerB.EnqueueFrame(frame);
            }

            _runnerA.PumpAvailableFrames(maxFramesOverride: 120);
            _runnerB.PumpAvailableFrames(maxFramesOverride: 120);
            _server.ReportClientStateHash(_server.CurrentFrameId, 1, _runnerA.LastStateHash, out _);
            _server.ReportClientStateHash(_server.CurrentFrameId, 2, _runnerB.LastStateHash, out _);

            SyncVisuals();
            UpdateHud();
            AppendLog(T(
                $"[100 帧极速追帧完成] Frame #{startFrame} -> #{_server.CurrentFrameId}, 双端 Hash={_runnerA.LastStateHash:X16}, 一致={_runnerA.LastStateHash == _runnerB.LastStateHash}",
                $"[100-Frame Catch-Up] Frame #{startFrame} -> #{_server.CurrentFrameId}, Hash={_runnerA.LastStateHash:X16}, Match={_runnerA.LastStateHash == _runnerB.LastStateHash}"));
        }

        private void InjectDesync()
        {
            LockstepBody bodyB1 = _simB.World.GetBody(1);
            if (bodyB1 != null)
            {
                bodyB1.Position = new FixVec3(bodyB1.Position.X + Fix64.FromInt(2), bodyB1.Position.Y, bodyB1.Position.Z);
            }

            ulong hashA = _simA.ComputeStateHash();
            ulong hashB = _simB.ComputeStateHash();
            int checkFrame = _server.CurrentFrameId + 1;
            _server.ReportClientStateHash(checkFrame, 1, hashA, out _);
            _server.ReportClientStateHash(checkFrame, 2, hashB, out _);
            SyncVisuals();
            UpdateHud();
        }

        private void SyncVisuals()
        {
            if (_simA == null || _simB == null) return;
            UpdateBodyVisual(_visualA1, _simA.World.GetBody(1), 0.55f);
            UpdateBodyVisual(_visualA2, _simA.World.GetBody(2), 0.55f);
            UpdateBodyVisual(_visualB1, _simB.World.GetBody(1), 1.05f);
            UpdateBodyVisual(_visualB2, _simB.World.GetBody(2), 1.05f);
        }

        private static void UpdateBodyVisual(Transform visual, LockstepBody body, float y)
        {
            if (visual == null || body == null) return;
            visual.position = new Vector3(body.Position.X.ToFloat(), y, body.Position.Z.ToFloat());
        }

        private void Build3DArena()
        {
            Camera cam = Camera.main;
            if (cam == null)
            {
                var camGo = new GameObject("Main Camera");
                camGo.tag = "MainCamera";
                cam = camGo.AddComponent<Camera>();
            }
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = new Color(0.08f, 0.11f, 0.16f);
            cam.transform.position = new Vector3(0f, 11.5f, -10.5f);
            cam.transform.rotation = Quaternion.Euler(46f, 0f, 0f);

#if UNITY_2023_1_OR_NEWER
            Light existingLight = FindFirstObjectByType<Light>();
#else
            Light existingLight = FindObjectOfType<Light>();
#endif
            if (existingLight == null)
            {
                var lightGo = new GameObject("Directional Light");
                var light = lightGo.AddComponent<Light>();
                light.type = LightType.Directional;
                light.intensity = 1.1f;
                lightGo.transform.rotation = Quaternion.Euler(50f, -30f, 0f);
            }

            var stage = new GameObject("Lockstep3DArena");
            var floor = GameObject.CreatePrimitive(PrimitiveType.Cube);
            floor.name = "ArenaFloor";
            floor.transform.SetParent(stage.transform);
            floor.transform.position = new Vector3(0f, -0.25f, 0f);
            floor.transform.localScale = new Vector3(16f, 0.5f, 10f);
            floor.GetComponent<Renderer>().material = CreateSafeMaterial(new Color(0.16f, 0.20f, 0.27f));

            _visualA1 = CreateActor(stage.transform, "ClientA_Player1", PrimitiveType.Sphere, new Vector3(1.1f, 1.1f, 1.1f), new Color(0.20f, 0.85f, 0.45f));
            _visualA2 = CreateActor(stage.transform, "ClientA_Player2", PrimitiveType.Sphere, new Vector3(1.1f, 1.1f, 1.1f), new Color(0.22f, 0.68f, 0.96f));
            _visualB1 = CreateActor(stage.transform, "ClientB_Ghost1", PrimitiveType.Cube, new Vector3(0.65f, 0.65f, 0.65f), new Color(0.96f, 0.56f, 0.18f));
            _visualB2 = CreateActor(stage.transform, "ClientB_Ghost2", PrimitiveType.Cube, new Vector3(0.65f, 0.65f, 0.65f), new Color(0.96f, 0.82f, 0.20f));
        }

        private static Transform CreateActor(Transform parent, string name, PrimitiveType type, Vector3 scale, Color color)
        {
            var go = GameObject.CreatePrimitive(type);
            go.name = name;
            go.transform.SetParent(parent);
            go.transform.localScale = scale;
            go.GetComponent<Renderer>().material = CreateSafeMaterial(color);
            return go.transform;
        }

        private static Material CreateSafeMaterial(Color color)
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Lit")
                ?? Shader.Find("Standard")
                ?? Shader.Find("Sprites/Default");
            var mat = new Material(shader);
            mat.color = color;
            return mat;
        }

        private void BuildUi()
        {
#if UNITY_2023_1_OR_NEWER
            EventSystem existingEs = FindFirstObjectByType<EventSystem>();
#else
            EventSystem existingEs = FindObjectOfType<EventSystem>();
#endif
            if (existingEs == null)
            {
                var esGo = new GameObject("EventSystem");
                esGo.AddComponent<EventSystem>();
                esGo.AddComponent<StandaloneInputModule>();
            }

            _font = ResolveFont();

            var canvasGo = new GameObject("LockstepDemoCanvas");
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1280f, 720f);
            scaler.matchWidthOrHeight = 0.5f;
            canvasGo.AddComponent<GraphicRaycaster>();

            // Top bar
            RectTransform topBar = CreatePanel(canvas.transform, "TopBar", new Color(0.08f, 0.11f, 0.16f, 0.92f));
            topBar.anchorMin = new Vector2(0f, 1f);
            topBar.anchorMax = new Vector2(1f, 1f);
            topBar.pivot = new Vector2(0.5f, 1f);
            topBar.sizeDelta = new Vector2(0f, 66f);

            Text title = CreateText(topBar, "", 21, Color.white, TextAnchor.MiddleLeft, FontStyle.Bold);
            Stretch(title.rectTransform, 20f, 200f, 6f, 26f);
            BindLoc(title, "StellarNet 2.0 — 3D 定点数帧同步示例 (Fix64 + StateHash)", "StellarNet 2.0 — 3D Fixed-Point Lockstep Demo (Fix64 + StateHash)");

            Text sub = CreateText(topBar, "", 13, new Color(0.70f, 0.78f, 0.90f), TextAnchor.MiddleLeft, FontStyle.Normal);
            Stretch(sub.rectTransform, 20f, 200f, 36f, 4f);
            BindLoc(sub,
                "零 TMP 依赖 (内置 Text) · WASD 控制绿/蓝球体(端A)与上方橙/黄方块(端B)实时确定性碰撞同步",
                "Zero TMP (Built-in Text) · WASD steers Client A spheres & Client B cubes in deterministic collision sync");

            Button langBtn = CreateButton(topBar, "", new Color(0.20f, 0.44f, 0.80f), () =>
            {
                _isChinese = !_isChinese;
                RefreshLocalization();
            });
            RectTransform langRt = langBtn.GetComponent<RectTransform>();
            langRt.anchorMin = new Vector2(1f, 0.5f);
            langRt.anchorMax = new Vector2(1f, 0.5f);
            langRt.pivot = new Vector2(1f, 0.5f);
            langRt.anchoredPosition = new Vector2(-18f, 0f);
            langRt.sizeDelta = new Vector2(150f, 38f);
            BindLoc(langBtn.GetComponentInChildren<Text>(), "切换: 中文 / EN", "Lang: EN / 中文");

            // Left HUD panel
            RectTransform leftPanel = CreatePanel(canvas.transform, "HudPanel", new Color(0.08f, 0.10f, 0.15f, 0.86f));
            leftPanel.anchorMin = new Vector2(0f, 1f);
            leftPanel.anchorMax = new Vector2(0f, 1f);
            leftPanel.pivot = new Vector2(0f, 1f);
            leftPanel.anchoredPosition = new Vector2(16f, -80f);
            leftPanel.sizeDelta = new Vector2(430f, 220f);

            RectTransform badgeRt = CreatePanel(leftPanel, "HashBadge", new Color(0.14f, 0.54f, 0.34f, 1f));
            badgeRt.anchorMin = new Vector2(0f, 1f);
            badgeRt.anchorMax = new Vector2(1f, 1f);
            badgeRt.pivot = new Vector2(0.5f, 1f);
            badgeRt.sizeDelta = new Vector2(-20f, 36f);
            badgeRt.anchoredPosition = new Vector2(0f, -10f);
            _hashBadgeBg = badgeRt.GetComponent<Image>();
            _hashBadgeText = CreateText(badgeRt, "", 15, Color.white, TextAnchor.MiddleCenter, FontStyle.Bold);
            Stretch(_hashBadgeText.rectTransform, 6f, 6f, 2f, 2f);

            _hudText = CreateText(leftPanel, "", 14, new Color(0.90f, 0.94f, 0.98f), TextAnchor.UpperLeft, FontStyle.Normal);
            Stretch(_hudText.rectTransform, 14f, 14f, 54f, 12f);

            // Bottom control bar + log
            RectTransform bottomPanel = CreatePanel(canvas.transform, "BottomPanel", new Color(0.07f, 0.09f, 0.14f, 0.90f));
            bottomPanel.anchorMin = new Vector2(0f, 0f);
            bottomPanel.anchorMax = new Vector2(1f, 0f);
            bottomPanel.pivot = new Vector2(0.5f, 0f);
            bottomPanel.sizeDelta = new Vector2(0f, 145f);

            RectTransform btnRow = CreatePanel(bottomPanel, "Buttons", new Color(0f, 0f, 0f, 0f));
            btnRow.anchorMin = new Vector2(0f, 1f);
            btnRow.anchorMax = new Vector2(1f, 1f);
            btnRow.pivot = new Vector2(0.5f, 1f);
            btnRow.anchoredPosition = new Vector2(0f, -10f);
            btnRow.sizeDelta = new Vector2(-32f, 40f);
            var hlg = btnRow.gameObject.AddComponent<HorizontalLayoutGroup>();
            hlg.spacing = 10f;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = true;
            hlg.childForceExpandHeight = true;

            Button autoBtn = CreateButton(btnRow, "", new Color(0.20f, 0.52f, 0.40f), () =>
            {
                _autoPilot = !_autoPilot;
                RefreshLocalization();
            });
            _locRefreshers.Add(() =>
            {
                var txt = autoBtn.GetComponentInChildren<Text>();
                if (txt != null)
                {
                    txt.text = _autoPilot
                        ? T("自动演示: 开启 (按 WASD 接管)", "Auto Pilot: ON (WASD to steer)")
                        : T("自动演示: 关闭 (WASD 手动)", "Auto Pilot: OFF (Manual WASD)");
                }
            });

            Button catchBtn = CreateButton(btnRow, "", new Color(0.20f, 0.46f, 0.78f), RunCatchUp100Frames);
            BindLoc(catchBtn.GetComponentInChildren<Text>(), "模拟 100 帧极速追帧", "Simulate 100-Frame Catch-Up");

            Button desyncBtn = CreateButton(btnRow, "", new Color(0.74f, 0.24f, 0.24f), InjectDesync);
            BindLoc(desyncBtn.GetComponentInChildren<Text>(), "注入作弊 (触发 Desync)", "Inject Cheat (Trigger Desync)");

            Button resetBtn = CreateButton(btnRow, "", new Color(0.32f, 0.36f, 0.44f), ResetSimulation);
            BindLoc(resetBtn.GetComponentInChildren<Text>(), "重置帧同步对局", "Reset Match");

            _logText = CreateText(bottomPanel, "", 13, new Color(0.84f, 0.89f, 0.96f), TextAnchor.UpperLeft, FontStyle.Normal);
            Stretch(_logText.rectTransform, 18f, 18f, 58f, 8f);
        }

        private void UpdateHud()
        {
            if (_hudText == null || _simA == null || _simB == null) return;

            ulong hashA = _simA.ComputeStateHash();
            ulong hashB = _simB.ComputeStateHash();
            bool match = !_desyncDetected && hashA == hashB;

            if (_hashBadgeBg != null)
            {
                _hashBadgeBg.color = match ? new Color(0.14f, 0.54f, 0.34f, 1f) : new Color(0.76f, 0.18f, 0.18f, 1f);
            }

            if (_hashBadgeText != null)
            {
                _hashBadgeText.text = match
                    ? T("双端确定性哈希校验: MATCH (比特级一致)", "Dual-Client StateHash: MATCH (Bit-Exact)")
                    : T("双端状态哈希校验: DESYNC 不同步告警!", "Dual-Client StateHash: DESYNC DETECTED!");
            }

            LockstepBody p1 = _simA.World.GetBody(1);
            LockstepBody p2 = _simA.World.GetBody(2);
            _hudText.text = T(
                $"当前逻辑帧: Frame #{_server.CurrentFrameId} (20 Hz)\n" +
                $"客户端 A Hash: 0x{hashA:X16}\n" +
                $"客户端 B Hash: 0x{hashB:X16}\n" +
                $"P1 定点坐标: ({p1.Position.X.ToFloat():F2}, {p1.Position.Z.ToFloat():F2})\n" +
                $"P2 定点坐标: ({p2.Position.X.ToFloat():F2}, {p2.Position.Z.ToFloat():F2})\n" +
                $"操作提示: WASD / 方向键实时控制移动与碰撞",
                $"Logic Frame: Frame #{_server.CurrentFrameId} (20 Hz)\n" +
                $"Client A Hash: 0x{hashA:X16}\n" +
                $"Client B Hash: 0x{hashB:X16}\n" +
                $"P1 Fix64 Pos: ({p1.Position.X.ToFloat():F2}, {p1.Position.Z.ToFloat():F2})\n" +
                $"P2 Fix64 Pos: ({p2.Position.X.ToFloat():F2}, {p2.Position.Z.ToFloat():F2})\n" +
                $"Controls: Use WASD / Arrow Keys to steer & collide");
        }

        private void RefreshLocalization()
        {
            for (int i = 0; i < _locRefreshers.Count; i++)
            {
                _locRefreshers[i]?.Invoke();
            }

            UpdateHud();
        }

        private void AppendLog(string line)
        {
            _logs.Insert(0, $"[{DateTime.Now:HH:mm:ss}] {line}");
            if (_logs.Count > 4) _logs.RemoveAt(_logs.Count - 1);
            if (_logText != null)
            {
                var sb = new StringBuilder();
                for (int i = 0; i < _logs.Count; i++) sb.AppendLine(_logs[i]);
                _logText.text = sb.ToString();
            }
            Debug.Log("[LockstepDemo] " + line);
        }

        private void BindLoc(Text target, string zh, string en)
        {
            _locRefreshers.Add(() =>
            {
                if (target != null) target.text = T(zh, en);
            });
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
            catch
            {
                f = null;
            }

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

            Text txt = CreateText(go.transform, label, 14, Color.white, TextAnchor.MiddleCenter, FontStyle.Bold);
            Stretch(txt.rectTransform, 6f, 6f, 4f, 4f);
            return btn;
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
