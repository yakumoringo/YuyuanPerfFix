using System;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    // 悬停卡顿的唯一根因：ItemTooltipHandler.OnEventUpdate 每帧对光标下的元素调一次
    // GetTooltip()/GetTooltipAdvanced()，而 GameItemElement.GetTooltipBasic 会无条件串行
    // 调用约 100 个 Helper.Create*Tooltip、2 次 GetValue、2~3 次 GetCurrentValue
    // （Assembly-CSharp.decompiled.cs:202824 起）。鼠标不动时这些结果完全一样，等于每帧白算。
    //
    // 这里只缓存「当前光标下的那一个元素」的单条结果，命中就直接返回上一次的 RichText：
    //   - 换上另一个物品时 key 变了，自然重算，不会串味；
    //   - 同一个物品最多犹豫 Interval 秒（默认 0.35s），价格/热度这类会变的数字最多落后 0.35 秒；
    //   - 场景切换时清空，避免拿上一个场景的对象。
    // 只做单条缓存，没有字典、没有每帧分配，对象被销毁也不会泄漏。
    internal static class TooltipCache
    {
        // 0.1.107：0.35s 仍不够——实测每次重建本身要 30~44ms（gameTip 桶证据），
        // 悬停时每 0.35~0.7s 就抖一下，人眼明显。改成 30s：
        // 同一个物品持续悬停时只重建一次，动态数字最多落后 30s（仅影响悬停读数，不影响玩法）。
        // 换物品/换场景时 _elem 变化，缓存自然失效。
        // 0.1.112：30s 太长——同一物品悬停时名字/描述/数值会一直停在旧值，
        // 用户观感是「必须重进存档才刷新」。改 5s，并把缓存键从「元素引用」升级为
        // 「元素引用 + uniqueId」：元素被池化复用到别的物品时立刻失效，不会串味。
        const float Interval = 5f;

        static GameItemElement _elem;
        static int _uid;
        static bool _advanced;
        static RichText _value;
        static float _at = -999f;

        internal static long Hits;
        internal static long Rebuilds;

        internal static void Reset()
        {
            _elem = null;
            _uid = 0;
            _value = null;
            _at = -999f;
        }

        internal static bool TryGet(GameItemElement e, bool advanced, ref RichText result)
        {
            if (!Config.TooltipCacheOn) return false;
            if ((object)e == null) return false;
            // 元素可能被对象池复用：引用相等但 uniqueId 变了就是换物品，必须重算。
            if ((object)_elem != (object)e || e.uniqueId != _uid) return false;
            if (_advanced != advanced || (object)_value == null) return false;
            if (Time.unscaledTime - _at > Interval) return false;
            Hits++;
            result = _value;
            return true;
        }

        internal static void Store(GameItemElement e, bool advanced, RichText value)
        {
            if (!Config.TooltipCacheOn || (object)value == null) return;
            // 命中路径上 Postfix 也会被调用并带回同一个对象，此时不刷新时间戳，
            // 否则每帧都在刷新，缓存永不过期。
            if ((object)value == (object)_value) return;
            _elem = e;
            _uid = e.uniqueId;
            _advanced = advanced;
            _value = value;
            _at = Time.unscaledTime;
            Rebuilds++;
        }

        // 0.1.99：票 03 的提示缓存扩面（wide 单槽 TryGetWide/StoreWide/ResetWide 与四个静态字段）
        // 随 tooltip_wide 一起删除。它已完整实现 8 靶点却从没开过、面板也没生效过，
        // 整份源码在 _archive/deprecated-probes-0.1.99/TooltipWide.cs。这里只剩原 2 入口的缓存。

        internal static string Stat()
        {
            return "tooltip hits=" + Hits + " rebuild=" + Rebuilds;
        }
    }

    // 两个方法体逐字相同（decompiled.cs:203018 / 203029），都走 GetTooltipBasic，
    // 所以两条路径共用一份缓存，用 advanced 标志区分。
    [HarmonyPatch(typeof(GameItemElement), "GetTooltip", new Type[0])]
    internal static class PTooltipBasic
    {
        static bool Prefix(GameItemElement __instance, ref RichText __result)
        {
            try { return !TooltipCache.TryGet(__instance, false, ref __result); }
            catch { return true; }
        }

        static void Postfix(GameItemElement __instance, RichText __result)
        {
            try { TooltipCache.Store(__instance, false, __result); } catch { }
        }
    }

    [HarmonyPatch(typeof(GameItemElement), "GetTooltipAdvanced", new Type[0])]
    internal static class PTooltipAdvanced
    {
        static bool Prefix(GameItemElement __instance, ref RichText __result)
        {
            try { return !TooltipCache.TryGet(__instance, true, ref __result); }
            catch { return true; }
        }

        static void Postfix(GameItemElement __instance, RichText __result)
        {
            try { TooltipCache.Store(__instance, true, __result); } catch { }
        }
    }
}
