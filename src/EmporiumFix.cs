using System;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    // 票 E1-T2（第一处）：EmporiumEntry.Validate 每帧无条件执行
    //     RectTransform component = RenderHandler.current.windowUICanvasObject.GetComponent<RectTransform>();
    //     int num = (int)component.sizeDelta.x; int num2 = (int)component.sizeDelta.y;
    //     if ((num != canvasWidth || num2 != canvasHeight) | force) { ...20+ 个窗口重排... }
    //     canvasWidth = num; canvasHeight = num2;
    // （Assembly-CSharp.decompiled.cs:220637-220685）
    // 稳态下尺寸不变，这一段只花掉一次 GetComponent 与两次 sizeDelta，然后把同样的两个数写回自己。
    //
    // 这里只在「force 为假 且 尺寸与已记录值相同」时整段跳过：
    // 此时原版分支不进入，末尾两句赋值也是把 num/num2 写回它们本来相等的字段，等于什么也没做。
    // 尺寸一旦变化或 force 为真就整个交还原版，重排逻辑一行不碰。
    [HarmonyPatch(typeof(EmporiumEntry), "Validate", new Type[] { typeof(bool) })]
    internal static class PEmporiumValidateSkip
    {
        // 窗口画布的 RectTransform 缓存。原版每帧都 GetComponent 一次；
        // 这里按 GameObject 实例记住上一次取到的组件，实例没换就直接复用。
        // 换人（重建 UI）时自动失效重取，不会拿到已销毁对象的组件。
        static GameObject _canvasObject;
        static RectTransform _rect;

        static RectTransform RectOf(GameObject go)
        {
            if ((object)go == (object)_canvasObject && (object)_rect != null)
            {
                return _rect;
            }
            RectTransform r = go.GetComponent<RectTransform>();
            if ((object)r != null)
            {
                _canvasObject = go;
                _rect = r;
            }
            return r;
        }

        static bool Prefix(EmporiumEntry __instance, bool force)
        {
            if (!Config.EmporiumFixOn) return true;
            if ((object)__instance == null || force) return true;
            // 原版这里会因为 RenderHandler/对象未就绪抛异常走它自己的路径，所以拿不到就交还原版。
            RenderHandler rh = RenderHandler.current;
            if ((object)rh == null) return true;
            GameObject canvasObject = rh.windowUICanvasObject;
            if ((object)canvasObject == null) return true;
            RectTransform rect = RectOf(canvasObject);
            if ((object)rect == null) return true;
            Vector2 size = rect.sizeDelta;
            int num = (int)size.x;
            int num2 = (int)size.y;
            if (num != __instance.canvasWidth || num2 != __instance.canvasHeight) return true;
            return false;
        }
    }

    // 票 E1-T2（第二处）：三个 handler 批量开关方法每帧把 8~9 个处理器逐个 Enable()/Disable()，
    // 而 InputActionHandler.Enable() 的第一件事就是 lastEnabled = true，然后 if (enabled) return false
    // （Assembly-CSharp.decompiled.cs:204229-204246）——已经开着时除了写一个字段什么都不做。
    // 这里先把「已经处于目标状态」的那些跳过，只对真正要切换的调原方法；
    // lastEnabled 仍然每次照写，保持与 Check() 里 lastEnabled/enabled 的对照语义不变。
    internal static class HandlerSwitch
    {
        internal static void Enable(InputActionHandler h)
        {
            if ((object)h == null) return;
            h.lastEnabled = true;
            if (h.enabled) return;
            h.Enable();
        }

        internal static void Disable(InputActionHandler h)
        {
            if ((object)h == null) return;
            h.lastEnabled = false;
            if (!h.enabled) return;
            h.Disable();
        }
    }

    [HarmonyPatch(typeof(EmporiumEntry), "EnableAllHandlers", new Type[] { })]
    internal static class PEmporiumEnableAll
    {
        static bool Prefix()
        {
            if (!Config.EmporiumFixOn) return true;
            HandlerSwitch.Enable(ItemDefaultActivateHandler.current);
            HandlerSwitch.Enable(ItemMouseDoubleClickHandler.current);
            HandlerSwitch.Enable(ItemMouseDragHandler.current);
            HandlerSwitch.Enable(ItemMouseHandler.current);
            HandlerSwitch.Enable(ItemQuickTransferHandler.current);
            HandlerSwitch.Enable(ItemQuickTransferAltHandler.current);
            HandlerSwitch.Enable(ItemSelectHandler.current);
            if ((object)ItemSelectHandler.current != null)
            {
                ItemSelectHandler.current.auto = false;
            }
            HandlerSwitch.Enable(ItemTooltipHandler.current);
            HandlerSwitch.Enable(ItemContextHandler.current);
            return false;
        }
    }

    [HarmonyPatch(typeof(EmporiumEntry), "DisableAllHandlers", new Type[] { })]
    internal static class PEmporiumDisableAll
    {
        static bool Prefix()
        {
            if (!Config.EmporiumFixOn) return true;
            HandlerSwitch.Disable(ItemDefaultActivateHandler.current);
            HandlerSwitch.Disable(ItemMouseDoubleClickHandler.current);
            HandlerSwitch.Disable(ItemMouseDragHandler.current);
            HandlerSwitch.Disable(ItemMouseHandler.current);
            HandlerSwitch.Disable(ItemQuickTransferHandler.current);
            HandlerSwitch.Disable(ItemQuickTransferAltHandler.current);
            HandlerSwitch.Disable(ItemSelectHandler.current);
            HandlerSwitch.Disable(ItemTooltipHandler.current);
            HandlerSwitch.Disable(ItemContextHandler.current);
            return false;
        }
    }

    [HarmonyPatch(typeof(EmporiumEntry), "DisableAllHandlersExceptDrag", new Type[] { })]
    internal static class PEmporiumDisableExceptDrag
    {
        static bool Prefix()
        {
            if (!Config.EmporiumFixOn) return true;
            HandlerSwitch.Disable(ItemDefaultActivateHandler.current);
            HandlerSwitch.Disable(ItemMouseDoubleClickHandler.current);
            HandlerSwitch.Disable(ItemMouseHandler.current);
            HandlerSwitch.Disable(ItemQuickTransferHandler.current);
            HandlerSwitch.Disable(ItemQuickTransferAltHandler.current);
            ItemSelectHandler select = ItemSelectHandler.current;
            if ((object)select != null && !select.IsEquipped)
            {
                HandlerSwitch.Disable(select);
            }
            HandlerSwitch.Disable(ItemTooltipHandler.current);
            HandlerSwitch.Disable(ItemContextHandler.current);
            return false;
        }
    }
}
