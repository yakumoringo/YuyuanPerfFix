using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    // 临时诊断探针 P0-2：设置窗口（customui game_options）卡顿取证。
    // 取证完连同 Config 开关 perf_probe_game_options 与 LateInstallHost/PerfDoctorMod 里的调用一起删除。
    //
    // 现场（Player.log 2026-12-18 场，36,407 行）：
    //   · :23440 21:12:02.933 面包屑 customui game_options（CustomUIManager.CreateWindow 的
    //     StallWatchdog.Crumb，反编译 Assembly-CSharp.decompiled.cs:176771）之后约 340 帧（帧 81551）
    //     主线程卡死 45.5 秒（:23476）；:27972 -> :28007 同样卡死 45.7 秒。
    //   · 两次卡死开始时日志先出现一批模组设置 setter 输出（:23408 PortraitRetextureEdgeFix「选项：…」
    //     来自其 ModOptions.cs:113 的 setter；:27940 同），恢复前又出现第二批 setter 输出
    //     （:23466 PxFish / StationEconomy / DonQuixote / MoreGirls）。
    //   · 已证到调用形态：卡顿发生在点「应用」后的 GameOptionUIManager.OnApplySetting
    //     （反编译 :196032）逐项调用 entry.setBool/setFloat/setIndex/setKey 的途中，
    //     而不是窗口搭建 OpenUI（:195598）；具体哪一个 setter 未证，由本探针定位。
    //
    // 本探针只计时，不改控件、数值、调用顺序：
    //   · OpenUI 总时长 + 阶段拆分（EnsureVanilla / RefreshMonitorInfo / CreateWindow /
    //     逐 section 搭建 / Show 余量 / RefreshRules）；
    //   · OnApplySetting 总时长 + 逐 entry setter 计时（首次应用时给每个 entry 的 setter
    //     包一层只读计时壳，只包一次；异常照原样抛出给 OnApplySetting 自己的 catch）；
    //   · EmporiumOption.ApplySetting（反编译 :115775，尾部 30 多次 ES3.Save）耗时；
    //   · 慢的 BuildEntry / setter（>=100ms）与慢 section（>=500ms）逐条打印归属。
    // 日志量：每次开窗/应用各一行（上限 80/120 行，超限后只记 >=1000ms 的慢例）；
    //   慢项逐条打印但分项各限 40 行。无逐帧轮询。
    internal static class GameOptionsProbe
    {
        internal static bool Installed;
        internal static bool Absent;

        // 到位判据：开关关着算到位；装上或判定目标缺席都算到位（交 LateInstallHost 停重试）。
        internal static bool Settled
        {
            get { return !Config.GameOptionsProbeOn || Installed || Absent; }
        }

        const double SlowEntryMs = 100.0;
        const double SlowSectionMs = 500.0;
        const int OpenLogCap = 80;
        const int ApplyLogCap = 120;
        const int SlowLogCap = 40;

        static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        // ---- OpenUI 阶段计时（主线程，仅开窗期间有效）----
        static bool _openActive;
        static long _openStart;
        static long _mark;
        static bool _firstSection;
        static int _openLogs;
        static int _sectionCount;
        static int _entryCount;
        static double _ensureMs;
        static double _monitorMs;
        static double _createMs;
        static double _buildSectionMs;
        static double _buildEntryMs;
        static double _refreshMs;
        static int _slowBuildLogs;
        static int _slowSectionLogs;
        static string _curSectionId = "";
        static string _curSectionSource = "";

        // ---- OnApplySetting 计时 ----
        static bool _applyActive;
        static long _applyStart;
        static int _applyLogs;
        static int _setterCalls;
        static int _setterSlow;
        static int _slowSetLogs;
        static double _setterSumMs;
        static double _tailApplyMs;

        // 已经包过计时壳的 entry：同一 entry 只包一次，避免多次应用后壳层层嵌套。
        static readonly HashSet<GameOptionRegistry.Entry> Wrapped = new HashSet<GameOptionRegistry.Entry>();

        // 每个被包过壳的 entry 记下原文与壳：Reset() 只在字段仍等于我们的壳时还原原文，
        // 不覆盖之后第三方又包上去的委托；壳回调里也要求 _applyActive 才计时。
        private sealed class WrapperRecord
        {
            internal GameOptionRegistry.Entry Entry;
            internal Action<bool> OrigBool;
            internal Action<bool> WrappedBool;
            internal Action<float> OrigFloat;
            internal Action<float> WrappedFloat;
            internal Action<int> OrigIndex;
            internal Action<int> WrappedIndex;
            internal Action<KeyCode> OrigKey;
            internal Action<KeyCode> WrappedKey;
        }

        static readonly List<WrapperRecord> Wrappers = new List<WrapperRecord>();

        // ---------- 安装 ----------

        internal static void InstallIfNeeded(Harmony h)
        {
            if (Installed || Absent) return;
            if (!Config.GameOptionsProbeOn) return;
            if ((object)h == null) return;

            // 必需的两处入口：缺任一处整项不装，本会话不再重试（其余探针照常）。
            try
            {
                MethodInfo open = AccessTools.Method(typeof(GameOptionUIManager), "OpenUI", Type.EmptyTypes);
                MethodInfo openPre = AccessTools.Method(typeof(GameOptionsProbe), "OpenUIPrefix");
                MethodInfo openPost = AccessTools.Method(typeof(GameOptionsProbe), "OpenUIPostfix");
                MethodInfo openFin = AccessTools.Method(typeof(GameOptionsProbe), "OpenUIFinalizer");
                MethodInfo apply = AccessTools.Method(typeof(GameOptionUIManager), "OnApplySetting", Type.EmptyTypes);
                MethodInfo applyPre = AccessTools.Method(typeof(GameOptionsProbe), "OnApplySettingPrefix");
                MethodInfo applyPost = AccessTools.Method(typeof(GameOptionsProbe), "OnApplySettingPostfix");
                MethodInfo applyFin = AccessTools.Method(typeof(GameOptionsProbe), "OnApplySettingFinalizer");
                if ((object)open == null || (object)openPre == null || (object)openPost == null || (object)openFin == null
                    || (object)apply == null || (object)applyPre == null || (object)applyPost == null || (object)applyFin == null)
                {
                    Absent = true;
                    PerfDoctorMod.Log("probe options: OpenUI/OnApplySetting 缺席，探针不装（本会话跳过）");
                    return;
                }
                // 优先级 First/Last：把第三方挂在这两个入口上的前后缀也包进计时区间。
                HarmonyMethod openPreH = new HarmonyMethod(openPre);
                openPreH.priority = Priority.First;
                HarmonyMethod openPostH = new HarmonyMethod(openPost);
                openPostH.priority = Priority.Last;
                // 终结器：原方法抛异常时 Postfix 不会跑，由它清 _openActive 并原样返回异常。
                HarmonyMethod openFinH = new HarmonyMethod(openFin);
                h.Patch(open, prefix: openPreH, postfix: openPostH, finalizer: openFinH);
                HarmonyMethod applyPreH = new HarmonyMethod(applyPre);
                applyPreH.priority = Priority.First;
                HarmonyMethod applyPostH = new HarmonyMethod(applyPost);
                applyPostH.priority = Priority.Last;
                // 终结器：原方法抛异常时 Postfix 不会跑，由它清 _applyActive 并原样返回异常。
                HarmonyMethod applyFinH = new HarmonyMethod(applyFin);
                h.Patch(apply, prefix: applyPreH, postfix: applyPostH, finalizer: applyFinH);
            }
            catch (Exception e)
            {
                Absent = true;
                PerfDoctorMod.Log("probe options: 必需补丁安装失败 " + e.GetType().Name + ": " + e.Message);
                return;
            }

            int ok = 2;
            int missing = 0;

            // 可选：RefreshRules（OpenUI 与 OnApplySetting 收尾都会调用它刷新规则）。
            try
            {
                MethodInfo target = AccessTools.Method(typeof(GameOptionUIManager), "RefreshRules", Type.EmptyTypes);
                MethodInfo pre = AccessTools.Method(typeof(GameOptionsProbe), "RefreshRulesPrefix");
                MethodInfo post = AccessTools.Method(typeof(GameOptionsProbe), "RefreshRulesPostfix");
                if ((object)target == null || (object)pre == null || (object)post == null)
                {
                    missing++;
                }
                else
                {
                    HarmonyMethod preH = new HarmonyMethod(pre);
                    preH.priority = Priority.First;
                    HarmonyMethod postH = new HarmonyMethod(post);
                    postH.priority = Priority.Last;
                    h.Patch(target, prefix: preH, postfix: postH);
                    ok++;
                }
            }
            catch (Exception e)
            {
                missing++;
                PerfDoctorMod.Log("probe options: RefreshRules 补丁失败 " + e.GetType().Name + ": " + e.Message);
            }

            // 可选：EnsureVanilla（OpenUI 第一段，阶段标记）。
            try
            {
                MethodInfo target = AccessTools.Method(typeof(GameOptionRegistry), "EnsureVanilla", Type.EmptyTypes);
                MethodInfo post = AccessTools.Method(typeof(GameOptionsProbe), "EnsureVanillaPostfix");
                if ((object)target == null || (object)post == null)
                {
                    missing++;
                }
                else
                {
                    HarmonyMethod postH = new HarmonyMethod(post);
                    postH.priority = Priority.Last;
                    h.Patch(target, postfix: postH);
                    ok++;
                }
            }
            catch (Exception e)
            {
                missing++;
                PerfDoctorMod.Log("probe options: EnsureVanilla 补丁失败 " + e.GetType().Name + ": " + e.Message);
            }

            // 可选：RefreshMonitorInfo（OpenUI 第二段，阶段标记）。
            try
            {
                MethodInfo target = AccessTools.Method(typeof(GameOptionRegistry), "RefreshMonitorInfo", Type.EmptyTypes);
                MethodInfo post = AccessTools.Method(typeof(GameOptionsProbe), "RefreshMonitorInfoPostfix");
                if ((object)target == null || (object)post == null)
                {
                    missing++;
                }
                else
                {
                    HarmonyMethod postH = new HarmonyMethod(post);
                    postH.priority = Priority.Last;
                    h.Patch(target, postfix: postH);
                    ok++;
                }
            }
            catch (Exception e)
            {
                missing++;
                PerfDoctorMod.Log("probe options: RefreshMonitorInfo 补丁失败 " + e.GetType().Name + ": " + e.Message);
            }

            // 可选：BuildSection（逐 section 计时；BuildEntry 的归属靠这里记下的当前 section）。
            try
            {
                MethodInfo target = AccessTools.Method(typeof(GameOptionUIManager), "BuildSection",
                    new Type[] { typeof(CustomUIBuilder), typeof(GameOptionRegistry.Section) });
                MethodInfo pre = AccessTools.Method(typeof(GameOptionsProbe), "BuildSectionPrefix");
                MethodInfo post = AccessTools.Method(typeof(GameOptionsProbe), "BuildSectionPostfix");
                if ((object)target == null || (object)pre == null || (object)post == null)
                {
                    missing++;
                }
                else
                {
                    HarmonyMethod preH = new HarmonyMethod(pre);
                    preH.priority = Priority.First;
                    HarmonyMethod postH = new HarmonyMethod(post);
                    postH.priority = Priority.Last;
                    h.Patch(target, prefix: preH, postfix: postH);
                    ok++;
                }
            }
            catch (Exception e)
            {
                missing++;
                PerfDoctorMod.Log("probe options: BuildSection 补丁失败 " + e.GetType().Name + ": " + e.Message);
            }

            // 可选：BuildEntry（逐 entry 搭建计时）。
            try
            {
                MethodInfo target = AccessTools.Method(typeof(GameOptionUIManager), "BuildEntry",
                    new Type[] { typeof(CustomUIBuilder), typeof(GameOptionRegistry.Entry) });
                MethodInfo pre = AccessTools.Method(typeof(GameOptionsProbe), "BuildEntryPrefix");
                MethodInfo post = AccessTools.Method(typeof(GameOptionsProbe), "BuildEntryPostfix");
                if ((object)target == null || (object)pre == null || (object)post == null)
                {
                    missing++;
                }
                else
                {
                    HarmonyMethod preH = new HarmonyMethod(pre);
                    preH.priority = Priority.First;
                    HarmonyMethod postH = new HarmonyMethod(post);
                    postH.priority = Priority.Last;
                    h.Patch(target, prefix: preH, postfix: postH);
                    ok++;
                }
            }
            catch (Exception e)
            {
                missing++;
                PerfDoctorMod.Log("probe options: BuildEntry 补丁失败 " + e.GetType().Name + ": " + e.Message);
            }

            // 可选：EmporiumOption.ApplySetting（OnApplySetting 尾部，含 30 多次 ES3.Save）。
            try
            {
                MethodInfo target = AccessTools.Method(typeof(EmporiumOption), "ApplySetting", new Type[] { typeof(bool) });
                MethodInfo pre = AccessTools.Method(typeof(GameOptionsProbe), "ApplySettingPrefix");
                MethodInfo post = AccessTools.Method(typeof(GameOptionsProbe), "ApplySettingPostfix");
                if ((object)target == null || (object)pre == null || (object)post == null)
                {
                    missing++;
                }
                else
                {
                    HarmonyMethod preH = new HarmonyMethod(pre);
                    preH.priority = Priority.First;
                    HarmonyMethod postH = new HarmonyMethod(post);
                    postH.priority = Priority.Last;
                    h.Patch(target, prefix: preH, postfix: postH);
                    ok++;
                }
            }
            catch (Exception e)
            {
                missing++;
                PerfDoctorMod.Log("probe options: ApplySetting 补丁失败 " + e.GetType().Name + ": " + e.Message);
            }

            Installed = true;
            PerfDoctorMod.Log("probe options: 已装 " + ok + " 项" + (missing > 0 ? "，可选缺席/失败 " + missing + " 项（其余照常计时）" : ""));
        }

        // 模组停用时清安装态（Harmony 补丁由 H.UnpatchAll 统一卸掉），
        // 并把仍在用的计时壳从 entry.set* 上还原成原文（当前委托不等于我们的壳 = 第三方后包过，保持不动）。
        internal static void Reset()
        {
            Installed = false;
            Absent = false;
            _openActive = false;
            _applyActive = false;
            for (int i = 0; i < Wrappers.Count; i++)
            {
                WrapperRecord rec = Wrappers[i];
                if (rec == null || rec.Entry == null) continue;
                if (rec.WrappedBool != null && ReferenceEquals(rec.Entry.setBool, rec.WrappedBool)) rec.Entry.setBool = rec.OrigBool;
                if (rec.WrappedFloat != null && ReferenceEquals(rec.Entry.setFloat, rec.WrappedFloat)) rec.Entry.setFloat = rec.OrigFloat;
                if (rec.WrappedIndex != null && ReferenceEquals(rec.Entry.setIndex, rec.WrappedIndex)) rec.Entry.setIndex = rec.OrigIndex;
                if (rec.WrappedKey != null && ReferenceEquals(rec.Entry.setKey, rec.WrappedKey)) rec.Entry.setKey = rec.OrigKey;
            }
            Wrappers.Clear();
            Wrapped.Clear();
        }

        // ---------- OpenUI 阶段 ----------

        private static void OpenUIPrefix()
        {
            _openActive = Config.GameOptionsProbeOn;
            if (!_openActive) return;
            _openStart = Stopwatch.GetTimestamp();
            _mark = _openStart;
            _firstSection = true;
            _sectionCount = 0;
            _entryCount = 0;
            _ensureMs = 0.0;
            _monitorMs = 0.0;
            _createMs = 0.0;
            _buildSectionMs = 0.0;
            _buildEntryMs = 0.0;
            _refreshMs = 0.0;
            _curSectionId = "";
            _curSectionSource = "";
        }

        private static void OpenUIPostfix()
        {
            if (!_openActive) return;
            _openActive = false;
            double total = (Stopwatch.GetTimestamp() - _openStart) * MsPerTick;
            // 前 OpenLogCap 次全记；之后只记 >=1000ms 的慢开窗，避免长会话日志膨胀。
            if (_openLogs >= OpenLogCap && total < 1000.0) return;
            _openLogs++;
            double rest = total - _ensureMs - _monitorMs - _createMs - _buildSectionMs - _refreshMs;
            if (rest < 0.0) rest = 0.0;
            PerfDoctorMod.Log("probe options: open #" + _openLogs + " total=" + Fmt(total) + "ms ensure=" + Fmt(_ensureMs)
                + "ms monitor=" + Fmt(_monitorMs) + "ms create=" + Fmt(_createMs) + "ms sections=" + _sectionCount
                + " entries=" + _entryCount + " build=" + Fmt(_buildSectionMs) + "ms (entries=" + Fmt(_buildEntryMs)
                + "ms) showRest=" + Fmt(rest) + "ms refresh=" + Fmt(_refreshMs) + "ms frame=" + Time.frameCount);
        }

        // 原方法（OpenUI）抛异常时 Postfix 不执行：清掉开窗态，避免 _openActive 残留影响后续调用。
        // 返回异常本身 = 原样重抛，不改异常类型、消息与堆栈。
        private static Exception OpenUIFinalizer(Exception __exception)
        {
            _openActive = false;
            return __exception;
        }

        private static void EnsureVanillaPostfix()
        {
            if (!_openActive) return;
            long now = Stopwatch.GetTimestamp();
            _ensureMs = (now - _mark) * MsPerTick;
            _mark = now;
        }

        private static void RefreshMonitorInfoPostfix()
        {
            if (!_openActive) return;
            long now = Stopwatch.GetTimestamp();
            _monitorMs = (now - _mark) * MsPerTick;
            _mark = now;
        }

        // BuildSection(CustomUIBuilder builder, GameOptionRegistry.Section section)：
        // __1 = section（位置参数，不依赖原生形参名）。
        private static void BuildSectionPrefix(GameOptionRegistry.Section __1, out long __state)
        {
            __state = 0L;
            if (!_openActive) return;
            long now = Stopwatch.GetTimestamp();
            __state = now;
            _sectionCount++;
            _curSectionId = __1 != null ? Safe(__1.id) : "-";
            _curSectionSource = __1 != null ? Safe(__1.source) : "-";
            if (_firstSection)
            {
                // 第一段 section 开始前的时间 = CreateWindow（含 EnsureVanilla / RefreshMonitorInfo 之后的部分）。
                _firstSection = false;
                _createMs = (now - _mark) * MsPerTick;
            }
        }

        private static void BuildSectionPostfix(GameOptionRegistry.Section __1, long __state)
        {
            if (__state == 0L) return;
            double ms = (Stopwatch.GetTimestamp() - __state) * MsPerTick;
            _buildSectionMs += ms;
            if (ms < SlowSectionMs || _slowSectionLogs >= SlowLogCap) return;
            _slowSectionLogs++;
            PerfDoctorMod.Log("probe options: slow section " + Fmt(ms) + "ms id=" + (__1 != null ? Safe(__1.id) : "-")
                + " source=" + (__1 != null ? Safe(__1.source) : "-")
                + " entries=" + (__1 != null && __1.entries != null ? __1.entries.Count : 0) + " frame=" + Time.frameCount);
        }

        // BuildEntry(CustomUIBuilder builder, GameOptionRegistry.Entry entry)：__1 = entry。
        private static void BuildEntryPrefix(GameOptionRegistry.Entry __1, out long __state)
        {
            __state = _openActive ? Stopwatch.GetTimestamp() : 0L;
        }

        private static void BuildEntryPostfix(GameOptionRegistry.Entry __1, long __state)
        {
            if (__state == 0L) return;
            double ms = (Stopwatch.GetTimestamp() - __state) * MsPerTick;
            _buildEntryMs += ms;
            _entryCount++;
            if (ms < SlowEntryMs || _slowBuildLogs >= SlowLogCap) return;
            _slowBuildLogs++;
            PerfDoctorMod.Log("probe options: slow build entry " + Fmt(ms) + "ms entry=" + (__1 != null ? Safe(__1.id) : "-")
                + " kind=" + KindOf(__1) + " source=" + (__1 != null ? Safe(__1.source) : "-")
                + " section=" + _curSectionId + " sectionSource=" + _curSectionSource + " frame=" + Time.frameCount);
        }

        private static void RefreshRulesPrefix(out long __state)
        {
            __state = (_openActive || _applyActive) ? Stopwatch.GetTimestamp() : 0L;
        }

        private static void RefreshRulesPostfix(long __state)
        {
            if (__state == 0L) return;
            _refreshMs += (Stopwatch.GetTimestamp() - __state) * MsPerTick;
        }

        // ---------- OnApplySetting ----------

        private static void OnApplySettingPrefix()
        {
            _applyActive = Config.GameOptionsProbeOn;
            if (!_applyActive) return;
            _applyStart = Stopwatch.GetTimestamp();
            _setterCalls = 0;
            _setterSlow = 0;
            _setterSumMs = 0.0;
            _tailApplyMs = 0.0;
            _refreshMs = 0.0;
            // 只包一次：在真正的 setter 前加一层计时壳（不改参数、返回值与异常传播）。
            WrapAllEntries();
        }

        private static void OnApplySettingPostfix()
        {
            if (!_applyActive) return;
            _applyActive = false;
            double total = (Stopwatch.GetTimestamp() - _applyStart) * MsPerTick;
            if (_applyLogs >= ApplyLogCap && total < 1000.0) return;
            _applyLogs++;
            PerfDoctorMod.Log("probe options: apply #" + _applyLogs + " total=" + Fmt(total) + "ms setters=" + Fmt(_setterSumMs)
                + "ms x" + _setterCalls + " slow=" + _setterSlow + " tailApply=" + Fmt(_tailApplyMs) + "ms refresh="
                + Fmt(_refreshMs) + "ms frame=" + Time.frameCount);
        }

        // 原方法（OnApplySetting）抛异常时 Postfix 不执行：清掉应用态，避免 _applyActive 残留影响后续调用。
        // 返回异常本身 = 原样重抛，不改异常类型、消息与堆栈。
        private static Exception OnApplySettingFinalizer(Exception __exception)
        {
            _applyActive = false;
            return __exception;
        }

        private static void ApplySettingPrefix(out long __state)
        {
            __state = _applyActive ? Stopwatch.GetTimestamp() : 0L;
        }

        private static void ApplySettingPostfix(long __state)
        {
            if (__state == 0L) return;
            _tailApplyMs = (Stopwatch.GetTimestamp() - __state) * MsPerTick;
        }

        // ---------- entry setter 计时壳 ----------

        private static void WrapAllEntries()
        {
            List<GameOptionRegistry.Section> sections = GameOptionRegistry.Sections;
            if (sections == null) return;
            for (int i = 0; i < sections.Count; i++)
            {
                GameOptionRegistry.Section section = sections[i];
                if (section == null || section.entries == null) continue;
                List<GameOptionRegistry.Entry> entries = section.entries;
                for (int j = 0; j < entries.Count; j++)
                {
                    WrapEntry(entries[j]);
                }
            }
        }

        private static void WrapEntry(GameOptionRegistry.Entry entry)
        {
            if (entry == null || !Wrapped.Add(entry)) return;
            GameOptionRegistry.Entry captured = entry;
            WrapperRecord rec = new WrapperRecord();
            rec.Entry = entry;
            if (entry.setBool != null)
            {
                Action<bool> original = entry.setBool;
                Action<bool> wrapper = delegate(bool value)
                {
                    if (!Config.GameOptionsProbeOn || !_applyActive)
                    {
                        original(value);
                        return;
                    }
                    long t0 = Stopwatch.GetTimestamp();
                    try
                    {
                        original(value);
                    }
                    finally
                    {
                        RecordSetter(captured, t0);
                    }
                };
                entry.setBool = wrapper;
                rec.OrigBool = original;
                rec.WrappedBool = wrapper;
            }
            if (entry.setFloat != null)
            {
                Action<float> original2 = entry.setFloat;
                Action<float> wrapper2 = delegate(float value)
                {
                    if (!Config.GameOptionsProbeOn || !_applyActive)
                    {
                        original2(value);
                        return;
                    }
                    long t0 = Stopwatch.GetTimestamp();
                    try
                    {
                        original2(value);
                    }
                    finally
                    {
                        RecordSetter(captured, t0);
                    }
                };
                entry.setFloat = wrapper2;
                rec.OrigFloat = original2;
                rec.WrappedFloat = wrapper2;
            }
            if (entry.setIndex != null)
            {
                Action<int> original3 = entry.setIndex;
                Action<int> wrapper3 = delegate(int value)
                {
                    if (!Config.GameOptionsProbeOn || !_applyActive)
                    {
                        original3(value);
                        return;
                    }
                    long t0 = Stopwatch.GetTimestamp();
                    try
                    {
                        original3(value);
                    }
                    finally
                    {
                        RecordSetter(captured, t0);
                    }
                };
                entry.setIndex = wrapper3;
                rec.OrigIndex = original3;
                rec.WrappedIndex = wrapper3;
            }
            if (entry.setKey != null)
            {
                Action<KeyCode> original4 = entry.setKey;
                Action<KeyCode> wrapper4 = delegate(KeyCode value)
                {
                    if (!Config.GameOptionsProbeOn || !_applyActive)
                    {
                        original4(value);
                        return;
                    }
                    long t0 = Stopwatch.GetTimestamp();
                    try
                    {
                        original4(value);
                    }
                    finally
                    {
                        RecordSetter(captured, t0);
                    }
                };
                entry.setKey = wrapper4;
                rec.OrigKey = original4;
                rec.WrappedKey = wrapper4;
            }
            Wrappers.Add(rec);
        }

        private static void RecordSetter(GameOptionRegistry.Entry entry, long startTicks)
        {
            if (!_applyActive) return;
            double ms = (Stopwatch.GetTimestamp() - startTicks) * MsPerTick;
            _setterCalls++;
            _setterSumMs += ms;
            if (ms < SlowEntryMs) return;
            _setterSlow++;
            if (_slowSetLogs >= SlowLogCap) return;
            _slowSetLogs++;
            PerfDoctorMod.Log("probe options: slow setter " + Fmt(ms) + "ms entry=" + Safe(entry.id) + " kind=" + entry.kind
                + " source=" + Safe(entry.source) + " frame=" + Time.frameCount);
        }

        private static string KindOf(GameOptionRegistry.Entry entry)
        {
            return entry == null ? "-" : entry.kind.ToString();
        }

        private static string Safe(string s)
        {
            return string.IsNullOrEmpty(s) ? "-" : s;
        }

        private static string Fmt(double ms)
        {
            return ms.ToString("F1");
        }
    }
}
