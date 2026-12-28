using System;
using HarmonyLib;

namespace PerfDoctor
{
    // 读档窗口状态（只做状态位，不做计时）。
    //
    // 用途：ShopCache 在容器正被逐条填充时不能返回同一帧的旧清单。0.12.0 起计时与
    // 分段统计全部移出本模组，这里只保留「现在是否在读档」这一个布尔。
    internal static class LoadPhase
    {
        internal static bool Active;
    }

    // 整个读档流程（PlayerStore.LoadGame，Assembly-CSharp.decompiled.cs:98451）。
    [HarmonyPatch(typeof(PlayerStore), "LoadGame", new Type[0])]
    internal static class LoadPhasePatch
    {
        static void Prefix()
        {
            LoadPhase.Active = true;
            // 0.13.40：读档进度条只在 LoadGame 期间显示；新开档/转场不走这里。
            LoadProgressOverlay.NotifyLoadStart();
        }

        static void Finalizer()
        {
            LoadPhase.Active = false;
            LoadProgressOverlay.NotifyLoadEnded();
        }
    }
}
