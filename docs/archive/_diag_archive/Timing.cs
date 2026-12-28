using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    internal sealed class Stat
    {
        internal long Ticks;
        internal long Calls;
        internal double MaxMs;
    }

    // 对「每帧 / 每次交互」级别的入口做耗时归因。
    // 只挂低频入口；千万次级别的 IsTag / GetTagReadonly 只计数不逐调用计时（会失真）。
    internal static class Timing
    {
        static readonly Dictionary<string, Stat> Map = new Dictionary<string, Stat>();
        static readonly List<KeyValuePair<string, Stat>> Scratch = new List<KeyValuePair<string, Stat>>();

        internal static long Now() { return Stopwatch.GetTimestamp(); }

        internal static double FrameMs;
        internal static long Frames;
        static long _lastFrameTick;

        internal static void FrameTick()
        {
            long t = Stopwatch.GetTimestamp();
            if (_lastFrameTick != 0L)
            {
                double ms = (t - _lastFrameTick) * 1000.0 / Stopwatch.Frequency;
                if (ms > 0 && ms < 5000) { FrameMs += ms; Frames++; }
            }
            _lastFrameTick = t;
        }

        internal static void Add(string key, long t0)
        {
            if (t0 == 0L) return;
            long d = Stopwatch.GetTimestamp() - t0;
            if (d < 0L) return;
            Stat s;
            if (!Map.TryGetValue(key, out s)) { s = new Stat(); Map[key] = s; }
            s.Ticks += d;
            s.Calls++;
            double ms = d * 1000.0 / Stopwatch.Frequency;
            if (ms > s.MaxMs) s.MaxMs = ms;
        }

        internal static void Reset()
        {
            Map.Clear();
            FrameMs = 0;
            Frames = 0;
            _lastFrameTick = 0L;
        }

        internal static void Report(string tag)
        {
            if (Map.Count == 0)
            {
                PerfDoctorMod.Log(tag + " frame timing: no samples yet");
                return;
            }
            Scratch.Clear();
            foreach (var kv in Map) if (kv.Value.Calls > 0) Scratch.Add(kv);
            Scratch.Sort((a, b) => b.Value.Ticks.CompareTo(a.Value.Ticks));
            double total = 0;
            foreach (var kv in Scratch) total += kv.Value.Ticks * 1000.0 / Stopwatch.Frequency;
            var sb = new StringBuilder(2048);
            sb.Append(tag).Append(" frame timing: tracked=").Append(Scratch.Count)
              .Append(" sum=").Append(total.ToString("F1")).Append("ms");
            if (Frames > 0)
            {
                double wall = FrameMs;
                sb.Append(" | wall=").Append(wall.ToString("F0")).Append("ms over ").Append(Frames)
                  .Append(" frames avg=").Append((wall / Frames).ToString("F1")).Append("ms/frame")
                  .Append(" coverage=").Append((100.0 * total / wall).ToString("F1")).Append('%');
            }
            int i = 0;
            foreach (var kv in Scratch)
            {
                if (i >= 16) break;
                Stat s = kv.Value;
                double ms = s.Ticks * 1000.0 / Stopwatch.Frequency;
                sb.Append("\n  ").Append(ms.ToString("F1")).Append("ms  x").Append(s.Calls)
                  .Append("  max=").Append(s.MaxMs.ToString("F1")).Append("ms  ").Append(kv.Key);
                i++;
            }
            PerfDoctorMod.Log(sb.ToString());
        }
    }

    // 计时骨：Prefix 存时刻，Postfix 落账。全部用编译期 typeof，不出现任何反射调用，
    // 否则 ModScanner 会判定 reflection-external 未声明并拒绝加载（已实测）。
    internal static class T
    {
        internal static void Pre(out long __state) { __state = Timing.Now(); }
    }

    [HarmonyPatch(typeof(EmporiumEntry), "Update")]
    internal static class PTEmporiumUpdate
    {
        static void Prefix(out long __state) { __state = Timing.Now(); }
        static void Postfix(long __state) { Timing.Add("EmporiumEntry.Update", __state); }
    }

    [HarmonyPatch(typeof(EmporiumEntry), "Validate")]
    internal static class PTEmporiumValidate
    {
        static void Prefix(out long __state) { __state = Timing.Now(); }
        static void Postfix(long __state) { Timing.Add("EmporiumEntry.Validate", __state); }
    }

    [HarmonyPatch(typeof(StoreUIManager), "Update")]
    internal static class PTStoreUIUpdate
    {
        static void Prefix(out long __state) { __state = Timing.Now(); }
        static void Postfix(long __state) { Timing.Add("StoreUIManager.Update", __state); }
    }

    [HarmonyPatch(typeof(StoreUIManager), "CheckRaycast")]
    internal static class PTStoreUICheckRaycast
    {
        static void Prefix(out long __state) { __state = Timing.Now(); }
        static void Postfix(long __state) { Timing.Add("StoreUIManager.CheckRaycast", __state); }
    }

    [HarmonyPatch(typeof(StoreClientCounter), "Update")]
    internal static class PTClientCounterUpdate
    {
        static void Prefix(out long __state) { __state = Timing.Now(); }
        static void Postfix(long __state) { Timing.Add("StoreClientCounter.Update", __state); }
    }

    [HarmonyPatch(typeof(StoreCalendar), "Update")]
    internal static class PTStoreCalendarUpdate
    {
        static void Prefix(out long __state) { __state = Timing.Now(); }
        static void Postfix(long __state) { Timing.Add("StoreCalendar.Update", __state); }
    }

    [HarmonyPatch(typeof(InputActionManager), "Update")]
    internal static class PTInputActionUpdate
    {
        static void Prefix(out long __state) { __state = Timing.Now(); }
        static void Postfix(long __state) { Timing.Add("InputActionManager.Update", __state); }
    }

    [HarmonyPatch(typeof(SmoothMouseMovement), "Update")]
    internal static class PTMouseUpdate
    {
        static void Prefix(out long __state) { __state = Timing.Now(); }
        static void Postfix(long __state) { Timing.Add("SmoothMouseMovement.Update", __state); }
    }

    [HarmonyPatch(typeof(UIFamilyLayer), "BringWindowsToFront")]
    internal static class PTUIFamilyBring
    {
        static void Prefix(out long __state) { __state = Timing.Now(); }
        static void Postfix(long __state) { Timing.Add("UIFamilyLayer.BringWindowsToFront", __state); }
    }

    [HarmonyPatch(typeof(GameGridInventory), "Validate")]
    internal static class PTGridValidate
    {
        static void Prefix(out long __state) { __state = Timing.Now(); }
        static void Postfix(long __state) { Timing.Add("GameGridInventory.Validate", __state); }
    }

    [HarmonyPatch(typeof(MachineryPanel), "Validate")]
    internal static class PTMachPanelValidate
    {
        static void Prefix(out long __state) { __state = Timing.Now(); }
        static void Postfix(long __state) { Timing.Add("MachineryPanel.Validate", __state); }
    }

    [HarmonyPatch(typeof(MachineryPanelRow), "Validate")]
    internal static class PTMachRowValidate
    {
        static void Prefix(out long __state) { __state = Timing.Now(); }
        static void Postfix(long __state) { Timing.Add("MachineryPanelRow.Validate", __state); }
    }

    [HarmonyPatch(typeof(GameItemElement), "Validate")]
    internal static class PTItemElementValidate
    {
        static void Prefix(out long __state) { __state = Timing.Now(); }
        static void Postfix(long __state) { Timing.Add("GameItemElement.Validate", __state); }
    }

    [HarmonyPatch(typeof(GameItem), "ValidateShapeState")]
    internal static class PTValidateShapeState
    {
        static void Prefix(out long __state) { __state = Timing.Now(); }
        static void Postfix(long __state) { Timing.Add("GameItem.ValidateShapeState", __state); }
    }

    // 这两个是真正的纳秒级热点，只做「每 4096 次采一次」的抽样耗时，避免插桩本身爆掉。
    [HarmonyPatch(typeof(GameItem), "IsTag", new Type[] { typeof(string) })]
    internal static class PTIsTagSampled
    {
        static long _n;
        static void Prefix(out long __state)
        {
            __state = ((_n++ & 4095L) == 0L) ? Timing.Now() : 0L;
        }
        static void Postfix(long __state)
        {
            if (__state == 0L) return;
            Timing.Add("GameItem.IsTag (1/4096 sample)", __state);
        }
    }
}
