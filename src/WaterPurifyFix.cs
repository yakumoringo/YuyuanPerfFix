using System;
using HarmonyLib;

namespace PerfDoctor
{
    // C5：净水后「水质条件」不刷新（功能修复）
    //
    // 反编译：反编译/decomp/asm/Assembly-CSharp.decompiled.cs:69420 PurifyToBaseWater(GameItem container)
    //   末尾只调 WaterFeatureHelper.SetPresumedPurity(container, GetWaterPurity(container))（:68349），
    //   后者设 fakeCondition（:68353）后走 UpdateWaterFeature(container, isExpose:false)（:68310）：
    //   此时 customIntValue1 已被改成新纯度，与 GetWaterPurity 相等 → 走 :68323 的「匹配」分支，
    //   该分支只把 isFeatureMatch 置 true，不再写 realCondition（写 realCondition 的只有 :68332 的
    //   「不匹配」分支），于是 realCondition 与 valueModifier 停留在净水前的脏水状态。
    //   后果：暴露检查/报价按旧条件走（:139133 GetCurrentItemCondition → IsExposed() ? realCondition : fakeCondition），
    //   物品被视为仍是脏水、按旧修正值卖，并连带影响回头客/声望判定。
    //
    // 做法：净水成功后把 realCondition 同步成「当前纯度对应的水条件」，并把 valueModifier 归零
    // （原版 InitWaterFeature :68282 建的净水特性就是 realCondition = GetConditionFromPurity(purity)、
    // valueModifier 保持默认 0，这里对齐同一终态）。只写这两个字段，不改液体量、不改价格公式、
    // 不改显示名的计算来源。关掉 perf_water_purify_fix 即完全回到原版。
    // 挂载走 ManualPatch：目标缺席只跳过本项，不让整包 PatchAll 失败。
    internal static class WaterPurifyFixPatch
    {
        internal static void Postfix(GameItem container)
        {
            if (!Config.WaterPurifyOn) return;
            try
            {
                if ((object)container == null) return;
                if (!container.IsTag("LIQUID_CONTAINER_TAG")) return;
                ItemFeature feature = WaterFeatureHelper.GetWaterFeature(container);
                if ((object)feature == null) return;
                int purity = WaterHelper.GetWaterPurity(container);
                feature.realCondition = WaterFeatureHelper.GetConditionFromPurity(purity);
                feature.SetValueModifier(0);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("water purify fix: 同步水质条件失败，忽略 " + e.Message);
            }
        }
    }
}
