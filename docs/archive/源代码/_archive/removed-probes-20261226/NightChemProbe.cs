using System;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;

namespace PerfDoctor
{
    // 临时诊断探针：Night 25 静默窗（FireOnHandlingNightlyServicesLate -> FireOnGoingSleepLate 之间
    // 11,347.2ms）疑似落在 ChemicalHelper.RunNightlyChemicalSimulation（反编译
    // Assembly-CSharp.decompiled.cs:41499-41536，360 轮 × 有逐秒回调的物品）。
    //
    // 现状：该方法的原版收尾日志（反编译 :41535 "[Night] chemistry simulation: ..."）在本会话
    // Player.log 里 0 命中，无法确认它是否真的执行、耗时多少；同时原版已内置稳定容器跳过
    // （SkipSettledReactions / IsReactionSkipAllowed，反编译 :39725-40072），但只要有模组补丁
    // 挂在 ChemicalHelper 或 WaterHelper 的链上方法（含本模组默认开启的 BoilingFix、
    // WaterHelperDirect 与第三方化学模组），IsReactionSkipAllowed() 会返回 false（:40026-40037），
    // 每个容器仍跑完整反应链。
    //
    // 本文件只计总耗时：不替换方法体、不改任何数值、不跳过任何物品；方法抛异常时只记日志并
    // 原样返回异常。每晚最多 1 行；本会话最多 60 行，超限后只记 >=500ms 的慢结算并提示一次。
    // 探针本身也挂在 ChemicalHelper 方法上，会像本模组其他化学补丁一样参与
    // IsReactionChainMethod 判定（:40048-40072）；取证完应关闭本开关并从 LateInstallHost 移除安装。
    internal static class NightChemProbe
    {
        internal static bool Installed;
        internal static bool Absent;

        internal static bool Settled
        {
            get
            {
                if (!Config.NightChemProbeOn) return true;
                return Installed || Absent;
            }
        }

        const int LogCap = 60;
        const double SlowMs = 500.0;
        static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        static bool _active;
        static long _start;
        static int _logs;
        static bool _capLogged;

        internal static void InstallIfNeeded(Harmony h)
        {
            if (Installed || Absent) return;
            if (!Config.NightChemProbeOn) return;
            if ((object)h == null) return;
            try
            {
                MethodInfo target = AccessTools.Method(typeof(ChemicalHelper), "RunNightlyChemicalSimulation", Type.EmptyTypes);
                MethodInfo pre = AccessTools.Method(typeof(NightChemProbe), "Prefix");
                MethodInfo post = AccessTools.Method(typeof(NightChemProbe), "Postfix");
                MethodInfo fin = AccessTools.Method(typeof(NightChemProbe), "Finalizer");
                if ((object)target == null || (object)pre == null || (object)post == null || (object)fin == null)
                {
                    Absent = true;
                    PerfDoctorMod.Log("probe night chem: 目标缺席（本项跳过）");
                    return;
                }
                HarmonyMethod hp = new HarmonyMethod(pre);
                hp.priority = Priority.First;
                HarmonyMethod hq = new HarmonyMethod(post);
                hq.priority = Priority.Last;
                HarmonyMethod hf = new HarmonyMethod(fin);
                hf.priority = Priority.Last;
                h.Patch(target, prefix: hp, postfix: hq, finalizer: hf);
                Installed = true;
                PerfDoctorMod.Log("probe night chem: 已装（只计时，不改结算）");
            }
            catch (Exception e)
            {
                Absent = true;
                PerfDoctorMod.Log("probe night chem: 补丁失败 " + e.GetType().Name + ": " + e.Message);
            }
        }

        internal static void Reset()
        {
            Installed = false;
            Absent = false;
            _active = false;
            _start = 0L;
            _logs = 0;
            _capLogged = false;
        }

        static void Prefix()
        {
            _active = Config.NightChemProbeOn;
            if (!_active) return;
            _start = Stopwatch.GetTimestamp();
        }

        static void Postfix()
        {
            if (!_active) return;
            _active = false;
            double ms = (Stopwatch.GetTimestamp() - _start) * MsPerTick;
            _start = 0L;
            LogOnce("probe night chem: total=" + ms.ToString("0.0") + "ms", ms);
        }

        static void Finalizer(Exception __exception)
        {
            if (__exception == null) return;
            // 只有 Prefix 真把 _active 置起来（开关开着且已进计时）才有起点可算；
            // 开关关闭/Prefix 未生效时不能报 "threw after 0.0ms"。
            bool active = _active;
            double ms = active ? (Stopwatch.GetTimestamp() - _start) * MsPerTick : 0.0;
            _active = false;
            _start = 0L;
            if (_logs < LogCap)
            {
                _logs++;
                if (active)
                {
                    PerfDoctorMod.Log("probe night chem: threw after " + ms.ToString("0.0") + "ms ("
                        + __exception.GetType().Name + "): " + __exception.Message);
                }
                else
                {
                    PerfDoctorMod.Log("probe night chem: threw (prefix not active): "
                        + __exception.GetType().Name + ": " + __exception.Message);
                }
            }
            // 不吞异常：原样交还游戏。
        }

        static void LogOnce(string line, double ms)
        {
            if (_logs >= LogCap)
            {
                if (ms >= SlowMs)
                {
                    PerfDoctorMod.Log(line);
                }
                else if (!_capLogged)
                {
                    _capLogged = true;
                    PerfDoctorMod.Log("probe night chem: 已达 " + LogCap + " 行上限，之后只记 >=" + SlowMs.ToString("0") + "ms 的慢结算");
                }
                return;
            }
            _logs++;
            PerfDoctorMod.Log(line);
        }
    }
}
