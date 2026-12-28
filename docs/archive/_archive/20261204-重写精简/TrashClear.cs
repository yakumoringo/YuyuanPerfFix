using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace PerfDoctor
{
    // 票 02 / 03：清空垃圾桶的唯一出口。
    // 按钮与自动清理都只走这里：先判空 -> 调原生清空 -> 写日志。
    // 将来要补数量/估值统计，只改这一个函数。
    internal static class TrashClear
    {
        // 原生清空入口：PlayerStore.ClearTrash()（反编译 :99457）。
        // 它自己会跳过危险废物与保留品，所以这里只需要判「有没有可清的东西」。
        internal static bool PerformClear(string source)
        {
            EmporiumEntry entry = EmporiumEntry.Instance;
            if (entry == null || entry.trashcan == null)
            {
                return false;
            }
            bool hasClearable = HasClearableItem(entry.trashcan);
            if (!hasClearable)
            {
                return false;
            }
            PlayerStore playerStore = PlayerStore.Instance;
            if (playerStore == null)
            {
                return false;
            }
            playerStore.ClearTrash();
            return true;
        }

        // 与 PlayerStore.ClearTrash 的判定口径保持一致：
        // 危险废物（GeneralHelper.IsHazardousWaste :38553）与保留品（PlayerStore.IsKeptInTrash :99479，private）不算「有货」。
        private static bool HasClearableItem(GameItem trashcan)
        {
            List<GameItem> items = GraphUtils.FindAllChildrenType<GameItem>(trashcan);
            for (int i = 0; i < items.Count; i++)
            {
                GameItem item = items[i];
                if (item == null)
                {
                    continue;
                }
                if (GeneralHelper.IsHazardousWaste(item))
                {
                    continue;
                }
                if (IsKeptInTrash(item))
                {
                    continue;
                }
                return true;
            }
            return false;
        }

        private static MethodInfo _isKeptInTrash;
        private static bool _isKeptInTrashMissing;

        private static bool IsKeptInTrash(GameItem item)
        {
            if (_isKeptInTrashMissing)
            {
                return false;
            }
            if (_isKeptInTrash == null)
            {
                _isKeptInTrash = AccessTools.Method(typeof(PlayerStore), "IsKeptInTrash", new Type[] { typeof(GameItem) });
                if (_isKeptInTrash == null)
                {
                    _isKeptInTrashMissing = true;
                    return false;
                }
            }
            try
            {
                object result = _isKeptInTrash.Invoke(null, new object[] { item });
                if (result is bool kept)
                {
                    return kept;
                }
            }
            catch (Exception ex)
            {
                _isKeptInTrashMissing = true;
                PerfDoctorMod.Log("保留品判定不可用，按非保留处理：" + ex.Message);
            }
            return false;
        }
    }

    // 票 03：按真实时间自动清空。
    // 计时基准是 Time.unscaledTime（与游戏暂停/加速无关），复用 Throttle 的口径。
    // 空桶整轮跳过：PerformClear 返回 false 时不写日志、不弹窗、不做任何界面动作。
    internal static class TrashAutoClear
    {
        private const int MinIntervalSec = 30;
        private const int MaxIntervalSec = 3600;

        private static bool _scheduled;
        private static float _nextAt;
        private static int _plannedInterval;

        internal static void Tick()
        {
            if (!Config.TrashAutoClearOn)
            {
                // 关掉即停：清零调度状态，重新打开时从这一刻重新计时。
                _scheduled = false;
                return;
            }
            int interval = Config.TrashAutoIntervalSec;
            if (interval < MinIntervalSec)
            {
                interval = MinIntervalSec;
            }
            else if (interval > MaxIntervalSec)
            {
                interval = MaxIntervalSec;
            }
            float now = Time.unscaledTime;
            if (!_scheduled || _plannedInterval != interval)
            {
                _scheduled = true;
                _plannedInterval = interval;
                _nextAt = now + (float)interval;
                return;
            }
            if (now < _nextAt)
            {
                return;
            }
            // 正常一次轮询的跨度只有一帧；超时超过一整个间隔说明中间宿主停了
            // （离开店面等），这一轮直接跳过，不在回来时突击补清。
            float lateBy = now - _nextAt;
            // 先排下一轮再清，避免清空过程中抛异常导致每帧重复触发。
            _nextAt = now + (float)interval;
            if (lateBy > (float)interval)
            {
                return;
            }
            TrashClear.PerformClear("自动");
        }
    }

    // 票 03：自动清理的每帧驱动。
    // 挂在 EmporiumEntry.Update 上：垃圾桶只在店面存在，这条路径不需要额外的常驻宿主对象。
    [HarmonyPatch(typeof(EmporiumEntry), "Update")]
    internal static class PEmporiumUpdateTrashAuto
    {
        private static void Postfix()
        {
            TrashAutoClear.Tick();
        }
    }

    // 票 02：垃圾桶上方的紫色按钮。
    // 挂点选在桌面布局方法之后（EmporiumEntry.Validate(bool)）。该布局会被既有补丁整段跳过，
    // 但 Harmony 的 Prefix 返回 false 时 Postfix 仍会执行，正好用来补建/补位。
    [HarmonyPatch(typeof(EmporiumEntry), "Validate", new Type[] { typeof(bool) })]
    internal static class PEmporiumValidateTrashButton
    {
        private const float ButtonWidth = 96f;
        private const float ButtonHeight = 28f;
        private const float Gap = 6f;
        private const float LabelFontSize = 14f;

        private static readonly Color32 ButtonPurple = new Color32(138, 79, 216, 255);
        private static readonly Color32 LabelWhite = new Color32(255, 255, 255, 255);

        private const string ConfirmText = "确定清空垃圾桶？清理后不可恢复。";
        private const string DoneText = "已清空垃圾桶。";
        private const string EmptyText = "垃圾桶已经是空的。";

        private static GameObject _button;
        private static Sprite _buttonSprite;
        private static bool _createFailureLogged;

        // 布局方法每帧都会被调用（EmporiumEntry.Update :220561 的 Validate(force:false)），
        // 所以这里必须便宜：尺寸与父节点都没变就直接 return，不做任何查找。
        private static PixelWindow _placedWindow;
        private static RectTransform _placedParent;
        private static int _placedWidth = -1;
        private static bool _raycasterReady;

        private static void Postfix()
        {
            if (!Config.TrashClearButtonOn)
            {
                if (_button != null)
                {
                    DestroyButton();
                }
                return;
            }
            EmporiumEntry entry = EmporiumEntry.Instance;
            if (entry == null)
            {
                return;
            }
            PixelWindow window = entry.trashInvWindow;
            if (window == null || window.handler == null)
            {
                return;
            }
            RectTransform parentRect = window.handler.rectTransform;
            if (parentRect == null)
            {
                return;
            }
            if (_button != null && _raycasterReady && _placedWindow == window && _placedParent == parentRect && _placedWidth == window.widthPixels)
            {
                return;
            }
            if (!_raycasterReady)
            {
                _raycasterReady = EnsureCanvasRaycaster(parentRect);
            }
            if (_button == null)
            {
                CreateButton(parentRect);
            }
            else if (_button.transform.parent != parentRect)
            {
                _button.transform.SetParent(parentRect, false);
            }
            PlaceButton(window, parentRect);
            _placedWindow = window;
            _placedParent = parentRect;
            _placedWidth = window.widthPixels;
        }

        private static void DestroyButton()
        {
            if (_button == null)
            {
                return;
            }
            UnityEngine.Object.Destroy(_button);
            _button = null;
        }

        // 返回 true 表示「画布已经有射线组件了，不用再查」，避免每帧 GetComponent。
        private static bool EnsureCanvasRaycaster(RectTransform node)
        {
            Canvas canvas = node.GetComponentInParent<Canvas>();
            if (canvas == null)
            {
                return false;
            }
            Canvas root = canvas.rootCanvas;
            if (root == null)
            {
                return false;
            }
            if (root.GetComponent<GraphicRaycaster>() != null)
            {
                return true;
            }
            root.gameObject.AddComponent<GraphicRaycaster>();
            return true;
        }

        private static void CreateButton(RectTransform parentRect)
        {
            try
            {
                GameObject go = new GameObject("YuyuanTrashClearButton", typeof(RectTransform));
                RectTransform rect = go.GetComponent<RectTransform>();
                rect.SetParent(parentRect, false);
                Image image = go.AddComponent<Image>();
                image.sprite = GetButtonSprite();
                image.type = Image.Type.Simple;
                image.raycastTarget = true;
                Button button = go.AddComponent<Button>();
                button.targetGraphic = image;
                button.onClick.AddListener(new UnityEngine.Events.UnityAction(OnButtonClick));
                // 挂一个 StoreUI：StoreUIManager 的射线判定只认 GetComponentInParent<StoreUI>()，
                // 这样鼠标停在按钮上时 hoveringStoreUI 为真，不会被 item 级鼠标处理器抢走。
                // isPaperUI / identifier 必须留空，否则 OnEnable/OnDisable 会改 sibling 顺序并触发 CloseUI。
                StoreUI storeUI = go.AddComponent<StoreUI>();
                storeUI.isPaperUI = false;
                storeUI.identifier = null;
                // 父节点是窗口的 TreeNodeRender，它实现了整套拖拽接口。不在按钮上拦一道的话，
                // 按下按钮时轻微移动就会变成拖窗口，而且拖拽一旦开始点击事件就不再触发。
                go.AddComponent<TrashClearDragBlocker>();

                GameObject labelGo = new GameObject("Label", typeof(RectTransform));
                RectTransform labelRect = labelGo.GetComponent<RectTransform>();
                labelRect.SetParent(rect, false);
                labelRect.anchorMin = Vector2.zero;
                labelRect.anchorMax = Vector2.one;
                labelRect.offsetMin = Vector2.zero;
                labelRect.offsetMax = Vector2.zero;
                TextMeshProUGUI label = labelGo.AddComponent<TextMeshProUGUI>();
                label.fontSize = LabelFontSize;
                label.color = LabelWhite;
                label.alignment = TextAlignmentOptions.Center;
                label.verticalAlignment = VerticalAlignmentOptions.Middle;
                label.enableWordWrapping = false;
                label.enableAutoSizing = false;
                label.overflowMode = TextOverflowModes.Overflow;
                label.raycastTarget = false;
                label.richText = false;
                // 中文必须走 ScriptFontSwap，直接写 text 会缺字。
                ScriptFontSwap.Apply(label, "清空垃圾桶");

                _button = go;
            }
            catch (Exception ex)
            {
                if (!_createFailureLogged)
                {
                    _createFailureLogged = true;
                    PerfDoctorMod.Log("清空垃圾桶按钮创建失败：" + ex.Message);
                }
            }
        }

        // 垃圾桶窗口是左上角原点、y 向下为负的坐标系。
        // 按钮锚在窗口左上角之外的正 y 方向，也就是视觉上的「窗口上方」。
        private static void PlaceButton(PixelWindow window, RectTransform parentRect)
        {
            if (_button == null)
            {
                return;
            }
            RectTransform rect = _button.GetComponent<RectTransform>();
            if (rect == null)
            {
                return;
            }
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(0f, 1f);
            rect.pivot = new Vector2(0f, 1f);
            rect.sizeDelta = new Vector2(ButtonWidth, ButtonHeight);
            rect.localScale = Vector3.one;
            float x = ((float)window.widthPixels - ButtonWidth) / 2f;
            if (x < 0f)
            {
                x = 0f;
            }
            rect.anchoredPosition = new Vector2(x, Gap);
        }

        private static Sprite GetButtonSprite()
        {
            if (_buttonSprite != null)
            {
                return _buttonSprite;
            }
            Texture2D texture = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            texture.SetPixel(0, 0, ButtonPurple);
            texture.Apply();
            texture.hideFlags = HideFlags.HideAndDontSave;
            _buttonSprite = Sprite.Create(texture, new Rect(0f, 0f, 1f, 1f), new Vector2(0.5f, 0.5f), 100f);
            _buttonSprite.hideFlags = HideFlags.HideAndDontSave;
            return _buttonSprite;
        }

        private static void OnButtonClick()
        {
            try
            {
                ConfirmPanelUIManager panel = GetConfirmPanel();
                if (panel == null)
                {
                    Notify(ConfirmText);
                    return;
                }
                panel.OpenPanel(ConfirmText, DoClear, null, false);
            }
            catch (Exception ex)
            {
                PerfDoctorMod.Log("清空垃圾桶按钮点击异常：" + ex.Message);
            }
        }

        private static void DoClear()
        {
            try
            {
                if (TrashClear.PerformClear("手动"))
                {
                    Notify(DoneText);
                }
                else
                {
                    Notify(EmptyText);
                }
            }
            catch (Exception ex)
            {
                PerfDoctorMod.Log("清空垃圾桶执行异常：" + ex.Message);
            }
        }

        private static ConfirmPanelUIManager GetConfirmPanel()
        {
            MainMenuUIController menu = MainMenuUIController.Instance;
            if (menu == null)
            {
                return null;
            }
            return menu.confirmPanelUIManager;
        }

        private static void Notify(string body)
        {
            ConfirmPanelUIManager panel = GetConfirmPanel();
            if (panel != null)
            {
                panel.OpenPanel(body, null, null, true);
                return;
            }
            OverlayHandler handler = OverlayHandler.current;
            if (handler == null)
            {
                return;
            }
            handler.ShowConfirmation("芋圆性能修复补丁", new RichTextBuilder().Add(body).Build(), null, null, canYes: true, showYes: false, yes: "知道了");
        }
    }

    // 把拖拽事件截停在按钮上，不让它冒泡到垃圾桶窗口的 TreeNodeRender。
    internal sealed class TrashClearDragBlocker : MonoBehaviour, IBeginDragHandler, IDragHandler, IEndDragHandler
    {
        public void OnBeginDrag(PointerEventData eventData)
        {
        }

        public void OnDrag(PointerEventData eventData)
        {
        }

        public void OnEndDrag(PointerEventData eventData)
        {
        }
    }
}
