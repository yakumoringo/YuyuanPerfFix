using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;

namespace PerfDoctor
{
    // 0.13.30：文本输入判定同帧复用（默认关）。
    //
    // 原版 InputActionManager.UpdateKeys（反编译 Assembly-CSharp.decompiled.cs:231096-231120）
    // 每处理一个 keyListeners 列表前都要调一次 StoreUIManager.IsAnyTyping()。
    // IsAnyTyping（:206855-206862）先读 isTyping，再走 IsTextFieldFocused（:206826-206853），
    // 后者每次都要取 EventSystem.current、读当前选中对象，再做 TMP_InputField / InputField
    // 的 GetComponent。同一帧里选中对象没变时结果相同，所以按「帧号 + 当前选中对象引用」缓存。
    // 只替换 UpdateKeys 里这一处调用；按键按下/抬起判定与 SuppressHotkeys 读取时机都不变。
    // 开始/结束输入（StartTyping / StopTyping）时立即失效；EventSystem 缺失时回退原版。
    internal static class InputTypingCache
    {
        private static int _frame = -1;
        private static bool _value;
        private static GameObject _selected;
        private static bool _valid;

        internal static void Invalidate()
        {
            _frame = -1;
            _value = false;
            _selected = null;
            _valid = false;
        }

        internal static bool IsAnyTyping()
        {
            if (!Config.InputTypingCacheOn)
            {
                return StoreUIManager.IsAnyTyping();
            }

            EventSystem eventSystem = EventSystem.current;
            if ((object)eventSystem == null)
            {
                return StoreUIManager.IsAnyTyping();
            }

            GameObject selected = eventSystem.currentSelectedGameObject;
            int frame = Time.frameCount;
            if (_valid && _frame == frame && object.ReferenceEquals(selected, _selected))
            {
                return _value;
            }

            bool result = StoreUIManager.IsAnyTyping();
            _frame = frame;
            _selected = selected;
            _value = result;
            _valid = true;
            return result;
        }
    }

    [HarmonyPatch(typeof(InputActionManager), "UpdateKeys", new Type[] { typeof(List<KeyCode>) })]
    internal static class PInputUpdateKeysTypingCache
    {
        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            try
            {
                MethodInfo original = AccessTools.Method(typeof(StoreUIManager), "IsAnyTyping", new Type[0]);
                MethodInfo replacement = AccessTools.Method(typeof(InputTypingCache), "IsAnyTyping", new Type[0]);
                if ((object)original == null || (object)replacement == null)
                {
                    PerfDoctorMod.Log("input typing cache: 方法缺失，跳过改写");
                    return instructions;
                }

                List<CodeInstruction> list = new List<CodeInstruction>(instructions);
                int hits = 0;
                for (int i = 0; i < list.Count; i++)
                {
                    CodeInstruction instruction = list[i];
                    if ((instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt)
                        && object.Equals(instruction.operand, original))
                    {
                        list[i] = new CodeInstruction(OpCodes.Call, replacement);
                        hits++;
                    }
                }

                if (hits != 1)
                {
                    PerfDoctorMod.Log("input typing cache: 目标调用匹配 " + hits + " 次（预期 1），跳过改写");
                    return instructions;
                }

                return list;
            }
            catch (Exception transpileError)
            {
                PerfDoctorMod.Log("input typing cache: transpiler 失败，保持原版 " + transpileError.Message);
                return instructions;
            }
        }
    }

    [HarmonyPatch(typeof(StoreUIManager), "StartTyping", new Type[0])]
    internal static class PStoreUIStartTypingTextCache
    {
        static void Prefix()
        {
            InputTypingCache.Invalidate();
        }
    }

    [HarmonyPatch(typeof(StoreUIManager), "StopTyping", new Type[0])]
    internal static class PStoreUIStopTypingTextCache
    {
        static void Prefix()
        {
            InputTypingCache.Invalidate();
        }
    }
}
