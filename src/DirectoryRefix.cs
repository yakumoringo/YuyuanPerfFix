using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine.SceneManagement;

namespace PerfDoctor
{
    // 返回主菜单时，新场景的目录需要重新注册。重置应紧靠目标 LoadScene，
    // 避免协程创建后等待或清理旧场景数据期间过早清空注册表。
    internal static class DirectoryRefix
    {
        internal static bool Installed;
        internal static bool Absent;
        internal static volatile bool Enabled = true;
        internal static bool Applied;

        internal static MethodBase FindTarget()
        {
            MethodInfo factory = AccessTools.Method(typeof(EscapeUIManager), "MainMenuWithAnalytics", Type.EmptyTypes);
            if (factory == null || factory.ReturnType != typeof(IEnumerator)) return null;
            MethodInfo move = AccessTools.EnumeratorMoveNext(factory);
            if (move == null || move.IsStatic || move.ReturnType != typeof(bool)
                || move.GetParameters().Length != 0 || move.DeclaringType == null
                || !typeof(IEnumerator).IsAssignableFrom(move.DeclaringType)) return null;
            return move;
        }

        internal static void InstallIfNeeded()
        {
            if (Installed || Absent) return;
            Harmony h = PerfDoctorMod.H;
            if (h == null) return;
            try
            {
                MethodBase target = FindTarget();
                MethodInfo patchMethod = AccessTools.Method(typeof(MenuDirReset), "Transpiler");
                if (target == null || patchMethod == null)
                {
                    Absent = true;
                    PerfDoctorMod.Log("dir refix absent: 无法定位迭代器状态机或补丁方法");
                    return;
                }
                Enabled = true;
                Patches info = Harmony.GetPatchInfo(target);
                bool found = false;
                if (info != null)
                {
                    foreach (Patch patch in info.Transpilers)
                    {
                        if (patch != null && patch.owner == h.Id && patch.PatchMethod == patchMethod)
                        {
                            found = true;
                            break;
                        }
                    }
                }
                if (!found) h.CreateClassProcessor(typeof(MenuDirReset)).Patch();
                info = Harmony.GetPatchInfo(target);
                bool installed = false;
                if (info != null)
                {
                    foreach (Patch patch in info.Transpilers)
                    {
                        if (patch != null && patch.owner == h.Id && patch.PatchMethod == patchMethod)
                        {
                            installed = true;
                            break;
                        }
                    }
                }
                Installed = installed && Applied;
                Absent = !Installed;
                PerfDoctorMod.Log(Installed
                    ? "dir refix: 已安装目标场景切换前重置"
                    : "dir refix absent: 补丁未安装或目标调用未安全匹配");
            }
            catch (Exception e)
            {
                Absent = true;
                PerfDoctorMod.Log("dir refix absent: " + e.GetType().Name + ": " + e.Message);
            }
        }

        // OnDisable 先关闭辅助调用，再由调用方按 Harmony ID 卸载补丁。
        internal static void Uninstall()
        {
            Enabled = false;
            Installed = false;
            Absent = false;
            Applied = false;
        }

        internal static void LoadMenu(string scene, LoadSceneMode mode)
        {
            if (string.Equals(scene, "EmporiumMenu", StringComparison.Ordinal) && mode == LoadSceneMode.Single)
            {
                ResetBeforeLoad();
            }
            SceneManager.LoadScene(scene, mode);
        }

        internal static void ResetBeforeLoad()
        {
            if (!Enabled || !Config.DirRefixOn) return;
            try
            {
                DirectoryMaster.Reset();
                PerfDoctorMod.Log("dir refix: 加载主菜单前已重置目录注册表");
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("dir refix reset failed: " + e.GetType().Name + ": " + e.Message);
            }
        }
    }

    [HarmonyPatch]
    internal static class MenuDirReset
    {
        [HarmonyPrepare]
        static bool Prepare()
        {
            try
            {
                MethodBase target = DirectoryRefix.FindTarget();
                if (target != null)
                {
                    DirectoryRefix.Enabled = true;
                    return true;
                }
                PerfDoctorMod.Log("dir refix absent: 无法定位 MainMenuWithAnalytics 的 MoveNext");
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("dir refix absent: 状态机解析失败 " + e.GetType().Name + ": " + e.Message);
            }
            return false;
        }

        [HarmonyTargetMethod]
        static MethodBase TargetMethod()
        {
            return DirectoryRefix.FindTarget();
        }

        [HarmonyTranspiler]
        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> original = new List<CodeInstruction>(instructions);
            DirectoryRefix.Applied = false;
            try
            {
                MethodInfo load = AccessTools.Method(typeof(SceneManager), "LoadScene",
                    new Type[] { typeof(string), typeof(LoadSceneMode) });
                MethodInfo replacement = AccessTools.Method(typeof(DirectoryRefix), "LoadMenu",
                    new Type[] { typeof(string), typeof(LoadSceneMode) });
                if (load == null || replacement == null || load.ReturnType != typeof(void) || !load.IsStatic
                    || replacement.ReturnType != typeof(void) || !replacement.IsStatic)
                {
                    PerfDoctorMod.Log("dir refix skipped: 无法定位准确的 LoadScene 或重置方法");
                    return original;
                }
                int matchCount = 0;
                int loadCount = 0;
                int matchIndex = -1;
                for (int i = 0; i < original.Count; i++)
                {
                    CodeInstruction instruction = original[i];
                    if (instruction.opcode != OpCodes.Call || !load.Equals(instruction.operand)) continue;
                    loadCount++;
                    if (i < 2 || original[i - 2].opcode != OpCodes.Ldstr
                        || !string.Equals(original[i - 2].operand as string, "EmporiumMenu", StringComparison.Ordinal)
                        || original[i - 1].opcode != OpCodes.Ldc_I4_0) continue;
                    matchCount++;
                    matchIndex = i - 2;
                }
                if (matchCount != 1 || loadCount != 1)
                {
                    PerfDoctorMod.Log("dir refix skipped: 目标调用匹配 " + matchCount
                        + " 次，同签名调用 " + loadCount + " 次");
                    return original;
                }
                CodeInstruction first = original[matchIndex];
                CodeInstruction mode = original[matchIndex + 1];
                CodeInstruction call = original[matchIndex + 2];
                if (first.blocks.Count != 0 || mode.blocks.Count != 0 || call.blocks.Count != 0)
                {
                    PerfDoctorMod.Log("dir refix skipped: 目标调用处存在无法安全迁移的控制流或异常块");
                    return original;
                }
                List<CodeInstruction> result = new List<CodeInstruction>(original);
                CodeInstruction copiedCall = new CodeInstruction(call);
                copiedCall.operand = replacement;
                result[matchIndex + 2] = copiedCall;
                DirectoryRefix.Applied = true;
                PerfDoctorMod.Log("dir refix: 已匹配主菜单 LoadScene 调用");
                return result;
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("dir refix skipped: IL 检查失败 " + e.GetType().Name + ": " + e.Message);
                return original;
            }
        }
    }
}
