using System.Collections.Generic;
using HarmonyLib;

namespace PerfDoctor
{
    // 票 E1-T1：WaterHelper.IsEmpty（Assembly-CSharp.decompiled.cs:69322-69336）
    // 挂在液体容器每秒化学结算链上，实测单帧 131423 次、≈109.2ms、≈9.46MB 分配：
    //   EmporiumEntry.Update:220560 → containerTempTick:33757
    //   → ChemicalHelper.HandleTemperatureReaction:33976 → WaterHelper.IsEmpty:69322
    //
    // 原实现对 23 个 Liquid 逐个做：
    //     gameItem.GetTagReadonly(liquid.currentPart).GetInt()
    // 而 GetTagReadonly(:199951) = modifiedState.GetTag(tag).Clone()；
    // TagState.Clone(:203587) 每次 new TagState + SetEnabled + Set(复制 6 个值字段)。
    // 拿到的对象只为读一个 intImmediately 丢弃，克隆纯属浪费。
    //
    // 等价性：
    //   1) GetTag 内部 InitTagString(:203772) 在标签缺失时会 dict.Add 建条目，
    //      这个副作用必须保留（后续 IsTag 是否命中就靠它），所以仍然调 GetTag；
    //   2) TagState.GetInt(:203641) 就是 return valueInt，这里直接读字段，
    //      与原版经 Clone 后读值等价（Set 会完整复制 valueInt）；
    //   3) IsEmpty 的返回值只被调用方当布尔用，不持有 TagState 引用、不写回，
    //      所以省掉 Clone 不改变任何可观察状态；
    //   4) gameItem 为 null 或 modifiedState 为 null 时原版会抛 NRE，
    //      这里故意 return true 交还原版，保持异常行为一致。
    //
    // 用 Prefix 整体替换而不是 Transpiler：原方法只有 5 行，Prefix 可读、可开关，
    // 出问题 return true 立刻回原版；改 IL 栈既难写又难验。
    [HarmonyPatch(typeof(WaterHelper), "IsEmpty", new System.Type[] { typeof(GameItem) })]
    internal static class PWaterHelperIsEmpty
    {
        static bool Prefix(GameItem gameItem, ref bool __result)
        {
            if (!Config.WaterDirectOn) return true;
            if ((object)gameItem == null) return true;
            TagSystem ts = gameItem.modifiedState;
            if ((object)ts == null) return true;

            // 与原版第一行同一判定：不是液体容器直接算空。
            if (!gameItem.IsTag("LIQUID_CONTAINER_TAG"))
            {
                __result = true;
                return false;
            }

            // 0.1.23：命中分支不再调 ts.GetTag。
            // 0.1.22 的做法是逐个调 GetTag，靠 Tags.cs 的 Prefix 省掉一次哈希；
            // 但每调一次仍要过一次 Harmony 绕行，实测 475 次/秒的 IsEmpty、每次 36 个液体部位，
            // 等于每秒 1.7 万次补丁绕行，PerfWatch 把这 9.6ms/秒 + 10.2ms/秒分别记在
            // IsEmpty 与 GetTag 名下。这里直接在原地查 dict，命中就完全不走绕行；
            // 只有缺条目时才调 GetTag，保留「首次访问建条目并有显示名」的原生副作用。
            Dictionary<string, TagState> d = ts.dict;
            List<Liquid> liquids = Liquid.Liquids;
            int n = liquids.Count;
            for (int i = 0; i < n; i++)
            {
                Liquid liquid = liquids[i];
                TagState st;
                if (d == null || !d.TryGetValue(liquid.currentPart, out st))
                {
                    st = ts.GetTag(liquid.currentPart);
                }
                if ((object)st != null && st.valueInt > 0)
                {
                    __result = false;
                    return false;
                }
            }
            __result = true;
            return false;
        }
    }
}
