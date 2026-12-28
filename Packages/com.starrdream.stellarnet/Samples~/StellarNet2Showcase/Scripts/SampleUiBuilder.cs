using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace StellarNet.Lite.Samples.Showcase
{
    /// <summary>
    /// 零 TMP 依赖的内置 UGUI 构建工具（100% 使用 UnityEngine.UI.Text，自动加载支持中文与英文的动态系统字体，
    /// 兼容 Unity 2022.3 LTS 至 Unity 6+、URP 与 Built-in 管线，无需导入任何字体包或 Prefab 即可直接运行）。
    /// </summary>
    public static class SampleUiBuilder
    {
        private static Font _cachedFont;

        /// <summary>
        /// 获取支持中文与英文的内置/系统动态字体（优先系统 CJK 字体，回退 Unity 内置 LegacyRuntime/Arial）。
        /// </summary>
        public static Font GetDefaultFont()
        {
            if (_cachedFont != null) return _cachedFont;

            try
            {
                _cachedFont = Font.CreateDynamicFontFromOSFont(
                    new[] { "Microsoft YaHei", "PingFang SC", "Noto Sans CJK SC", "SimHei", "Segoe UI", "Arial" },
                    16);
            }
            catch
            {
                _cachedFont = null;
            }

            if (_cachedFont == null)
            {
                _cachedFont = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            }

            if (_cachedFont == null)
            {
                _cachedFont = Resources.GetBuiltinResource<Font>("Arial.ttf");
            }

            return _cachedFont;
        }

        /// <summary>
        /// 确保场景中存在 EventSystem 与全屏自适应 Canvas。
        /// </summary>
        public static Canvas CreateOverlayCanvas(string name = "StellarNetShowcaseCanvas")
        {
#if UNITY_2023_1_OR_NEWER
            EventSystem existingEs = UnityEngine.Object.FindFirstObjectByType<EventSystem>();
#else
            EventSystem existingEs = UnityEngine.Object.FindObjectOfType<EventSystem>();
#endif
            if (existingEs == null)
            {
                var esGo = new GameObject("EventSystem");
                esGo.AddComponent<EventSystem>();
                esGo.AddComponent<StandaloneInputModule>();
            }

            var canvasGo = new GameObject(name);
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 10;

            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1440f, 900f);
            scaler.matchWidthOrHeight = 0.5f;

            canvasGo.AddComponent<GraphicRaycaster>();
            return canvas;
        }

        public static RectTransform CreatePanel(Transform parent, string name, Color bgColor)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);
            var img = go.GetComponent<Image>();
            img.color = bgColor;
            return go.GetComponent<RectTransform>();
        }

        public static Text CreateText(
            Transform parent,
            string content,
            int fontSize = 15,
            Color? color = null,
            TextAnchor align = TextAnchor.MiddleLeft,
            FontStyle style = FontStyle.Normal)
        {
            var go = new GameObject("Text", typeof(RectTransform), typeof(Text));
            go.transform.SetParent(parent, false);
            var txt = go.GetComponent<Text>();
            txt.font = GetDefaultFont();
            txt.text = content;
            txt.fontSize = fontSize;
            txt.color = color ?? new Color(0.92f, 0.94f, 0.98f);
            txt.alignment = align;
            txt.fontStyle = style;
            txt.horizontalOverflow = HorizontalWrapMode.Wrap;
            txt.verticalOverflow = VerticalWrapMode.Overflow;
            txt.raycastTarget = false;
            return txt;
        }

        public static Button CreateButton(
            Transform parent,
            string label,
            Action onClick,
            Color? bgColor,
            float height,
            float minWidth,
            out Text labelText)
        {
            var go = new GameObject("Button", typeof(RectTransform), typeof(Image), typeof(Button), typeof(LayoutElement));
            go.transform.SetParent(parent, false);

            var le = go.GetComponent<LayoutElement>();
            le.preferredHeight = height;
            le.minWidth = minWidth;

            var img = go.GetComponent<Image>();
            Color normal = bgColor ?? new Color(0.20f, 0.45f, 0.78f);
            img.color = normal;

            var btn = go.GetComponent<Button>();
            ColorBlock cb = btn.colors;
            cb.normalColor = Color.white;
            cb.highlightedColor = new Color(1.12f, 1.12f, 1.12f);
            cb.pressedColor = new Color(0.82f, 0.82f, 0.82f);
            btn.colors = cb;
            btn.onClick.AddListener(() => onClick?.Invoke());

            labelText = CreateText(go.transform, label, 14, Color.white, TextAnchor.MiddleCenter, FontStyle.Bold);
            StretchFill(labelText.rectTransform, 8f, 4f);
            return btn;
        }

        public static InputField CreateInputField(Transform parent, string initialText, float height = 34f)
        {
            var go = new GameObject("InputField", typeof(RectTransform), typeof(Image), typeof(InputField), typeof(LayoutElement));
            go.transform.SetParent(parent, false);

            var le = go.GetComponent<LayoutElement>();
            le.preferredHeight = height;
            le.flexibleWidth = 1f;

            var img = go.GetComponent<Image>();
            img.color = new Color(0.11f, 0.12f, 0.15f);

            Text textComp = CreateText(go.transform, initialText, 14, Color.white, TextAnchor.MiddleLeft);
            textComp.supportRichText = false;
            StretchFill(textComp.rectTransform, 10f, 4f);

            var input = go.GetComponent<InputField>();
            input.textComponent = textComp;
            input.text = initialText;
            return input;
        }

        public static Slider CreateLabeledSlider(
            Transform parent,
            string title,
            float min,
            float max,
            float initial,
            bool wholeNumbers,
            Action<float> onChanged,
            out Text titleLabel)
        {
            var row = new GameObject("SliderRow", typeof(RectTransform), typeof(HorizontalLayoutGroup), typeof(LayoutElement));
            row.transform.SetParent(parent, false);
            var hlg = row.GetComponent<HorizontalLayoutGroup>();
            hlg.spacing = 10f;
            hlg.childAlignment = TextAnchor.MiddleLeft;
            hlg.childControlHeight = true;
            hlg.childControlWidth = true;
            hlg.childForceExpandHeight = false;
            hlg.childForceExpandWidth = false;

            var rowLe = row.GetComponent<LayoutElement>();
            rowLe.preferredHeight = 28f;

            titleLabel = CreateText(row.transform, $"{title}: {initial:0.#}", 13, new Color(0.85f, 0.90f, 0.96f));
            var lblLe = titleLabel.gameObject.AddComponent<LayoutElement>();
            lblLe.preferredWidth = 210f;

            var sliderGo = new GameObject("Slider", typeof(RectTransform), typeof(Slider), typeof(LayoutElement));
            sliderGo.transform.SetParent(row.transform, false);
            var sliderLe = sliderGo.GetComponent<LayoutElement>();
            sliderLe.flexibleWidth = 1f;
            sliderLe.preferredHeight = 20f;

            var bg = CreatePanel(sliderGo.transform, "Background", new Color(0.22f, 0.24f, 0.28f));
            StretchFill(bg, 0f, 6f);

            var fillArea = new GameObject("FillArea", typeof(RectTransform));
            fillArea.transform.SetParent(sliderGo.transform, false);
            StretchFill(fillArea.GetComponent<RectTransform>(), 0f, 6f);
            var fill = CreatePanel(fillArea.transform, "Fill", new Color(0.25f, 0.62f, 0.95f));
            StretchFill(fill, 0f, 0f);

            var handleArea = new GameObject("HandleArea", typeof(RectTransform));
            handleArea.transform.SetParent(sliderGo.transform, false);
            StretchFill(handleArea.GetComponent<RectTransform>(), 0f, 0f);
            var handle = CreatePanel(handleArea.transform, "Handle", Color.white);
            handle.sizeDelta = new Vector2(14f, 20f);

            var slider = sliderGo.GetComponent<Slider>();
            slider.fillRect = fill;
            slider.handleRect = handle;
            slider.minValue = min;
            slider.maxValue = max;
            slider.wholeNumbers = wholeNumbers;
            slider.value = initial;

            Text capturedLabel = titleLabel;
            slider.onValueChanged.AddListener(v =>
            {
                onChanged?.Invoke(v);
            });
            return slider;
        }

        public static void StretchFill(RectTransform rt, float padX = 0f, float padY = 0f)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(padX, padY);
            rt.offsetMax = new Vector2(-padX, -padY);
        }

        /// <summary>
        /// 创建兼容 URP 与 Built-in 渲染管线的纯色材质（避免任何管线下的粉红 Shader 问题）。
        /// </summary>
        public static Material CreateSafeColorMaterial(Color color)
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Lit")
                            ?? Shader.Find("Universal Render Pipeline/Unlit")
                            ?? Shader.Find("Standard")
                            ?? Shader.Find("Sprites/Default");
            var mat = new Material(shader);
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", color);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", color);
            return mat;
        }
    }

    /// <summary>
    /// 负责将 Text 组件绑定到 SampleLoc 键，切换语言时自动刷新文本。
    /// </summary>
    public sealed class LocalizedTextRegistry
    {
        private readonly List<(Text Target, Func<string> Resolver)> _bindings = new List<(Text, Func<string>)>();

        public Text Bind(Text target, string locKey)
        {
            if (target != null)
            {
                _bindings.Add((target, () => SampleLoc.T(locKey)));
                target.text = SampleLoc.T(locKey);
            }

            return target;
        }

        public Text BindDynamic(Text target, Func<string> resolver)
        {
            if (target != null && resolver != null)
            {
                _bindings.Add((target, resolver));
                target.text = resolver();
            }

            return target;
        }

        public void RefreshAll()
        {
            for (int i = 0; i < _bindings.Count; i++)
            {
                var (target, resolver) = _bindings[i];
                if (target != null)
                {
                    target.text = resolver();
                }
            }
        }

        public void Clear() => _bindings.Clear();
    }
}
