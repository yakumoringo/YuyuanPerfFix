using System;
using System.Collections.Generic;
using HarmonyLib;

namespace PerfDoctor
{
    // 0.2.0 新增（原版 BUG 修复，不改任何数值）：
    //   ChemicalHelper.HandleBoilingReaction（反编译 Assembly-CSharp.decompiled.cs:34024-34052）
    //
    // 原版方法体：判空 → 遍历所有可蒸发液体，温度超过沸点就按 2%（至少 100）扣量 → 最后
    // **无条件 return 1**。返回值只被 HandleTemperatureReaction(:33976) 用来判断
    // 「这次结算有没有东西变了」，>0 就调 WaterFeatureHelper.OnLiquidChanged + 界面重绘。
    // 恒定返回 1 意味着：任何非空液体容器，每秒都被当成「刚变化」，于是
    //   · 每秒对每个容器跑一遍 OnLiquidChanged（含 UI 刷新）
    //   · 夜间结算跑 360 轮 = 每个容器 360 次无意义重算
    // 这正是工坊「Sleep Lag Optimizer」指出的那处修复（其 v1.6.1 的
    // HandleBoilingReactionFixPatch 用的也是「真的蒸发了才返回 1」）。
    //
    // 本实现的等价性：
    //   1) 判空、遍历顺序、2% 与 100 的下限、超量夹取、skipValidate:true、
    //      ModifyTag 的键（Liquid.GetCurrentPartFromId(liquid.identifier)）全部逐项照抄；
    //   2) 温度每次循环内重读，与原版一致（ModifyTag 可能触发校验回调改温度）；
    //   3) 只有「确实写入了不同的量」才算发生变化，此时返回 1，与原版完全相同；
    //      没有任何液体沸腾时返回 0，唯一差别是省掉那次无意义的 OnLiquidChanged；
    //   4) 不吞异常、不改变调用栈语义：判空仍直接调 WaterHelper.IsEmpty。
    [HarmonyPatch(typeof(ChemicalHelper), "HandleBoilingReaction", new Type[] { typeof(GameItem) })]
    internal static class PBoilingReactionFix
    {
        static bool Prefix(GameItem container, ref int __result)
        {
            if (!Config.BoilingFixOn) return true;
            if ((object)container == null) return true;   // 交还原版，异常行为保持一致

            if (WaterHelper.IsEmpty(container))
            {
                __result = 0;
                return false;
            }

            bool changed = false;
            List<Liquid> liquids = Liquid.Liquids;
            TagSystem tags = container.modifiedState;
            if ((object)tags == null) return true;          // 无标签容器：交还原版产生同样的异常/行为
            Dictionary<string, TagState> dict = tags.dict;
            if (dict == null) return true;                  // dict 损坏时也让原版自己抛
            for (int i = 0; i < liquids.Count; i++)
            {
                Liquid liquid = liquids[i];
                if (!liquid.isEvaporative) continue;
                // 0.13.8：原版每轮两次 GetTagReadonly（各自 Clone 一份 TagState），单容器一次结算
                // 最多 36 液体 × 2 次分配；这里改直读 dict（与 Tags.cs / WaterHelperDirect.cs 同一手法），
                // 未命中仍走 GetTag 保留 InitTagString 建条目的副作用。读取即刻转成数值，无别名风险。
                TagState tempState = ReadTag(tags, dict, "CONTAINER_TEMP_TAG");
                if (!(tempState.valueDouble > liquid.boilingPoint)) continue;

                TagState amountState = ReadTag(tags, dict, liquid.currentPart);
                int originalAmount = amountState.valueInt;
                int amountToRemove = (int)((double)originalAmount * 0.02);
                amountToRemove = Math.Max(amountToRemove, 100);
                if (amountToRemove > originalAmount) amountToRemove = originalAmount;

                // 0 减 0 是空写：原版会照样写一次，但结果不变，不算「发生了变化」。
                if (originalAmount > 0 && amountToRemove > 0) changed = true;

                container.ModifyTag(Liquid.GetCurrentPartFromId(liquid.identifier), (TagState state) =>
                {
                    state.Enable().SetInt(originalAmount - amountToRemove);
                }, skipValidate: true);
            }

            __result = changed ? 1 : 0;
            return false;
        }

        // 命中直接返回字典里的同一个 TagState；未命中调 GetTag，保留原版 InitTagString 建条目。
        static TagState ReadTag(TagSystem tags, Dictionary<string, TagState> dict, string tag)
        {
            TagState state;
            if (dict.TryGetValue(tag, out state)) return state;
            return tags.GetTag(tag);
        }
    }
}
