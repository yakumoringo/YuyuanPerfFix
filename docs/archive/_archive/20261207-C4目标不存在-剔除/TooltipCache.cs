using System;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    // C4：悬停提示「同一目标隔帧复用」
    //
    // 反编译：反编译/decomp/asm/Assembly-CSharp.decompiled.cs:218741 ItemTooltipHandler.OnEventUpdate
    //   每帧悬停都调 listener.GetTooltip() / GetTooltipAdvanced()（:218769、:218773），
    //   而 GameItem 的两个实现在 :203018 / :203029 每次都走 GetTooltipBasic()（:202824）
    //   重新拼一遍 RichTextBuilder；OverlayHandler.ShowTooltip（:223865）虽然用
    //   richText.QuickEquals(previousRichTextCache) 跳过 SetRichText，但此时文本已经拼完了。
    //   RichText 是不可变对象（:213923 属性全 private set，只有构造器赋值），
    //   复用同一个实例不会改到显示内容。
    //
    // 做法：同一件物品 + 同一 advanced 标记，隔一帧内直接返回上次构建好的 RichText，
    //   第二次仍重建（即每两帧重建一次，30fps 刷新率；显示位置仍由 ShowTooltip 每帧按鼠标刷新）。
    //   目标换人、advanced 变化、跨帧超限、结果为空时即作废；任何异常一律回退原版。
    //   不缓存物品内部数据、不写任何字段，默认关（perf_tooltip_cache）。
    internal static class TooltipCache
    {
        static GameItem _item;
        static bool _advanced;
        static RichText _text;
        static int _frame = -1;

        internal static bool TryServe(GameItem item, bool advanced, out RichText text)
        {
            text = _text;
            if ((object)_text == null) return false;
            if (!ReferenceEquals(_item, item)) return false;
            if (_advanced != advanced) return false;
            int now = Time.frameCount;
            if (now - _frame > 1 || now < _frame) return false;
            return true;
        }

        internal static void Store(GameItem item, bool advanced, RichText text)
        {
            if ((object)text == null) return;
            _item = item;
            _advanced = advanced;
            _text = text;
            _frame = Time.frameCount;
        }

        internal static void Reset()
        {
            _item = null;
            _advanced = false;
            _text = null;
            _frame = -1;
        }
    }

    [HarmonyPatch(typeof(GameItem), "GetTooltip", new Type[0])]
    internal static class TooltipCachePatch
    {
        static bool Prefix(GameItem __instance, ref RichText __result, out bool __state)
        {
            __state = false;
            if (!Config.TooltipCacheOn) return true;
            if ((object)__instance == null) return true;
            try
            {
                RichText text;
                if (!TooltipCache.TryServe(__instance, false, out text)) return true;
                __state = true;
                __result = text;
                return false;
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("tooltip cache: 复用失败，走原版 " + e.Message);
                return true;
            }
        }

        static void Postfix(GameItem __instance, RichText __result, bool __state)
        {
            if (__state) return;
            if (!Config.TooltipCacheOn) return;
            try
            {
                if ((object)__instance == null) return;
                TooltipCache.Store(__instance, false, __result);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("tooltip cache: 缓存失败，忽略 " + e.Message);
            }
        }
    }

    [HarmonyPatch(typeof(GameItem), "GetTooltipAdvanced", new Type[0])]
    internal static class TooltipCacheAdvancedPatch
    {
        static bool Prefix(GameItem __instance, ref RichText __result, out bool __state)
        {
            __state = false;
            if (!Config.TooltipCacheOn) return true;
            if ((object)__instance == null) return true;
            try
            {
                RichText text;
                if (!TooltipCache.TryServe(__instance, true, out text)) return true;
                __state = true;
                __result = text;
                return false;
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("tooltip cache: 复用失败，走原版 " + e.Message);
                return true;
            }
        }

        static void Postfix(GameItem __instance, RichText __result, bool __state)
        {
            if (__state) return;
            if (!Config.TooltipCacheOn) return;
            try
            {
                if ((object)__instance == null) return;
                TooltipCache.Store(__instance, true, __result);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("tooltip cache: 缓存失败，忽略 " + e.Message);
            }
        }
    }
}
