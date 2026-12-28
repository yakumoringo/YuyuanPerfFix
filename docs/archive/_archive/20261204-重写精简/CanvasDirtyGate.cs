using System;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    // 0.1.35 票 T6 收口后的实验补丁。
    //
    // 背景（T6-脏源审计.md + T8-渲染侧.md）：
    //   帧均 32ms 里有 15–16ms 花在原生 PostLateUpdate.PlayerUpdateCanvases，
    //   而这 15ms 不是 UGUI 的布局/网格重建本身贵，是「每帧都有东西把整块 canvas 标脏」。
    //   托管侧全文件 SetLayoutDirty/SetVerticesDirty 各 0 次，真正的脏源是常驻动画每帧写 transform：
    //     IdleAnimator.Update（Assembly-CSharp.decompiled.cs:151803，默认 GloballyEnabled=true）
    //     ZoomFollower.LateUpdate（:162281）
    //   这两处写入会让所在 Canvas 每帧 Rebuild，原生节点因此每帧都要真的重算。
    //
    // 做法：只在这两个「纯视觉、无状态推进」的方法上做帧闸门，隔 N 帧才让它写一次 transform。
    //   不接管原生节点委托（0.1.29 已证明托管侧换不动，ran=0），也不整段跳过混合入口。
    //   动画幅度是慢速正弦，隔帧更新最多让浮动动画少一半采样，交互与状态推进完全不动。
    //
    // 三处红线：失败宁可不装（TryPatch 里 catch 后返回 false）、可开关（ui_dirty_gate）、
    //   不进第三方 dll，只在本 mod 的 Harmony 上挂 Prefix。
    internal static class CanvasDirtyGate
    {
        internal static bool Installed;

        static long _seen;
        static long _skipped;
        static float _nextReport;

        // 每帧统一决策一次：同帧内两个目标用同一相位，避免一个更新一个不更新导致相对位置抖动。
        // 0.1.99：补开关自检。补丁一经装上 IL 不可回滚（手动 Harmony.Patch 型），
        // 原版只查 Installed 不看 Config，面板上关掉本项后仍然每帧跳过写入，须重启才复原。
        // 这里加一条 Config 检查，关掉后下一帧即恢复每帧写入。
        internal static bool SkipThisFrame()
        {
            if (!Installed || !Config.UiDirtyGateOn)
            {
                return false;
            }
            int everyN = Config.UiDirtyGateN;
            if (everyN < 2)
            {
                return false;
            }
            return (Time.frameCount % everyN) != 0;
        }

        internal static bool Prefix(string tag)
        {
            _seen++;
            if (!SkipThisFrame())
            {
                return true;
            }
            _skipped++;
            Report();
            return false;
        }

        static void Report()
        {
            float now = Time.unscaledTime;
            if (now < _nextReport)
            {
                return;
            }
            _nextReport = now + 30f;
            PerfDoctorMod.Log("ui dirty gate: seen=" + _seen + " skipped=" + _skipped
                + " keep=" + (_seen - _skipped) + " everyN=" + Config.UiDirtyGateN);
            _seen = 0;
            _skipped = 0;
        }

        internal static bool Install(Harmony harmony)
        {
            if (Installed || !Config.UiDirtyGateOn)
            {
                return false;
            }
            bool ok = PrefixPatch.TryPatch(harmony, "IdleAnimator.Update", typeof(IdleAnimator), "Update",
                typeof(CanvasDirtyGate), "IdleAnimatorPrefix");
            ok &= PrefixPatch.TryPatch(harmony, "ZoomFollower.LateUpdate", typeof(ZoomFollower), "LateUpdate",
                typeof(CanvasDirtyGate), "ZoomFollowerPrefix");
            Installed = ok;
            if (!ok)
            {
                PerfDoctorMod.Log("ui dirty gate: 未装上（目标方法或类型缺失），保持原样");
            }
            else
            {
                PerfDoctorMod.Log("ui dirty gate installed: everyN=" + Config.UiDirtyGateN);
            }
            return Installed;
        }

        internal static bool IdleAnimatorPrefix()
        {
            return Prefix("IdleAnimator.Update");
        }

        internal static bool ZoomFollowerPrefix()
        {
            return Prefix("ZoomFollower.LateUpdate");
        }
    }

    // 动态挂 Patch 的小工具：目标类型/方法缺失时返回 false，不抛不崩。
    internal static class PrefixPatch
    {
        internal static bool TryPatch(Harmony harmony, string label, Type type, string method,
            Type patchType, string patchMethod)
        {
            try
            {
                System.Reflection.MethodInfo target = AccessTools.Method(type, method, new Type[] { });
                if ((object)target == null)
                {
                    PerfDoctorMod.Log("patch skip: " + label + " 方法不存在");
                    return false;
                }
                HarmonyMethod prefix = new HarmonyMethod(AccessTools.Method(patchType, patchMethod, new Type[] { }));
                harmony.Patch(target, prefix: prefix);
                return true;
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("patch fail: " + label + " " + e.Message);
                return false;
            }
        }
    }
}
