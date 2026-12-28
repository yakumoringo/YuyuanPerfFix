using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    // 0.13.17：空壳物品根因取证（默认开，取证完即摘）。
    // 现场：Traits 的 Finalizer 只记了 identifier，异常类型与消息全部丢失。
    // 这里只包 ItemDirectory.CreateEmptyItem，记 identifier + 真实异常，然后原样抛出，
    // 不吞异常、不改返回值，物品目录行为与不带本补丁时逐项一致。
    [HarmonyPatch(typeof(ItemDirectory), "CreateEmptyItem", new Type[] { typeof(string) })]
    internal static class ShellRootProbe
    {
        static readonly HashSet<string> Seen = new HashSet<string>();

        static Exception Finalizer(string identifier, Exception __exception)
        {
            try
            {
                if (Config.SaveProbeOn && __exception != null && Seen.Add(identifier ?? "<null>"))
                {
                    PerfDoctorMod.Log("shell root: id=" + identifier
                        + " ex=" + __exception.GetType().FullName + ": " + __exception.Message);
                    PerfDoctorMod.Log("shell root stack: " + (__exception.StackTrace ?? "<none>"));
                }
            }
            catch { }
            return __exception;
        }
    }
}
