using System;
using System.Collections.Generic;
using HarmonyLib;

namespace PerfDoctor
{
    // 原版 GameItem.FindContentTabs 每次都 GetComponentsInChildren 走一遍 contentWindow 子树并新建
    // List；第三方分页模组（多层货架）每 0.25 秒对全店物品逐个调用，5000+ 件物品就是每 0.25 秒
    // 上万次子树遍历，实测能顶到单帧 20 秒。
    //
    // 这里只做「同一物品在极短窗口内复用上一次扫描结果」：窗口 150ms（小于分页模组 250ms 的轮询
    // 间隔），handler 换实例或内容窗口变化立即失效。返回的 List 只被调用方读取，不做原地修改。
    internal static class ContentTabsCache
    {
        private sealed class Entry
        {
            internal object Handler;
            internal object Window;
            internal float Time;
            internal List<MachineryTabs> Result;
        }

        private const float Ttl = 0.15f;
        private static readonly Dictionary<int, Entry> _cache = new Dictionary<int, Entry>(4096);
        private static float _lastSweep = -1f;

        internal static int Hits;
        internal static int Misses;

        private static void Sweep(float now)
        {
            if (now - _lastSweep < 5f)
            {
                return;
            }
            _lastSweep = now;
            List<int> dead = null;
            foreach (KeyValuePair<int, Entry> kv in _cache)
            {
                if (now - kv.Value.Time > 5f)
                {
                    if (dead == null) dead = new List<int>();
                    dead.Add(kv.Key);
                }
            }
            if (dead != null)
            {
                for (int i = 0; i < dead.Count; i++) _cache.Remove(dead[i]);
            }
        }

        internal static void Reset()
        {
            _cache.Clear();
            _lastSweep = -1f;
            Hits = 0;
            Misses = 0;
        }

        internal static void Stat()
        {
            if (Hits + Misses == 0)
            {
                return;
            }
            PerfDoctorMod.Log("tabs cache: hits=" + Hits + " miss=" + Misses +
                " entries=" + _cache.Count);
            Hits = 0;
            Misses = 0;
        }

        [HarmonyPatch(typeof(GameItem), "FindContentTabs")]
        internal static class Patch
        {
            private static bool Prefix(GameItem __instance, ref List<MachineryTabs> __result)
            {
                if (!Config.TabsCacheOn)
                {
                    return true;
                }
                try
                {
                    if ((object)__instance == null)
                    {
                        return true;
                    }
                    PixelWindow window = __instance.contentWindow;
                    object handler = window == null ? null : window.handler;
                    if (handler == null)
                    {
                        return true;
                    }
                    int key = __instance.uniqueId;
                    float now = UnityEngine.Time.unscaledTime;
                    Sweep(now);
                    Entry e;
                    if (_cache.TryGetValue(key, out e) && ReferenceEquals(e.Handler, handler)
                        && ReferenceEquals(e.Window, window) && now - e.Time <= Ttl)
                    {
                        e.Time = now;
                        Hits++;
                        __result = e.Result;
                        return false;
                    }
                    Misses++;
                    return true;
                }
                catch (Exception ex)
                {
                    Config.TabsCacheOn = false;
                    PerfDoctorMod.Log("tabs cache 异常，已永久关闭: " + ex);
                    return true;
                }
            }

            private static void Postfix(GameItem __instance, List<MachineryTabs> __result)
            {
                if (!Config.TabsCacheOn || (object)__instance == null || __result == null)
                {
                    return;
                }
                try
                {
                    PixelWindow window = __instance.contentWindow;
                    object handler = window == null ? null : window.handler;
                    if (handler == null)
                    {
                        return;
                    }
                    _cache[__instance.uniqueId] = new Entry
                    {
                        Handler = handler,
                        Window = window,
                        Time = UnityEngine.Time.unscaledTime,
                        Result = __result
                    };
                }
                catch (Exception ex)
                {
                    Config.TabsCacheOn = false;
                    PerfDoctorMod.Log("tabs cache postfix 异常，已永久关闭: " + ex);
                }
            }
        }
    }
}
