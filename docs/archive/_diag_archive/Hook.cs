using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace PerfDoctor
{
    // 调用方归因：按「直接调用者」聚合，而不是完整 8 帧签名。
    // 原因：上一版按完整签名聚合，60 条上限被加载期造物品的徽章链迅速填满，
    // 且同一调用者因上层路径不同被拆成多条，导致 top10 加起来只占样本 9%，
    // 真正的稳态大头被挤到排名 11 以后看不见。
    internal static class Attr
    {
        internal const int Every = 2000;
        internal const int MaxCallers = 240;
        internal const int MaxChains = 240;
        internal const int ChainDepth = 3;

        internal static long IsTagCalls;
        internal static long GetTagCalls;
        internal static long CloneCalls;
        internal static long Samples;

        static readonly Dictionary<string, long> Callers = new Dictionary<string, long>();
        static readonly Dictionary<string, long> Chains = new Dictionary<string, long>();
        static long _budget = Every;
        static bool _busy;

        internal static void Note(string kind)
        {
            if (--_budget > 0) return;
            _budget = Every;
            if (_busy) return;
            _busy = true;
            try { Capture(kind); } catch { } finally { _busy = false; }
        }

        static bool Skip(string full)
        {
            return full.StartsWith("PerfDoctor.", StringComparison.Ordinal)
                || full.StartsWith("HarmonyLib.", StringComparison.Ordinal)
                || full.StartsWith("MonoMod.", StringComparison.Ordinal)
                || full.StartsWith("System.", StringComparison.Ordinal);
        }

        static void Capture(string kind)
        {
            var st = new StackTrace(1, false);
            int n = st.FrameCount;
            string c1 = null, c2 = null, c3 = null;
            for (int i = 0; i < n; i++)
            {
                MethodBase mb;
                try { mb = st.GetFrame(i)?.GetMethod(); } catch { continue; }
                if (mb == null) continue;
                var t = mb.DeclaringType;
                if (t == null) continue;
                string full = t.FullName ?? t.Name;
                if (Skip(full)) continue;
                string name = t.Name + "." + mb.Name;
                if (c1 == null) c1 = name;
                else if (c2 == null) c2 = name;
                else { c3 = name; break; }
            }
            if (c1 == null) return;
            Samples++;
            Bump(Callers, kind + "|" + c1, MaxCallers);
            string chain = c2 == null ? c1 : c1 + " < " + c2;
            if (c3 != null) chain += " < " + c3;
            Bump(Chains, kind + "|" + chain, MaxChains);
        }

        static void Bump(Dictionary<string, long> map, string key, int cap)
        {
            long c;
            if (map.TryGetValue(key, out c)) { map[key] = c + 1; return; }
            if (map.Count < cap) map[key] = 1;
        }

        static string Top(Dictionary<string, long> map, int take)
        {
            var list = new List<KeyValuePair<string, long>>(map);
            list.Sort((a, b) => b.Value.CompareTo(a.Value));
            var sb = new StringBuilder(3072);
            int i = 0;
            foreach (var kv in list)
            {
                if (i >= take) break;
                double pct = Samples > 0 ? 100.0 * kv.Value / Samples : 0;
                sb.Append("\n  ").Append(kv.Value).Append("x ").Append(pct.ToString("F1")).Append("%  ").Append(kv.Key);
                i++;
            }
            return sb.ToString();
        }

        internal static void Report()
        {
            PerfDoctorMod.Log("calls IsTag=" + IsTagCalls + " GetTagReadonly=" + GetTagCalls +
                " TagState.Clone=" + CloneCalls + " | GetTag fastpath hit=" + Tags.Hits + " miss=" + Tags.Misses);
            if (Samples == 0) return;
            PerfDoctorMod.Log("callers (direct, " + Samples + " samples):" + Top(Callers, 22));
            PerfDoctorMod.Log("chains:" + Top(Chains, 10));
            Reset();
        }

        internal static void Reset()
        {
            Callers.Clear();
            Chains.Clear();
            Samples = 0;
        }
    }

    [HarmonyPatch(typeof(GameItem), "IsTag", new Type[] { typeof(string) })]
    internal static class PIsTag
    {
        static bool Prefix() { Attr.IsTagCalls++; Attr.Note("IsTag"); return true; }
    }

    [HarmonyPatch(typeof(GameItem), "GetTagReadonly", new Type[] { typeof(string) })]
    internal static class PGetTagReadonly
    {
        static bool Prefix() { Attr.GetTagCalls++; Attr.Note("GetTagReadonly"); return true; }
    }

    [HarmonyPatch(typeof(TagState), "Clone", new Type[0])]
    internal static class PClone
    {
        static bool Prefix() { Attr.CloneCalls++; return true; }
    }

    [HarmonyPatch(typeof(EmporiumEntry), "Update")]
    internal static class PFrame
    {
        static float _next = 45f;
        static void Postfix()
        {
            float t = Time.unscaledTime;
            try { Timing.FrameTick(); } catch { }
            if (t < _next) return;
            _next = t + 45f;
            try { Timing.Report("perf"); } catch { }
            try { Timing.Reset(); } catch { }
            try { Attr.Report(); } catch { }
        }
    }
}
