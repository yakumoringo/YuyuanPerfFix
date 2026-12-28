using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;

namespace PerfDoctor
{
    // 0.5.1：两条只读的「慢路径记账」。
    //
    // 背景（2026-12-05 09:56 场实测）：
    //   营业期 5 次 5–11 秒停顿全部紧贴 `visitor arrived`，堆同时到 1.2–1.5GB；
    //   每个顾客到店固定跑「深空前线 chibi / 星湾屠夫 Ending / DSP 诊断 / 议价特性 ×3 /
    //   电话簿分组 / 柜台报告」这一串后置，但没有任何一项被单独测出秒级耗时。
    //
    // 所以这里只做一件事：给两个「顾客路径上的汇聚点」加 200ms 阈值计时。
    //   · EmporiumEntry.Update     —— 每帧唯一会走全店遍历的原版入口
    //   · PlayerStore.GetNextClient —— 顾客真正进店的唯一入口
    // 只有单次 ≥200ms 才打一行，正常帧一行不打（不是逐帧采样，不建列表，不挂钩子以外的任何东西）。
    //
    // 读档的 19.9 秒 OnGameLoadedLate 同理由第三条接管：只在读档那一次给每个
    // 模组回调单独计时，事后打一行汇总，其它时间完全不介入。

    internal static class SlowPath
    {
        internal const double ThresholdMs = 200.0;

        internal static void Report(string where, double ms, long frameBefore)
        {
            if (ms < ThresholdMs)
                return;
            PerfDoctorMod.Log("慢路径 " + where + " " + ms.ToString("F0") + "ms 帧=" + frameBefore +
                " 堆=" + (GC.GetTotalMemory(false) / (1024 * 1024)) + "MB");
        }
    }

    // EmporiumEntry.Update（Assembly-CSharp.decompiled.cs:220559 附近的 private void Update()）。
    // 每帧 Validate + 八个 handler 开关 + 每秒全店遍历，是营业稳态唯一的原版汇聚点。
    // 注意：帧号必须存在静态字段里。Harmony 会把 `__` 前缀的参数名当作「按名取实参」解析
    // （__instance / __result / __state / __args / ___field 之外的自造名没有对应实参），
    // 0.5.1 曾用 `out int __frame` 导致整包在加载期抛
    // "Parameter __frame does not contain a valid index"、running=False。
    [HarmonyPatch(typeof(EmporiumEntry), "Update", new Type[0])]
    internal static class EmporiumUpdateTimerPatch
    {
        internal static int Frame;

        static void Prefix(out long __state)
        {
            __state = 0L;
            if (!Config.SlowPathOn)
                return;
            Frame = UnityEngine.Time.frameCount;
            __state = Stopwatch.GetTimestamp();
        }

        static void Postfix(long __state)
        {
            if (__state == 0L)
                return;
            double ms = LoadTick.Ms(__state);
            SlowPath.Report("EmporiumEntry.Update", ms, Frame);
        }
    }

    // PlayerStore.GetNextClient（Assembly-CSharp.decompiled.cs:98798）。
    // 顾客进店的唯一入口：取精灵、出队、记账、建客户端实例，全部在这一帧完成。
    [HarmonyPatch(typeof(PlayerStore), "GetNextClient", new Type[0])]
    internal static class NextClientTimerPatch
    {
        internal static int Frame;

        static void Prefix(out long __state)
        {
            __state = 0L;
            if (!Config.SlowPathOn)
                return;
            Frame = UnityEngine.Time.frameCount;
            __state = Stopwatch.GetTimestamp();
        }

        static void Postfix(long __state)
        {
            if (__state == 0L)
                return;
            double ms = LoadTick.Ms(__state);
            SlowPath.Report("PlayerStore.GetNextClient", ms, Frame);
        }
    }

    // 读档回调逐 handler 计时（0.5.1）。
    //
    // ModHook.FireOnGameLoadedLate（:233689）只是 SafeInvoke("OnGameLoadedLate", OnGameLoadedLate)，
    // 而 SafeInvoke（:233542）对整串委托只做一次循环，外面看不到每个模组各自花了多久。
    // 唯一不碰其它模组的办法是：在这一枪之前把事件上的每个委托包一层计时壳，打完立刻装回原样。
    // 计时壳只是「记时间 + 调原来那个委托」，不改参数、不改顺序、不改返回值。
    internal static class LoadLateProbe
    {
        internal static bool Active;
        internal static long WallStart;
        internal static int Wrapped;
        internal static double SumMs;
        internal static int SlowCount;

        internal static readonly List<KeyValuePair<double, string>> Rows =
            new List<KeyValuePair<double, string>>();

        internal static Action Original;

        internal static void Begin()
        {
            Active = true;
            WallStart = Stopwatch.GetTimestamp();
            SumMs = 0.0;
            SlowCount = 0;
            Wrapped = 0;
            Rows.Clear();
            Original = null;

            FieldInfo field = AccessTools.Field(typeof(ModHook), "OnGameLoadedLate");
            if (field == null)
                return;
            Action current = field.GetValue(null) as Action;
            if (current == null)
                return;

            Delegate[] list = current.GetInvocationList();
            Action combined = null;
            for (int i = 0; i < list.Length; i++)
            {
                Action inner = list[i] as Action;
                if (inner == null)
                    continue;
                combined += MakeWrapper(inner);
                Wrapped++;
            }
            if (Wrapped == 0)
                return;

            // 记下原串，打完装回去：净效果等于这一枪只多了一层计时，事后无残留。
            Original = current;
            field.SetValue(null, combined);
        }

        internal static void End()
        {
            if (!Active)
                return;
            Active = false;

            FieldInfo field = AccessTools.Field(typeof(ModHook), "OnGameLoadedLate");
            if (field != null && Original != null)
                field.SetValue(null, Original);
            Original = null;

            if (Wrapped == 0)
                return;

            double wall = LoadTick.Ms(WallStart);
            Rows.Sort((a, b) => b.Key.CompareTo(a.Key));
            string top = "";
            for (int i = 0; i < Rows.Count && i < 5; i++)
                top += (i == 0 ? "" : " | ") + Rows[i].Value + " " + Rows[i].Key.ToString("F0") + "ms";

            PerfDoctorMod.Log("读档: OnGameLoadedLate 逐 handler 墙钟=" + wall.ToString("F0") +
                "ms 已计时=" + SumMs.ToString("F0") + "ms handlers=" + Wrapped +
                " ≥50ms 的有 " + SlowCount + " 个" + (top.Length > 0 ? " 最慢: " + top : ""));
        }

        static Action MakeWrapper(Action inner)
        {
            string name = NameOf(inner);
            return delegate
            {
                long t0 = Stopwatch.GetTimestamp();
                try
                {
                    inner();
                }
                catch (Exception e)
                {
                    // SafeInvoke 原本会记一条并继续；这里照旧继续，只把归属留在原委托名下。
                    PerfDoctorMod.Log("读档: handler 异常 " + name + " " + e.GetType().Name + ": " + e.Message);
                }
                double ms = LoadTick.Ms(t0);
                SumMs += ms;
                if (ms < 50.0)
                    return;
                SlowCount++;
                Rows.Add(new KeyValuePair<double, string>(ms, name));
                if (SlowCount <= 30)
                    PerfDoctorMod.Log("读档: handler " + name + " " + ms.ToString("F0") + "ms");
            };
        }

        static string NameOf(Action a)
        {
            MethodInfo m = a.Method;
            string type = m.DeclaringType == null ? "?" : m.DeclaringType.Name;
            return type + "." + m.Name;
        }
    }

    [HarmonyPatch(typeof(ModHook), "FireOnGameLoadedLate", new Type[0])]
    internal static class LoadLateProbePatch
    {
        static void Prefix()
        {
            if (!Config.LoadHandlerOn)
                return;
            try
            {
                LoadLateProbe.Begin();
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("读档: handler 计时安装失败 " + e.GetType().Name + ": " + e.Message);
            }
        }

        static void Postfix()
        {
            try
            {
                LoadLateProbe.End();
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("读档: handler 计时收尾失败 " + e.GetType().Name + ": " + e.Message);
            }
        }
    }
}
