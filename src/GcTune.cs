using System;
using UnityEngine;
using UnityEngine.Scripting;

namespace PerfDoctor
{
    // GC 增量切片（只动回收节奏，不碰任何游戏逻辑与数值）
    //
    // 依据（2026-12-04 / 12-05 多场 Player.log）：
    //   · 托管堆营业后期稳定在 1.0–1.5 GB，游戏默认 `incremental=True slice=3ms`；
    //   · 慢帧自报 `frameMs=24508 gc=72`、`frameMs=50160.9 gc=136`，
    //     即一帧里跑了几十上百次回收，每次分摊三百毫秒量级；
    //   · 3ms 的切片在一帧几十秒的场面里追不上分配速度，回收做不完 → 堆越顶越高 → 越慢。
    //
    // 0.5.0 曾按「保留系统内存」自动分档（10/12/16/20ms）。
    // 0.7.0 改为玩家直接填一个毫秒值（默认 6ms，1–30ms），不再自动分档：
    //   自动档位会在同一台机器上随内存压力跳档，玩家无法复现也无法 A/B；
    //   填框是单一变量，改完下一帧生效，日志里能直接看到生效值。
    // 关掉开关即回到游戏默认 3ms。
    //
    // 计量口径（全部是 Unity 自己的统计，不碰系统 API、不做 P/Invoke）：
    //   总量   = SystemInfo.systemMemorySize（MB）
    //   游戏占用 = Profiler.GetTotalAllocatedMemoryLong()（原生） + Profiler.GetMonoHeapSizeLong()（托管堆）
    internal static class GcTune
    {
        const long MB = 1048576L;
        const int DefaultMs = 3;      // Unity 默认切片
        const int MinMs = 1;
        const int MaxMs = 30;

        static int _curMs;            // 0 = 还没写过
        static bool _noIncremental;

        internal static void Apply()
        {
            _curMs = 0;
            Tick();
        }

        internal static void Tick()
        {
            try
            {
                if (!GarbageCollector.isIncremental)
                {
                    if (!_noIncremental)
                    {
                        _noIncremental = true;
                    }
                    return;
                }

                int want = Config.GcTuneOn ? Clamp(Config.GcSliceMs) : DefaultMs;
                if (want == _curMs) return;

                ApplySlice(want);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("gc slice failed: " + e.Message);
            }
        }

        static int Clamp(int ms)
        {
            if (ms < MinMs) return MinMs;
            if (ms > MaxMs) return MaxMs;
            return ms;
        }

        static void ApplySlice(int ms)
        {
            ulong ns = (ulong)ms * 1000000UL;
            GarbageCollector.incrementalTimeSliceNanoseconds = ns;
            _curMs = ms;
        }
    }
}
