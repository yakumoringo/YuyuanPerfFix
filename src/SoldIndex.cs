using System;
using System.Collections.Generic;
using HarmonyLib;

namespace PerfDoctor
{
    // 0.6.0 合并：卖出物品查找索引。
    //
    // 来源：sold_stock_optimizer v0.1.3（B 组 15 家里唯一「售货路径值得做」的正例，
    // 评论区无缺陷反馈、只有「极大缓解售货卡顿」，见
    // .scratch/择优并入/reports/B组-无更新模组-缺陷审查.md:19）。只取它的查表思路，
    // 同 mod 另两处激进改动明确不采用：跳过 soldElement.Validate、把清理列表换成 items 原始字段。
    //
    // 原版代价（反编译 反编译/decomp/asm/Assembly-CSharp.decompiled.cs）：
    //   :221693 EmporiumEntry.GetItemFromSoldElement 每次都走 soldElement.childItems；
    //   :194749 GameGridInventory.childItems 是 `new List<GameItem>(items)`，
    //           即每次调用都复制整张背包再线性找 uniqueId；
    //   :141617 SoldItem.GetGameItem 在售后结算、化学反馈、投诉判定里反复调它。
    //   卖出物品一多就是「每次一份整表拷贝 + O(n) 扫描」堆在结算路径上。
    //
    // 本类只做查表：首次调用建 uniqueId → 物品的索引，命中直接返回同一个对象。
    // 与原版对齐的三处细节：
    //   1) 第一个匹配优先——建索引时重复 uniqueId 只收第一个，遍历顺序与原版一致；
    //   2) 物品被移出卖出区后原版返回 null 并打一条警告，所以命中项要复核
    //      parentInventory 仍是这只背包（原版 Expel(:196342) 会清 parent），
    //      复核不过一律交还原版，绝不凭索引返回旧对象；
    //   3) 只加速「查」，不跳过任何校验、不改结算顺序、不碰清理列表。
    //
    // 失效：背包实例变化（换店/重开档）、读档完成（FireOnGameLoadedInit）、命中复核失败。
    // 卖出区新增物品不会进索引，代价只是回落到原版扫描，结果不受影响。
    internal static class SoldIndex
    {
        static GameGridInventory _bag;
        static Dictionary<int, GameItem> _index;
        static int _builds;

        internal static void Reset()
        {
            _bag = null;
            _index = null;
        }

        internal static bool TryFind(GameGridInventory bag, int uniqueId, out GameItem found)
        {
            found = null;
            if ((object)bag == null) return false;
            if ((object)_bag != (object)bag || _index == null) Build(bag);

            GameItem hit;
            if (!_index.TryGetValue(uniqueId, out hit))
            {
                // 未命中：自己扫一遍并顺手补进索引。成本与原版同量级（同样是取一份
                // childItems 拷贝 + 首个匹配），但之后这件物品就能命中。
                return ScanAndCache(bag, uniqueId, out found);
            }
            if ((object)hit == null) return false;
            // 原版此时会扫完整个列表返回 null；这里放手让原版给出同样的结果。
            if ((object)hit.parentInventory != (object)bag) return false;
            found = hit;
            return true;
        }

        // 与原版 GetItemFromSoldElement 同序同判：取 childItems 拷贝，逐件比 uniqueId，
        // 第一个匹配即返回。找不到就返回 false，让原版自己去打那条警告。
        static bool ScanAndCache(GameGridInventory bag, int uniqueId, out GameItem found)
        {
            found = null;
            List<GameItem> items = bag.childItems;
            for (int i = 0; i < items.Count; i++)
            {
                GameItem it = items[i];
                if ((object)it == null) continue;
                if (it.uniqueId != uniqueId) continue;
                if (!_index.ContainsKey(uniqueId)) _index.Add(uniqueId, it);
                found = it;
                return true;
            }
            return false;
        }

        static void Build(GameGridInventory bag)
        {
            _bag = bag;
            List<GameItem> items = bag.childItems;
            _index = new Dictionary<int, GameItem>(items.Count);   // 按实际件数预分配，避免扩容重哈希
            int dup = 0;
            for (int i = 0; i < items.Count; i++)
            {
                GameItem it = items[i];
                if ((object)it == null) continue;
                if (_index.ContainsKey(it.uniqueId))
                {
                    dup++;
                    continue;
                }
                _index[it.uniqueId] = it;
            }
            _builds++;
            PerfDoctorMod.Log("sold index: built #" + _builds + " items=" + items.Count
                + " keys=" + _index.Count + (dup > 0 ? " dup=" + dup : ""));
        }
    }

    // 命中即返回同一对象；任何异常都 return true 交还原版（结算路径不能被我方打断）。
    [HarmonyPatch(typeof(EmporiumEntry), "GetItemFromSoldElement", new Type[] { typeof(int) })]
    internal static class SoldIndexPatch
    {
        static bool Prefix(EmporiumEntry __instance, int itemUniqueId, ref GameItem __result)
        {
            if (!Config.SoldIndexOn) return true;
            try
            {
                if ((object)__instance == null) return true;
                if ((object)__instance != (object)EmporiumEntry.Instance) return true;
                GameGridInventory bag = __instance.soldElement;
                if ((object)bag == null) return true;

                GameItem hit;
                if (!SoldIndex.TryFind(bag, itemUniqueId, out hit)) return true;
                __result = hit;
                return false;
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("sold index prefix error: " + e.GetType().Name + ": " + e.Message);
                return true;
            }
        }
    }

    // 读档完成后背包全部重建，索引跟着作废。
    [HarmonyPatch(typeof(ModHook), "FireOnGameLoadedInit", new Type[0])]
    internal static class SoldIndexResetPatch
    {
        static void Postfix()
        {
            SoldIndex.Reset();
        }
    }
}
