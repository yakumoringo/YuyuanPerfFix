using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace PerfDoctor
{
    /// <summary>
    /// 装饰性 HUD 的隔帧标脏闸门。
    /// 0.1.54：根因线索来自 canvas dirty 探针——稳态每帧仅 6 个图元被标脏，
    /// 名字恒为 Node*（theme framework 的装饰节点）、OverFill0/1（DietMod 需求条）、
    /// Text (TMP)（少量数值文本）。它们每帧无条件重写同一份内容，
    /// 却让整块 150k 图元的 canvas 每帧重建（PlayerUpdateCanvases 16ms）。
    /// 这里只对白名单名字的 Graphic 生效：奇数帧跳过 SetVerticesDirty，
    /// 让这些纯装饰/纯数值图元按 30Hz 刷新，其余 UI（按钮、窗口、列表）完全不动。
    /// </summary>
    internal static class UiDirtyThrottle
    {
        internal static bool Installed;
        internal static int Seen;
        internal static int Skipped;

        private static float _nextReport;

        /// <summary>
        /// 补丁本身靠程序集 PatchAll（PerfDoctorMod 装载时由游戏调用）装上，
        /// 这里只负责记录「开关已生效」，并把实际间隔写进日志，便于验收。
        /// </summary>
        internal static void Install(Harmony harmony)
        {
            if (Installed)
            {
                return;
            }

            Installed = true;
            PerfDoctorMod.Log("ui dirty throttle installed: everyN=" + Config.UiDirtyThrottleN);
        }

        internal static void Tick()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _nextReport)
            {
                return;
            }

            _nextReport = now + 30f;
            if (Seen > 0 || Skipped > 0)
            {
                PerfDoctorMod.Log("ui dirty throttle: seen=" + Seen + " skipped=" + Skipped + " everyN=" + Config.UiDirtyThrottleN);
                Seen = 0;
                Skipped = 0;
            }
        }

        /// <summary>白名单：装饰节点与需求条，不碰任何可交互控件。</summary>
        internal static bool IsThrottled(Graphic graphic)
        {
            if (Config.UiDirtyThrottleAll)
            {
                return true;
            }

            GameObject go = graphic.gameObject;
            string name = go.name;
            if (name.StartsWith("Node"))
            {
                return true;
            }

            if (name.StartsWith("OverFill"))
            {
                return true;
            }

            return false;
        }

        /// <summary>命中白名单且当前帧不该刷新时返回 true（调用方 Prefix 返回 false 跳过）。</summary>
        internal static bool ShouldSkip(Graphic graphic)
        {
            if (!Config.UiDirtyThrottleOn)
            {
                return false;
            }

            if (!IsThrottled(graphic))
            {
                return false;
            }

            Seen++;
            int n = Config.UiDirtyThrottleN;
            if (Time.frameCount % n == 0)
            {
                return false;
            }

            Skipped++;
            return true;
        }

        [HarmonyPatch(typeof(Graphic), "SetVerticesDirty")]
        private static class PatchGraphicVertices
        {
            private static bool Prefix(Graphic __instance)
            {
                return !ShouldSkip(__instance);
            }
        }

    }
}
