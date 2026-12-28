using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace PerfDoctor
{
    // 0.1.56 实验（默认关）：在「标脏登记」这一层降频，而不是跳过 PerformUpdate。
    //
    // 依据（0.1.54/0.1.55 的阴性结果）：
    //   - SetVerticesDirty 每 10 秒约 3.8 万次，但真正登记进 UGUI 重建队列的
    //     元素只有约 1900 个/10 秒（≈6 个/帧）；
    //   - 对 SetVerticesDirty 做隔帧跳过时，同一元素每帧会被写多次，跳过一半
    //     仍会在另一半被登记 → 重建队列长度几乎不变，实测 0 收益；
    //   - 唯一能真正减少重建次数的位置是登记入口本身。
    //
    // 做法：登记调用按帧号取模放行（默认每 4 帧放行 1 次），被挡下的元素记在
    // 本帧的 pending 列表里，到放行帧先补登记再放行当前元素。这样元素只会晚
    // 1–3 帧重建，不会永久漏更；布局与图元两条队列同步降频，避免 TEXT 的
    // 布局与网格错帧。
    //
    // 代价：被降频的图元刷新率降到 1/n（装饰节点、数值文本等）。输入/状态推进
    // 不经过这里，射线与点击不受影响。
    internal static class CanvasRegGate
    {
        internal static bool Installed;

        const int PendingCap = 1024;

        static readonly List<ICanvasElement> _pendingGraphic = new List<ICanvasElement>(256);
        static readonly List<ICanvasElement> _pendingLayout = new List<ICanvasElement>(256);
        static bool _flushing;

        static int _skipped;
        static int _flushed;
        static float _next;

        internal static void Install(Harmony harmony)
        {
            if (Installed) return;
            try
            {
                Type[] args = new Type[] { typeof(ICanvasElement) };
                System.Reflection.MethodInfo g = AccessTools.Method(typeof(CanvasUpdateRegistry),
                    "RegisterCanvasElementForGraphicRebuild", args);
                System.Reflection.MethodInfo l = AccessTools.Method(typeof(CanvasUpdateRegistry),
                    "RegisterCanvasElementForLayoutRebuild", args);
                if ((object)g == null || (object)l == null)
                {
                    PerfDoctorMod.Log("canvas reg gate: 登记方法不存在");
                    return;
                }
                System.Reflection.BindingFlags bf = System.Reflection.BindingFlags.Static
                    | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                harmony.Patch(g, prefix: new HarmonyMethod(typeof(CanvasRegGate).GetMethod("GraphicPrefix", bf)));
                harmony.Patch(l, prefix: new HarmonyMethod(typeof(CanvasRegGate).GetMethod("LayoutPrefix", bf)));
                Installed = true;
                PerfDoctorMod.Log("canvas reg gate installed: everyN=" + Config.CanvasRegGateN);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("canvas reg gate fail: " + e.Message);
            }
        }

        // 放行帧：先补登记本帧之前被挡下的元素，再放行当前元素。
        static void Flush(bool layout)
        {
            if (_flushing) return;
            _flushing = true;
            try
            {
                List<ICanvasElement> list = layout ? _pendingLayout : _pendingGraphic;
                for (int i = 0; i < list.Count; i++)
                {
                    ICanvasElement e = list[i];
                    if ((object)e == null) continue;
                    if (layout) CanvasUpdateRegistry.RegisterCanvasElementForLayoutRebuild(e);
                    else CanvasUpdateRegistry.RegisterCanvasElementForGraphicRebuild(e);
                    _flushed++;
                }
                list.Clear();
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("canvas reg gate flush fail: " + e.Message);
            }
            finally
            {
                _flushing = false;
            }
        }

        // 0.1.99：补开关自检。手动 Patch 型补丁不可回滚，原版只读 CanvasRegGateN，
        // 面板关掉后仍从源头降频登记，须重启。关掉时把已积压的 pending 一次性补登记后放行。
        static bool Gate(ICanvasElement element, List<ICanvasElement> pending, bool layout)
        {
            if (!Config.CanvasRegGateOn)
            {
                if (pending.Count > 0) Flush(layout);
                return true;
            }
            int n = Config.CanvasRegGateN;
            if (n < 2) return true;
            if (Time.frameCount % n == 0)
            {
                Flush(layout);
                Report();
                return true;
            }
            if (pending.Count < PendingCap) pending.Add(element);
            _skipped++;
            Report();
            return false;
        }

        static bool GraphicPrefix(ICanvasElement element)
        {
            return Gate(element, _pendingGraphic, false);
        }

        static bool LayoutPrefix(ICanvasElement element)
        {
            return Gate(element, _pendingLayout, true);
        }

        static void Report()
        {
            float now = Time.unscaledTime;
            if (now < _next) return;
            _next = now + 30f;
            PerfDoctorMod.Log("canvas reg gate: skipped=" + _skipped + " flushed=" + _flushed
                + " everyN=" + Config.CanvasRegGateN);
            _skipped = 0;
            _flushed = 0;
        }
    }
}
