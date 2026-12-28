using System;
using HarmonyLib;

namespace PerfDoctor
{
    // 0.13.23：写档抛点取证（临时探针，拿到栈即摘）。
    // 现场：某 WriteSlotFile 补丁抛 ArgumentException: JSON parse error: Invalid value.，
    // 被原版 SaveGame 的 catch(Exception) 泛化成「Slot file N unreadable」，堆栈只剩
    // PlayerStore.SaveGame_Patch47，看不到是哪个补丁抛的。Finalizer 的 __exception 保有
    // 原始异常，只读不改，原样返回，不影响后续 finalizer 与原版行为。
    [HarmonyPatch(typeof(PlayerStore), "WriteSlotFile")]
    internal static class SaveThrowProbe
    {
        [HarmonyFinalizer]
        [HarmonyPriority(Priority.High)]
        static Exception Finalizer(Exception __exception)
        {
            if (__exception != null)
            {
                try
                {
                    PerfDoctorMod.Log("write-slot throw: " + __exception);
                }
                catch
                {
                }
            }
            return __exception;
        }
    }
}
