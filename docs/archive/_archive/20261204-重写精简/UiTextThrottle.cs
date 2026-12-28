using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    /// <summary>
    /// 游戏自带的三处「每帧无条件写 TMP」的显示节流。
    /// 反编译实证（Assembly-CSharp.decompiled.cs）：
    ///   StoreCalendar.Update:143575     每帧 LocHelper×2~3 + 拼串 + dayTMP.text
    ///   StoreClientCounter.Update:143630 每帧把计数 ToString 写进 clientCounterTMP.text
    ///   StoreCreditDisplay.Update:143693 每帧 GetCash()+CreditIcon() 拼串写 creditDisplayText.text
    /// 三者都只用于显示，写一次就会把所在 canvas 标脏；改成 10Hz（每 6 帧）刷新，
    /// 数字最多迟 0.1 秒，交互与逻辑完全不动。时钟、动画、按钮不在白名单。
    /// </summary>
    internal static class UiTextThrottle
    {
        internal static bool Installed;
        internal static int Seen;
        internal static int Skipped;

        private static float _nextReport;

        internal static void Install(Harmony harmony)
        {
            if (Installed)
            {
                return;
            }

            Installed = true;
            PerfDoctorMod.Log("ui text throttle installed: everyN=" + Config.UiTextThrottleN);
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
                PerfDoctorMod.Log("ui text throttle: seen=" + Seen + " skipped=" + Skipped + " everyN=" + Config.UiTextThrottleN);
                Seen = 0;
                Skipped = 0;
            }
        }

        /// <summary>非刷新帧返回 true，Prefix 据此跳过整个 Update。</summary>
        internal static bool ShouldSkip()
        {
            if (!Config.UiTextThrottleOn)
            {
                return false;
            }

            Seen++;
            int n = Config.UiTextThrottleN;
            if (Time.frameCount % n == 0)
            {
                return false;
            }

            Skipped++;
            return true;
        }

        [HarmonyPatch(typeof(StoreCalendar), "Update")]
        private static class PatchCalendar
        {
            private static bool Prefix()
            {
                return !ShouldSkip();
            }
        }

        [HarmonyPatch(typeof(StoreClientCounter), "Update")]
        private static class PatchClientCounter
        {
            private static bool Prefix()
            {
                return !ShouldSkip();
            }
        }

        [HarmonyPatch(typeof(StoreCreditDisplay), "Update")]
        private static class PatchCreditDisplay
        {
            private static bool Prefix()
            {
                return !ShouldSkip();
            }
        }
    }
}
