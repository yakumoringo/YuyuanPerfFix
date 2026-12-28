using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace PerfDoctor
{
    // Only the immediately discarded empty list is eligible; all business IL stays in place.
    //
    // 0.13.7 双版本适配（静态取证见 _archive 与本轮报告）：
    //   稳定版 0.46D：ValidateSelectLocked 内有一处 `new List<GridShape>();` 表达式语句
    //     （decomp_game/Assembly-CSharp.decompiled.cs:202189），对应
    //     stable_GameItemElement.il:1815 `newobj List<GridShape>::.ctor()` + :1816 `pop`。
    //   测试版 1.0.0.16：同方法 Code size 1241，方法体内 newobj 只有 3 处
    //     （2×Vector2、1×Action<GameItem>，均不后接 pop），全程序集不存在
    //     List<GridShape>::.ctor —— 上游已删掉这条死分配，本补丁在测试版没有可改的指令。
    //
    // 三分支：
    //   A 模式（稳定版）：命中唯一 newobj+pop → 换成本类 Allocate()。
    //   B 模式（测试版）：版本号可读（ModGameVersion 只存在于测试版）且 0 命中 →
    //     记一条「按设计跳过，上游已移除」后原样返回。
    //   C 模式：版本号读不到、命中数也不是 0/1 → 记「未识别形状，未打补丁」后原样返回。
    // 任何分支都必须留日志，不得静默。
    [HarmonyPatch(typeof(GameItemElement), "ValidateSelectLocked", new Type[] { typeof(bool) })]
    internal static class DeadListAllocationFix
    {
        // 1.0.1.5 的 ValidateSelectLocked:228716 已无该分配。跳过注册，
        // 避免同一方法每次被其他模组重新打补丁时又复制和扫描整段 IL。
        static bool Prepare()
        {
            if (Version != "1.0.1.5") return true;
            PerfDoctorMod.Log("DeadListAllocationFix skipped by design (game 1.0.1.5): upstream removed the empty list");
            return false;
        }

        static string _version;

        internal static string Version
        {
            get
            {
                if (_version == null)
                {
                    _version = WaterInitGuard.ReadGameVersion();
                }
                return _version;
            }
        }

        internal static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> code = new List<CodeInstruction>(instructions);
            ConstructorInfo constructor = typeof(List<GridShape>).GetConstructor(Type.EmptyTypes);
            int match = -1;
            int matches = 0;
            for (int i = 0; i + 1 < code.Count; i++)
            {
                if (code[i].opcode == OpCodes.Newobj && Equals(code[i].operand, constructor)
                    && code[i + 1].opcode == OpCodes.Pop)
                {
                    match = i;
                    matches++;
                }
            }

            if (matches == 1)
            {
                MethodInfo allocate = AccessTools.Method(typeof(DeadListAllocationFix), "Allocate");
                // Mutate only opcode/operand: original labels, exception blocks and pop stay attached.
                code[match].opcode = OpCodes.Call;
                code[match].operand = allocate;
                PerfDoctorMod.Log("DeadListAllocationFix matched (mode A, game " + Version
                    + "): 1 discarded List<GridShape>; runtime switch enabled");
                return code;
            }

            if (matches == 0)
            {
                if (Version != "unknown")
                {
                    // 测试版：上游已把空 List 删掉，补丁没有作用点；这不是失败。
                    PerfDoctorMod.Log("DeadListAllocationFix skipped by design (mode B, game " + Version
                        + "): upstream removed the empty List<GridShape>; expected 1 newobj/pop, found 0; runtime switch inert");
                }
                else
                {
                    PerfDoctorMod.Log("DeadListAllocationFix skipped (mode C, version unknown): expected 1 empty List<GridShape> newobj/pop, found 0; nothing patched");
                }
                return code;
            }

            PerfDoctorMod.Log("DeadListAllocationFix skipped (mode C, game " + Version
                + "): unexpected shape, found " + matches + " empty List<GridShape> newobj/pop; nothing patched");
            return code;
        }

        private static List<GridShape> Allocate()
        {
            return Config.DeadListFixOn ? null : new List<GridShape>();
        }
    }
}
