using System;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Scripting;

namespace PerfDoctor
{
    // 临时诊断探针 P0-3：托管堆 / GC 低频采样 + 存档阶段计时。
    // 取证完连同 Config 开关 perf_probe_heap / perf_probe_save / perf_probe_heap_interval_s
    // 与 LateInstallHost/PerfDoctorMod 里的调用一起删除。
    //
    // 现场（Player.log 2026-12-18 场，36,407 行）：
    //   · 托管堆：:20290 1861 MB -> :35680（帧 281,991）3240 MB，约 86 分钟 +1.38 GB 仍在涨；
    //     StallWatchdog 的 managed heap 取自 GC.GetTotalMemory(forceFullCollection:false)（反编译 :257199）。
    //   · 存档停顿：:22218 6.3 s、:26368 5.3 s、:29328 5.3 s、:31013 6.7 s、:33957 8.4 s、:35754 13.6 s；
    //     同场 InteriorExpansion 计时（:35736）：SaveGame=3663.9ms、WriteSlotFile=1682.2ms；
    //     SaveCompact 写档压缩日志 :35734/:35741（写档前缀挂在 PlayerStore.WriteSlotFile，
    //     反编译 :121863，内部走 ES3Writer.Save()）。
    //   · GcTune.cs:10 假设营业后期托管堆稳定在 1.0–1.5 GB，与上面对不上；
    //     GcTune 切片值只在 LateInstallHost 每帧 Tick 里按 Config 写入，日志里没有回收成功/失败回报。
    //
    // 本探针只读、只计时：
    //   · 堆采样：默认每 10 秒一行（最小 5 秒；每帧只做一次浮点比较，无逐帧日志）。
    //     值全部来自 Unity 自带统计，不强制 GC、不改 GC 设置、不 P/Invoke、不读文件；
    //     单轮日志=GC.GetTotalMemory(false)（与 StallWatchdog 同口径）、Profiler 的
    //     MonoUsed/MonoHeap/TotalAllocated/TotalReserved/TotalUnused、GC 计数与增量切片。
    //     本会话最多 360 行（10 秒间隔约 60 分钟），到顶只提示一次。
    //   · 存档计时：每次 SaveGame 结束后打一行，拆成 WriteSlotFile / SaveCompact 写档压缩
    //     （SaveCompact.WritePrefix）/ EncodeSaveItem 合计 / RotateIntoHistory / GenerateData
    //     各段耗时；不改保存内容、不改字段、不改 ES3。
    // 存档日志上限 120 行（超限后只记 >=500ms 的慢存档）。
    internal static class HeapSaveProbe
    {
        internal static bool Installed;
        internal static bool Absent;

        internal static bool Settled
        {
            get
            {
                // 只有存档计时要装补丁；堆采样不装 Harmony 补丁，所以只看 SaveTimingProbeOn。
                if (!Config.SaveTimingProbeOn) return true;
                return Installed || Absent;
            }
        }

        const long MB = 1048576L;
        const int HeapSampleCap = 360;
        const int SaveLogCap = 120;
        const int MinHeapIntervalSec = 5;

        static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        // ---- 堆采样 ----
        static float _nextHeapAt;
        static int _heapSamples;
        static bool _heapCapLogged;
        static long _prevManaged = -1L;
        static int _prevC0;
        static int _prevC1;
        static int _prevC2;

        // ---- 存档计时 ----
        static bool _saveActive;
        static long _saveStart;
        static long _writeStart;
        static long _compactStart;
        static long _encodeItemStart;
        static long _rotateStart;
        static long _previewStart;
        static int _saveLogs;
        static int _saveCompactCalls;
        static int _encodeItemCalls;
        static double _writeSlotMs;
        static double _compactMs;
        static double _encodeItemMs;
        static double _encodeItemMaxMs;
        static double _rotateMs;
        static double _previewMs;

        // 开关切换 / 改间隔时由 Config 调用：从下一次 Tick 起按新间隔重新开始（清计数便于重测）。
        internal static void ResetHeapTimer()
        {
            _nextHeapAt = 0f;
            _heapSamples = 0;
            _heapCapLogged = false;
            _prevManaged = -1L;
            _prevC0 = 0;
            _prevC1 = 0;
            _prevC2 = 0;
        }

        // 每帧由 LateInstallHost.Update 调一次：先做一次时间比较，没到点就立刻返回。
        internal static void Tick()
        {
            if (!Config.HeapProbeOn)
            {
                _nextHeapAt = 0f;
                return;
            }
            float now = Time.unscaledTime;
            if (now < _nextHeapAt) return;
            int interval = Config.HeapIntervalSec;
            if (interval < MinHeapIntervalSec) interval = MinHeapIntervalSec;
            _nextHeapAt = now + interval;
            if (_heapSamples >= HeapSampleCap)
            {
                if (!_heapCapLogged)
                {
                    _heapCapLogged = true;
                    PerfDoctorMod.Log("probe heap: 本会话采样已达上限 " + HeapSampleCap + " 条，不再采样（关掉再打开 perf_probe_heap 可重新开始）");
                }
                return;
            }
            try
            {
                SampleHeap(now);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("probe heap: 采样失败 " + e.GetType().Name + ": " + e.Message);
            }
        }

        private static void SampleHeap(float now)
        {
            _heapSamples++;
            long managed = GC.GetTotalMemory(false);
            long monoUsed = Profiler.GetMonoUsedSizeLong();
            long monoHeap = Profiler.GetMonoHeapSizeLong();
            long totalAlloc = Profiler.GetTotalAllocatedMemoryLong();
            long totalReserved = Profiler.GetTotalReservedMemoryLong();
            long totalUnused = Profiler.GetTotalUnusedReservedMemoryLong();
            bool incremental = GarbageCollector.isIncremental;
            double sliceMs = (double)GarbageCollector.incrementalTimeSliceNanoseconds / 1000000.0;
            int c0 = GC.CollectionCount(0);
            int c1 = GC.CollectionCount(1);
            int c2 = GC.CollectionCount(2);
            double deltaMb = _prevManaged < 0L ? 0.0 : (managed - _prevManaged) / (double)MB;
            PerfDoctorMod.Log("probe heap: #" + _heapSamples + " t=" + now.ToString("F0") + "s f=" + Time.frameCount
                + " managed=" + (managed / MB) + "MB d=" + deltaMb.ToString("F1") + "MB"
                + " monoUsed=" + (monoUsed / MB) + "MB monoHeap=" + (monoHeap / MB) + "MB"
                + " nativeAlloc=" + (totalAlloc / MB) + "MB reserved=" + (totalReserved / MB)
                + "MB unused=" + (totalUnused / MB) + "MB"
                + " inc=" + (incremental ? "on" : "off") + " slice=" + sliceMs.ToString("F1") + "ms"
                + " gc=" + c0 + "/" + c1 + "/" + c2
                + " gcDelta=" + (c0 - _prevC0) + "/" + (c1 - _prevC1) + "/" + (c2 - _prevC2));
            _prevManaged = managed;
            _prevC0 = c0;
            _prevC1 = c1;
            _prevC2 = c2;
        }

        // ---------- 安装 ----------

        internal static void InstallIfNeeded(Harmony h)
        {
            if (Installed || Absent) return;
            // 只开堆采样（probe_heap）时不安装任何存档 Harmony 补丁；存档计时开关打开后才安装。
            if (!Config.SaveTimingProbeOn) return;
            if ((object)h == null) return;

            int ok = 0;
            int missing = 0;

            // PlayerStore.SaveGame（反编译 :121790）：包住整次存盘，优先级 First/Last 让计时覆盖全部前缀后缀。
            try
            {
                MethodInfo target = AccessTools.Method(typeof(PlayerStore), "SaveGame", Type.EmptyTypes);
                MethodInfo pre = AccessTools.Method(typeof(HeapSaveProbe), "SaveGamePrefix");
                MethodInfo post = AccessTools.Method(typeof(HeapSaveProbe), "SaveGamePostfix");
                MethodInfo fin = AccessTools.Method(typeof(HeapSaveProbe), "SaveGameFinalizer");
                if ((object)target == null || (object)pre == null || (object)post == null || (object)fin == null)
                {
                    missing++;
                }
                else
                {
                    HarmonyMethod hp = new HarmonyMethod(pre);
                    hp.priority = Priority.First;
                    HarmonyMethod hq = new HarmonyMethod(post);
                    hq.priority = Priority.Last;
                    // 终结器：原方法抛异常时 Postfix 不跑，由它清掉存盘作用域与各阶段起点并原样返回异常。
                    HarmonyMethod hf = new HarmonyMethod(fin);
                    hf.priority = Priority.Last;
                    h.Patch(target, prefix: hp, postfix: hq, finalizer: hf);
                    ok++;
                }
            }
            catch (Exception e)
            {
                missing++;
                PerfDoctorMod.Log("probe save: SaveGame 补丁失败 " + e.GetType().Name + ": " + e.Message);
            }

            // PlayerStore.WriteSlotFile（反编译 :121863）：ES3 写档本体；SaveCompact 的写档前缀也在它上面。
            try
            {
                MethodInfo target = AccessTools.Method(typeof(PlayerStore), "WriteSlotFile", Type.EmptyTypes);
                MethodInfo pre = AccessTools.Method(typeof(HeapSaveProbe), "WriteSlotFilePrefix");
                MethodInfo post = AccessTools.Method(typeof(HeapSaveProbe), "WriteSlotFilePostfix");
                if ((object)target == null || (object)pre == null || (object)post == null)
                {
                    missing++;
                }
                else
                {
                    HarmonyMethod hp = new HarmonyMethod(pre);
                    hp.priority = Priority.First;
                    HarmonyMethod hq = new HarmonyMethod(post);
                    hq.priority = Priority.Last;
                    h.Patch(target, prefix: hp, postfix: hq);
                    ok++;
                }
            }
            catch (Exception e)
            {
                missing++;
                PerfDoctorMod.Log("probe save: WriteSlotFile 补丁失败 " + e.GetType().Name + ": " + e.Message);
            }

            // SaveCompact.WritePrefix（本模组自己的写档压缩入口）：单独量出 LOC2 编码耗时。
            try
            {
                MethodInfo target = AccessTools.Method(typeof(SaveCompact), "WritePrefix");
                MethodInfo pre = AccessTools.Method(typeof(HeapSaveProbe), "CompactWritePrefixPrefix");
                MethodInfo post = AccessTools.Method(typeof(HeapSaveProbe), "CompactWritePrefixPostfix");
                if ((object)target == null || (object)pre == null || (object)post == null)
                {
                    missing++;
                }
                else
                {
                    HarmonyMethod hp = new HarmonyMethod(pre);
                    hp.priority = Priority.First;
                    HarmonyMethod hq = new HarmonyMethod(post);
                    hq.priority = Priority.Last;
                    h.Patch(target, prefix: hp, postfix: hq);
                    ok++;
                }
            }
            catch (Exception e)
            {
                missing++;
                PerfDoctorMod.Log("probe save: SaveCompact.WritePrefix 补丁失败 " + e.GetType().Name + ": " + e.Message);
            }

            // PlayerStore.EncodeSaveItem（反编译 :121882）：SaveGame 开头 10 次库存 JSON 编码，只记合计/最大。
            try
            {
                MethodInfo target = AccessTools.Method(typeof(PlayerStore), "EncodeSaveItem",
                    new Type[] { typeof(string), typeof(PixelElement), typeof(PixelWindow) });
                MethodInfo pre = AccessTools.Method(typeof(HeapSaveProbe), "EncodeSaveItemPrefix");
                MethodInfo post = AccessTools.Method(typeof(HeapSaveProbe), "EncodeSaveItemPostfix");
                if ((object)target == null || (object)pre == null || (object)post == null)
                {
                    missing++;
                }
                else
                {
                    h.Patch(target, prefix: new HarmonyMethod(pre), postfix: new HarmonyMethod(post));
                    ok++;
                }
            }
            catch (Exception e)
            {
                missing++;
                PerfDoctorMod.Log("probe save: EncodeSaveItem 补丁失败 " + e.GetType().Name + ": " + e.Message);
            }

            // SaveFiles.RotateIntoHistory（反编译 :4971）：旧档移入历史 + 裁历史。
            try
            {
                MethodInfo target = AccessTools.Method(typeof(SaveFiles), "RotateIntoHistory",
                    new Type[] { typeof(int) });
                MethodInfo pre = AccessTools.Method(typeof(HeapSaveProbe), "RotateIntoHistoryPrefix");
                MethodInfo post = AccessTools.Method(typeof(HeapSaveProbe), "RotateIntoHistoryPostfix");
                if ((object)target == null || (object)pre == null || (object)post == null)
                {
                    missing++;
                }
                else
                {
                    h.Patch(target, prefix: new HarmonyMethod(pre), postfix: new HarmonyMethod(post));
                    ok++;
                }
            }
            catch (Exception e)
            {
                missing++;
                PerfDoctorMod.Log("probe save: RotateIntoHistory 补丁失败 " + e.GetType().Name + ": " + e.Message);
            }

            // SavePreviewData.GenerateData（反编译 :5953）：存档预览数据。
            try
            {
                MethodInfo target = AccessTools.Method(typeof(SavePreviewData), "GenerateData", Type.EmptyTypes);
                MethodInfo pre = AccessTools.Method(typeof(HeapSaveProbe), "GenerateDataPrefix");
                MethodInfo post = AccessTools.Method(typeof(HeapSaveProbe), "GenerateDataPostfix");
                if ((object)target == null || (object)pre == null || (object)post == null)
                {
                    missing++;
                }
                else
                {
                    h.Patch(target, prefix: new HarmonyMethod(pre), postfix: new HarmonyMethod(post));
                    ok++;
                }
            }
            catch (Exception e)
            {
                missing++;
                PerfDoctorMod.Log("probe save: GenerateData 补丁失败 " + e.GetType().Name + ": " + e.Message);
            }

            // 一次尝试即定案：缺的可选目标只告警一次，不交 LateInstallHost 每秒重试。
            Installed = true;
            PerfDoctorMod.Log("probe heap/save: 已装 " + ok + " 项" + (missing > 0 ? "，缺席/失败 " + missing + " 项（其余照常计时）" : ""));
        }

        internal static void Reset()
        {
            Installed = false;
            Absent = false;
            _saveActive = false;
            _saveStart = 0L;
            _writeStart = 0L;
            _compactStart = 0L;
            _encodeItemStart = 0L;
            _rotateStart = 0L;
            _previewStart = 0L;
            ResetHeapTimer();
        }

        // ---------- 存档阶段补丁 ----------

        private static void SaveGamePrefix()
        {
            _saveActive = Config.SaveTimingProbeOn;
            _writeSlotMs = 0.0;
            _compactMs = 0.0;
            _saveCompactCalls = 0;
            _encodeItemMs = 0.0;
            _encodeItemMaxMs = 0.0;
            _encodeItemCalls = 0;
            _rotateMs = 0.0;
            _previewMs = 0.0;
            if (!_saveActive) return;
            _saveStart = Stopwatch.GetTimestamp();
        }

        private static void SaveGamePostfix()
        {
            if (!_saveActive) return;
            _saveActive = false;
            double total = (Stopwatch.GetTimestamp() - _saveStart) * MsPerTick;
            if (_saveLogs >= SaveLogCap && total < 500.0) return;
            _saveLogs++;
            PerfDoctorMod.Log("probe save: #" + _saveLogs + " total=" + Fmt(total) + "ms writeSlot=" + Fmt(_writeSlotMs)
                + "ms compact=" + Fmt(_compactMs) + "ms x" + _saveCompactCalls + " encodeItems=" + Fmt(_encodeItemMs)
                + "ms x" + _encodeItemCalls + " max=" + Fmt(_encodeItemMaxMs) + "ms rotate=" + Fmt(_rotateMs)
                + "ms preview=" + Fmt(_previewMs) + "ms frame=" + Time.frameCount
                + " managed=" + (GC.GetTotalMemory(false) / MB) + "MB");
        }

        // 原方法（SaveGame）抛异常时 Postfix 不执行：清掉存盘作用域与所有阶段起点，
        // 避免残留 _saveActive 让之后独立的 WriteSlotFile / RotateIntoHistory 等调用继续被计时。
        // 返回异常本身 = 原样重抛，不改异常类型、消息与堆栈。
        private static Exception SaveGameFinalizer(Exception __exception)
        {
            _saveActive = false;
            _saveStart = 0L;
            _writeStart = 0L;
            _compactStart = 0L;
            _encodeItemStart = 0L;
            _rotateStart = 0L;
            _previewStart = 0L;
            return __exception;
        }

        private static void WriteSlotFilePrefix()
        {
            _writeStart = (_saveActive && Config.SaveTimingProbeOn) ? Stopwatch.GetTimestamp() : 0L;
        }

        private static void WriteSlotFilePostfix()
        {
            if (_writeStart == 0L) return;
            _writeSlotMs = (Stopwatch.GetTimestamp() - _writeStart) * MsPerTick;
            _writeStart = 0L;
        }

        private static void CompactWritePrefixPrefix()
        {
            _compactStart = (_saveActive && Config.SaveTimingProbeOn) ? Stopwatch.GetTimestamp() : 0L;
        }

        private static void CompactWritePrefixPostfix()
        {
            if (_compactStart == 0L) return;
            double ms = (Stopwatch.GetTimestamp() - _compactStart) * MsPerTick;
            _compactStart = 0L;
            _saveCompactCalls++;
            _compactMs += ms;
        }

        private static void EncodeSaveItemPrefix()
        {
            _encodeItemStart = (_saveActive && Config.SaveTimingProbeOn) ? Stopwatch.GetTimestamp() : 0L;
        }

        private static void EncodeSaveItemPostfix()
        {
            if (_encodeItemStart == 0L) return;
            double ms = (Stopwatch.GetTimestamp() - _encodeItemStart) * MsPerTick;
            _encodeItemStart = 0L;
            _encodeItemCalls++;
            _encodeItemMs += ms;
            if (ms > _encodeItemMaxMs) _encodeItemMaxMs = ms;
        }

        private static void RotateIntoHistoryPrefix()
        {
            _rotateStart = (_saveActive && Config.SaveTimingProbeOn) ? Stopwatch.GetTimestamp() : 0L;
        }

        private static void RotateIntoHistoryPostfix()
        {
            if (_rotateStart == 0L) return;
            _rotateMs = (Stopwatch.GetTimestamp() - _rotateStart) * MsPerTick;
            _rotateStart = 0L;
        }

        private static void GenerateDataPrefix()
        {
            _previewStart = (_saveActive && Config.SaveTimingProbeOn) ? Stopwatch.GetTimestamp() : 0L;
        }

        private static void GenerateDataPostfix()
        {
            if (_previewStart == 0L) return;
            _previewMs = (Stopwatch.GetTimestamp() - _previewStart) * MsPerTick;
            _previewStart = 0L;
        }

        private static string Fmt(double ms)
        {
            return ms.ToString("F1");
        }
    }
}
