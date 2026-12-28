using System;
using HarmonyLib;
using UnityEngine.UI;

namespace PerfDoctor
{
    // 0.1.39 实验（默认关）：把 UGUI 的重建批处理整体隔帧执行。
    //
    // 依据：帧均 32ms 里 Canvas 段 15–16ms，而托管侧每帧真正标脏的图元只有
    // 6 个左右（OverFill / Node / TMP），开销与元素数量不成比例，更像整块
    // canvas 的批处理 + 提交。既然成本跟「这一帧有没有重建」挂钩，就用最省
    // 事的办法验证：隔帧跳过 CanvasUpdateRegistry.PerformUpdate。
    //
    // 队列不清空、脏标记不动，留到下一帧一起处理：只改变重建时机，不改变
    // 重建内容。代价是 UI 刷新率降到 1/n。输入、状态推进不经过这里。
    internal static class CanvasUpdateGate
    {
        internal static bool Installed;

        static int _ran;
        static int _skipped;
        static float _next;

        internal static void Install(Harmony harmony)
        {
            if (Installed) return;
            try
            {
                System.Reflection.MethodInfo target = AccessTools.Method(typeof(CanvasUpdateRegistry), "PerformUpdate");
                if ((object)target == null)
                {
                    PerfDoctorMod.Log("canvas update gate: PerformUpdate 不存在");
                    return;
                }
                System.Reflection.MethodInfo prefix = typeof(CanvasUpdateGate).GetMethod("Prefix",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public
                    | System.Reflection.BindingFlags.NonPublic);
                harmony.Patch(target, prefix: new HarmonyMethod(prefix));
                Installed = true;
                PerfDoctorMod.Log("canvas update gate installed: everyN=" + Config.CanvasBatchN);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("canvas update gate fail: " + e.Message);
            }
        }

        // 返回 false = 本帧不跑 PerformUpdate；队列与脏标记都保留给下一帧。
        // 0.1.99：补开关自检。手动 Patch 型补丁装上后不可回滚，原版只读 CanvasBatchN
        // 不看开关，面板关掉后仍隔帧执行，须重启。加一条 Config 检查，关掉即恢复每帧。
        static bool Prefix()
        {
            if (!Config.CanvasBatchGateOn) return true;
            int n = Config.CanvasBatchN;
            if (n < 2) return true;
            if (UnityEngine.Time.frameCount % n == 0)
            {
                _ran++;
                return true;
            }
            _skipped++;
            Report();
            return false;
        }

        static void Report()
        {
            float now = UnityEngine.Time.unscaledTime;
            if (now < _next) return;
            _next = now + 30f;
            PerfDoctorMod.Log("canvas update gate: ran=" + _ran + " skipped=" + _skipped);
            _ran = 0;
            _skipped = 0;
        }
    }
}
