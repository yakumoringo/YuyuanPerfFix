using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PerfDoctor
{
    // 0.13.40：读档进度条（方案 A）。
    //
    // 做什么：只在 PlayerStore.LoadGame（Assembly-CSharp.decompiled.cs:121902）期间显示常驻悬浮层。
    // 开始/结束由 LoadState.cs 的 LoadPhasePatch Prefix/Finalizer 控制；订阅 ModHook.OnGameLoadedInit/
    // Early/Normal/Late（:261310-261316，触发点 :121912/:121934/:121949/:122025）切换阶段。
    // Late 后若存在激活的 GameObject.Find("Interior Expansion loading")（IE SaveLoadPreparation.cs:145
    // 创建、:303-310 销毁），继续显示「扩展模组准备中…」直到该对象连续 2 帧消失。
    //
    // 为什么：读档与扩展模组的逐帧准备都在主线程同步执行，期间原版没有进度提示。本层 sortingOrder=32760
    // 高于 IE 的 32751（IE SaveLoadPreparation.cs:156），blocksRaycasts=false，不拦鼠标与输入。
    //
    // 边界：不改读档逻辑；不引用任何第三方模组类型，字体走原版 ScriptFontSwap（:27440-27552）与
    // TMP_Settings 默认字体兜底；UI 创建/更新失败只记日志并收起，不影响原版读档；只在 LoadGame
    // 触发，新开档与场景转场不显示；180 秒兜底强制收起并记日志。
    //
    // H13（0.13.41）已知限制：PlayerStore.LoadGame（:121902）在主线程同一帧内同步跑完，
    // 期间引擎不渲染任何帧，所以 Init..Late 阶段名与进度条只在状态里更新、玩家看不到；
    // 这些中间阶段要等读档函数返回后的帧（IE 等待的 Extension 阶段）才真正绘制出来，
    // 或者要等某个模组在读档中主动让出帧。方案 A 不改读档流水线，不额外加 yield。
    internal sealed class LoadProgressOverlay : MonoBehaviour
    {
        const int SortingOrder = 32760;
        const float TimeoutSeconds = 180f;
        const float ElapsedRefreshInterval = 0.1f;
        const int IeMissingConfirmFrames = 2;
        const string IeLoadingObjectName = "Interior Expansion loading";
        const float ReferenceWidth = 1920f;
        const float ReferenceHeight = 1080f;
        const float PanelWidth = 600f;
        const float PanelHeight = 144f;
        const float BarWidth = 544f;
        const float BarHeight = 8f;

        enum Stage
        {
            None,
            Init,
            Early,
            Normal,
            Late,
            Extension
        }

        static LoadProgressOverlay _instance;
        static GameObject _host;

        GameObject _canvasRoot;
        TextMeshProUGUI _stageText;
        TextMeshProUGUI _elapsedText;
        RectTransform _fillRect;

        bool _sessionActive;
        bool _uiCreateFailed;
        bool _updateErrorLogged;
        Stage _stage;
        float _startRealtime;
        float _lastElapsedRefresh;
        GameObject _ieOverlay;
        int _ieMissingFrames;

        internal static void Install()
        {
            if (_host != null) return;
            GameObject host = new GameObject("YuyuanPerfFixLoadProgress");
            UnityEngine.Object.DontDestroyOnLoad(host);
            host.hideFlags = HideFlags.HideAndDontSave;
            // H13（0.13.41）：先挂组件再记 _host；AddComponent 抛错时若已把 _host 指到 host，
            // 会被 _host != null 挡住后续重试，同时留下没有组件的空宿主。失败销毁宿主并记日志，
            // 让下一次重试还有机会安装。
            try
            {
                host.AddComponent<LoadProgressOverlay>();
                _host = host;
            }
            catch (Exception e)
            {
                UnityEngine.Object.Destroy(host);
                PerfDoctorMod.Log("load progress overlay: install failed: " + e);
            }
        }

        internal static void Reset()
        {
            LoadProgressOverlay inst = _instance;
            _instance = null;
            if ((object)inst != null)
            {
                inst.Detach();
            }
            if (_host != null)
            {
                UnityEngine.Object.Destroy(_host);
                _host = null;
            }
        }

        internal static void NotifyLoadStart()
        {
            try
            {
                if (_instance == null) return;
                _instance.BeginSession();
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("load progress overlay: start failed: " + e);
            }
        }

        internal static void NotifyLoadEnded()
        {
            try
            {
                if (_instance == null) return;
                _instance.EndMethod();
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("load progress overlay: end failed: " + e);
            }
        }

        internal static void SetEnabled(bool on)
        {
            if (on) return;
            try
            {
                if (_instance == null) return;
                _instance.Finish("setting off");
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("load progress overlay: disable failed: " + e);
            }
        }

        void OnEnable()
        {
            _instance = this;
            ModHook.OnGameLoadedInit += HandleGameLoadedInit;
            ModHook.OnGameLoadedEarly += HandleGameLoadedEarly;
            ModHook.OnGameLoadedNormal += HandleGameLoadedNormal;
            ModHook.OnGameLoadedLate += HandleGameLoadedLate;
        }

        void OnDisable()
        {
            Unsubscribe();
            if (ReferenceEquals(_instance, this)) _instance = null;
            ResetState();
        }

        void OnDestroy()
        {
            if (ReferenceEquals(_instance, this)) _instance = null;
        }

        void Unsubscribe()
        {
            ModHook.OnGameLoadedInit -= HandleGameLoadedInit;
            ModHook.OnGameLoadedEarly -= HandleGameLoadedEarly;
            ModHook.OnGameLoadedNormal -= HandleGameLoadedNormal;
            ModHook.OnGameLoadedLate -= HandleGameLoadedLate;
        }

        void Detach()
        {
            Unsubscribe();
            ResetState();
        }

        void ResetState()
        {
            _sessionActive = false;
            _stage = Stage.None;
            _ieOverlay = null;
            _ieMissingFrames = 0;
            if (_canvasRoot != null)
            {
                _canvasRoot.SetActive(false);
                UnityEngine.Object.Destroy(_canvasRoot);
            }
            _canvasRoot = null;
            _stageText = null;
            _elapsedText = null;
            _fillRect = null;
        }

        void HandleGameLoadedInit()
        {
            Advance(Stage.Init);
        }

        void HandleGameLoadedEarly()
        {
            Advance(Stage.Early);
        }

        void HandleGameLoadedNormal()
        {
            Advance(Stage.Normal);
        }

        void HandleGameLoadedLate()
        {
            Advance(Stage.Late);
        }

        void Advance(Stage stage)
        {
            try
            {
                if (!_sessionActive) return;
                if (stage <= _stage) return;
                SetStage(stage);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("load progress overlay: stage failed: " + e);
            }
        }

        void BeginSession()
        {
            if (!Config.LoadProgressOn)
            {
                Finish("setting off");
                return;
            }
            EnsureUi();
            if (_canvasRoot == null)
            {
                _sessionActive = false;
                return;
            }
            _sessionActive = true;
            _stage = Stage.None;
            _ieOverlay = null;
            _ieMissingFrames = 0;
            _startRealtime = Time.realtimeSinceStartup;
            _lastElapsedRefresh = _startRealtime;
            _canvasRoot.SetActive(true);
            SetStage(Stage.Init);
            UpdateElapsedText(0f);
            PerfDoctorMod.Log("load progress overlay: show");
        }

        void EndMethod()
        {
            if (!_sessionActive) return;
            if (_stage < Stage.Late)
            {
                Finish("load ended before Late");
                return;
            }
            GameObject ieGo = null;
            try
            {
                ieGo = GameObject.Find(IeLoadingObjectName);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("load progress overlay: find IE overlay failed: " + e.Message);
            }
            if (ieGo != null && ieGo.activeInHierarchy)
            {
                _ieOverlay = ieGo;
                _ieMissingFrames = 0;
                SetStage(Stage.Extension);
                return;
            }
            Finish("Late done");
        }

        void Update()
        {
            if (!_sessionActive) return;
            try
            {
                float now = Time.realtimeSinceStartup;
                float elapsed = now - _startRealtime;
                if (elapsed >= TimeoutSeconds)
                {
                    PerfDoctorMod.Log("load progress overlay: 180s timeout, force hide (stage=" + _stage + ", elapsed=" + (elapsed * 1000f).ToString("F0") + " ms)");
                    Finish("timeout");
                    return;
                }
                if (_canvasRoot == null || _stageText == null || _elapsedText == null || _fillRect == null)
                {
                    Finish("ui missing");
                    return;
                }
                if (_stage == Stage.Extension)
                {
                    bool present = _ieOverlay != null && _ieOverlay.activeInHierarchy;
                    if (present)
                    {
                        _ieMissingFrames = 0;
                    }
                    else
                    {
                        _ieMissingFrames++;
                        if (_ieMissingFrames >= IeMissingConfirmFrames)
                        {
                            Finish("IE loading done");
                            return;
                        }
                    }
                }
                if (now - _lastElapsedRefresh >= ElapsedRefreshInterval)
                {
                    _lastElapsedRefresh = now;
                    UpdateElapsedText(elapsed);
                }
            }
            catch (Exception e)
            {
                if (!_updateErrorLogged)
                {
                    _updateErrorLogged = true;
                    PerfDoctorMod.Log("load progress overlay: update failed: " + e);
                }
                Finish("update error");
            }
        }

        void Finish(string reason)
        {
            bool wasActive = _sessionActive;
            float elapsed = wasActive ? (Time.realtimeSinceStartup - _startRealtime) : 0f;
            Stage last = _stage;
            _sessionActive = false;
            _stage = Stage.None;
            _ieOverlay = null;
            _ieMissingFrames = 0;
            HideUi();
            if (wasActive)
            {
                PerfDoctorMod.Log("load progress overlay: hide (" + reason + ", stage=" + last + ", elapsed=" + (elapsed * 1000f).ToString("F0") + " ms)");
            }
        }

        void HideUi()
        {
            try
            {
                if (_canvasRoot != null) _canvasRoot.SetActive(false);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("load progress overlay: hide failed: " + e.Message);
            }
        }

        void SetStage(Stage stage)
        {
            if (stage == _stage) return;
            _stage = stage;
            if (_stageText == null || _fillRect == null) return;
            ApplyText(_stageText, StageName(stage));
            _fillRect.sizeDelta = new Vector2(BarWidth * ProgressOf(stage), 0f);
            PerfDoctorMod.Log("load progress overlay: stage " + stage);
        }

        void UpdateElapsedText(float elapsed)
        {
            if (_elapsedText == null) return;
            _elapsedText.text = "已用 " + elapsed.ToString("F1") + " 秒";
        }

        static string StageName(Stage stage)
        {
            switch (stage)
            {
                case Stage.Init:
                    return "正在读取存档…";
                case Stage.Early:
                    return "正在恢复店铺数据…";
                case Stage.Normal:
                    return "正在加载物品与库存…";
                case Stage.Late:
                    return "正在收尾读档…";
                case Stage.Extension:
                    return "扩展模组准备中…";
                default:
                    return "读档中…";
            }
        }

        static float ProgressOf(Stage stage)
        {
            switch (stage)
            {
                case Stage.Init:
                    return 0.08f;
                case Stage.Early:
                    return 0.28f;
                case Stage.Normal:
                    return 0.55f;
                case Stage.Late:
                    return 0.82f;
                case Stage.Extension:
                    return 0.92f;
                default:
                    return 0f;
            }
        }

        static void ApplyText(TextMeshProUGUI label, string text)
        {
            try
            {
                if (label == null) return;
                if (FontLoader.Instance != null && FontLoader.Instance.simplifiedChineseFont != null)
                {
                    label.font = FontLoader.Instance.simplifiedChineseFont;
                }
                if (label.font == null)
                {
                    label.font = TMP_Settings.defaultFontAsset;
                }
                ScriptFontSwap.Apply(label, text);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("load progress overlay: text apply failed: " + e.Message);
            }
        }

        static void ConfigureText(TextMeshProUGUI label, float fontSize, Color color)
        {
            label.fontSize = fontSize;
            label.color = color;
            label.alignment = TextAlignmentOptions.MidlineLeft;
            label.enableWordWrapping = false;
            label.enableAutoSizing = false;
            label.overflowMode = TextOverflowModes.Overflow;
            label.richText = false;
            label.raycastTarget = false;
            label.margin = Vector4.zero;
        }

        static RectTransform NewTopLeftRect(Transform parent, string name, float x, float y, float width, float height)
        {
            GameObject go = new GameObject(name, typeof(RectTransform));
            RectTransform rect = go.GetComponent<RectTransform>();
            rect.SetParent(parent, false);
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(0f, 1f);
            rect.pivot = new Vector2(0f, 1f);
            rect.anchoredPosition = new Vector2(x, -y);
            rect.sizeDelta = new Vector2(width, height);
            return rect;
        }

        void EnsureUi()
        {
            if (_canvasRoot != null) return;
            if (_uiCreateFailed) return;
            // H13（0.13.41）：rootGo 在 try 外声明，供 catch 回收；rootRect.SetParent(transform, false)
            // 之后 rootGo 已挂到宿主下，若 UI 构建中途抛错，_canvasRoot 还没赋值就是 null，只清引用
            // 会留下失活的半成品层级，并且 _uiCreateFailed=true 让它永久留在场景里。
            GameObject rootGo = null;
            try
            {
                rootGo = new GameObject("YuyuanPerfFixLoadProgressCanvas", typeof(RectTransform));
                rootGo.layer = gameObject.layer;
                rootGo.SetActive(false);
                RectTransform rootRect = rootGo.GetComponent<RectTransform>();
                rootRect.SetParent(transform, false);

                Canvas canvas = rootGo.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = SortingOrder;

                CanvasScaler scaler = rootGo.AddComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(ReferenceWidth, ReferenceHeight);
                scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
                scaler.matchWidthOrHeight = 0.5f;

                CanvasGroup group = rootGo.AddComponent<CanvasGroup>();
                group.interactable = false;
                group.blocksRaycasts = false;

                GameObject panelGo = new GameObject("Panel", typeof(RectTransform));
                RectTransform panelRect = panelGo.GetComponent<RectTransform>();
                panelRect.SetParent(rootRect, false);
                panelRect.anchorMin = new Vector2(0.5f, 0f);
                panelRect.anchorMax = new Vector2(0.5f, 0f);
                panelRect.pivot = new Vector2(0.5f, 0f);
                panelRect.anchoredPosition = new Vector2(0f, 64f);
                panelRect.sizeDelta = new Vector2(PanelWidth, PanelHeight);

                Image background = panelGo.AddComponent<Image>();
                background.color = new Color32(18, 16, 22, 220);
                background.raycastTarget = false;

                RectTransform stageRect = NewTopLeftRect(panelRect, "Stage", 28f, 14f, BarWidth, 42f);
                TextMeshProUGUI stageText = stageRect.gameObject.AddComponent<TextMeshProUGUI>();
                ConfigureText(stageText, 28f, new Color32(238, 223, 193, 255));
                ApplyText(stageText, StageName(Stage.Init));

                RectTransform elapsedRect = NewTopLeftRect(panelRect, "Elapsed", 28f, 58f, BarWidth, 26f);
                TextMeshProUGUI elapsedText = elapsedRect.gameObject.AddComponent<TextMeshProUGUI>();
                ConfigureText(elapsedText, 20f, new Color32(199, 193, 177, 255));
                ApplyText(elapsedText, "已用 0.0 秒");

                RectTransform trackRect = NewTopLeftRect(panelRect, "Track", 28f, 106f, BarWidth, BarHeight);
                Image track = trackRect.gameObject.AddComponent<Image>();
                track.color = new Color32(68, 63, 70, 255);
                track.raycastTarget = false;

                GameObject fillGo = new GameObject("Fill", typeof(RectTransform));
                RectTransform fillRect = fillGo.GetComponent<RectTransform>();
                fillRect.SetParent(trackRect, false);
                fillRect.anchorMin = new Vector2(0f, 0f);
                fillRect.anchorMax = new Vector2(0f, 1f);
                fillRect.pivot = new Vector2(0f, 0.5f);
                fillRect.anchoredPosition = Vector2.zero;
                fillRect.sizeDelta = new Vector2(0f, 0f);
                Image fill = fillGo.AddComponent<Image>();
                fill.color = new Color32(199, 150, 103, 255);
                fill.raycastTarget = false;

                _canvasRoot = rootGo;
                _stageText = stageText;
                _elapsedText = elapsedText;
                _fillRect = fillRect;
            }
            catch (Exception e)
            {
                _uiCreateFailed = true;
                // H13（0.13.41）：销毁已挂出的半成品根节点（Destroy 会连带它下面的 Panel/文字/进度条），
                // 再清空字段引用；_uiCreateFailed 保持 true，避免本实例反复重建失败。
                if (rootGo != null) UnityEngine.Object.Destroy(rootGo);
                _canvasRoot = null;
                _stageText = null;
                _elapsedText = null;
                _fillRect = null;
                PerfDoctorMod.Log("load progress overlay: UI create failed: " + e);
            }
        }
    }
}
