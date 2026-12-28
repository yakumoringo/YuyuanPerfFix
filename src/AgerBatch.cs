// AgerBatch.cs —— 催陈器陈化合并（同一物品的连续陈化合成一次写入，数值完全一致）
//
// 靶点 1：WineHelper.OnAgeWine(GameItem item)   Assembly-CSharp.decompiled.cs:71285
//   public static void OnAgeWine(GameItem item)
//   {
//       if (!item.IsTag("WINE_COUNTERFEIT_TAG"))
//           AgableHelper.OnAge(item);
//   }
//
// 靶点 2：AgableHelper.OnAge(GameItem item)     Assembly-CSharp.decompiled.cs:26414
//   item.ModifyTag("AGE_INT", s => { s.Enable().SetInt(s.GetInt() + 1); });   // skipValidate 默认 false
//   int mod = item.IsTag("AGE_VALUE_MOD_PER_DAY_INT")
//       ? item.GetTagReadonly("AGE_VALUE_MOD_PER_DAY_INT").GetInt() : 3;
//   item.unitValue += mod;
//
// 调用点：催陈器每日结算（Assembly-CSharp.decompiled.cs:84452-84459）对同一个酒瓶连续调用
//   agingDays 次（for num = 0; num < agingDays; num++），每个瓶子再套一层，
//   所以一个「4 瓶 × 90 天」的催陈器单次结算就是 360 次 ModifyTag + 360 次 unitValue 加法。
//
// 本补丁只把「同一个物品的连续 N 次陈化」合成一次写入：
//   AGE_INT  += N          （与原版 N 次 +1 的结果完全相同）
//   unitValue += N * mod    （mod 的取法与原版逐字一致）
// 伪造标签的酒瓶照旧不陈化。数值、标签内容、结算顺序都不变，变的只是写入次数。
//
// 何时落盘（必须保证「不会跨帧延迟」影响别处读到 AGE_INT）：
//   · 换成另一个物品 —— 前一个物品先落盘
//   · 跨帧          —— 上一帧攒下的先落盘
//   · 催陈器结算结束 —— MachineHelper.OnMachineActioned 的 Postfix 落盘
//   · 关闭开关      —— Config.Set("ager_batch", false) 里调用 Flush()
//   · 模组卸载      —— PerfDoctorMod.OnDisable 里调用 Flush()
// 任何一步抛异常都会 Flush 清空累积值，并退化为「逐次调原版」，绝不吞掉陈化天数。
//
// 开关：ager_batch（默认开；关掉后 Prefix 首行返回 true，走原版逐次调用）。

using System;
using HarmonyLib;

namespace PerfDoctor
{
    [HarmonyPatch(typeof(WineHelper), "OnAgeWine")]
    internal static class AgerBatchAgePatch
    {
        // 正在累积的物品与已累积的天数。
        static GameItem _item;
        static int _days;
        static int _frame = -1;
        // 只有催陈器（MachineWineRack）的连续陈化循环才延迟落盘；
        // 其它单次 OnAgeWine 调用必须当场写，避免物品在下一帧前被移除后丢天数。
        static bool _inRack;
        static int _rackFrame = -1;

        // 任一次写入失败后永久退化为原版逐次调用，不再累积。
        internal static bool Degraded;

        // 批量写入的委托体：委托只在类型初始化时创建一次，
        // 避免每个瓶子 Flush 都新分配一个闭包；天数放在实例字段里。
        sealed class AgeWriter
        {
            internal int Days;
            internal void Apply(TagState state)
            {
                state.Enable().SetInt(state.GetInt() + Days);
            }
        }

        static readonly AgeWriter Writer = new AgeWriter();
        static readonly Action<TagState> WriteAge = Writer.Apply;

        static bool Prefix(GameItem item)
        {
            if (!Config.AgerBatchOn || Degraded || (object)item == null)
            {
                return true; // 走原版
            }
            if (!_inRack || UnityEngine.Time.frameCount != _rackFrame)
            {
                return true; // 非催陈器连续循环，当场写原版
            }
            try
            {
                // 伪造标签的酒瓶原版不会陈化，这里直接不动累积。
                if (item.IsTag("WINE_COUNTERFEIT_TAG"))
                {
                    Flush();
                    return false;
                }

                int frame = UnityEngine.Time.frameCount;
                if ((object)_item != null && ((object)_item != (object)item || frame != _frame))
                {
                    Flush();
                }

                _item = item;
                _frame = frame;
                _days++;
                return false;
            }
            catch (Exception e)
            {
                Degraded = true;
                PerfDoctorMod.Log("ager batch: 累积失败，已永久交还原版 " + e.Message);
                return true;
            }
        }

        internal static void BeginRack()
        {
            _inRack = true;
            _rackFrame = UnityEngine.Time.frameCount;
        }

        /// <summary>催陈器循环结束：落盘并退出批处理窗口。任何路径都必须能安全调用。</summary>
        internal static void EndRack()
        {
            Flush();
            _inRack = false;
            _rackFrame = -1;
        }

        /// <summary>把累积的天数一次写进物品。任何路径都必须能安全调用。</summary>
        internal static void Flush()
        {
            GameItem item = _item;
            int days = _days;
            _item = null;
            _days = 0;
            _frame = -1;

            if ((object)item == null || days <= 0)
            {
                return;
            }

            try
            {
                // 与原版 AgableHelper.OnAge 逐字等价，只是把 N 次 +1 合成一次 +N。
                Writer.Days = days;
                item.ModifyTag(AgableHelper.AGE_INT, WriteAge);
                int mod = item.IsTag(AgableHelper.AGE_VALUE_MOD_PER_DAY_INT)
                    ? item.GetTagReadonly(AgableHelper.AGE_VALUE_MOD_PER_DAY_INT).GetInt()
                    : AgableHelper.DEFAULT_AGE_VALUE_MOD_PER_DAY;
                item.unitValue += (long)days * (long)mod;
            }
            catch (Exception e)
            {
                // 批量写入失败：退回逐次调用原版，保证天数不丢。
                Degraded = true;
                PerfDoctorMod.Log("ager batch: 合并写入失败，退回原版逐次调用 " + e.GetType().Name + ": " + e.Message);
                try
                {
                    for (int i = 0; i < days; i++)
                    {
                        AgableHelper.OnAge(item);
                    }
                }
                catch (Exception e2)
                {
                    PerfDoctorMod.Log("ager batch: 退回原版也失败，本次 " + days + " 天丢失 " + e2.GetType().Name + ": " + e2.Message);
                }
            }
        }

        // 兜底：离开累积所属的那一帧后立刻落盘。
        // 催陈器主循环（:84452-84459）结束时 OnMachineActioned 会立即落盘；
        // 但酒瓶催陈机的每周期回调（:70990 onCycleEndSlotItemFunc）只调一次 OnAgeWine，
        // 没有后续事件，靠这个方法保证那一两天不会滞留到下次调用。
        internal static void FlushIfStale()
        {
            if (_inRack && UnityEngine.Time.frameCount != _rackFrame)
            {
                EndRack();
            }
            if (_days > 0 && UnityEngine.Time.frameCount != _frame)
            {
                Flush();
            }
        }

        internal static void Reset()
        {
            _item = null;
            _days = 0;
            _frame = -1;
            _inRack = false;
            _rackFrame = -1;
        }
    }

    // 催陈器循环开始前打窗口标记；GetAgingDays 只被 MachineWineRack 的催陈循环调用。
    [HarmonyPatch(typeof(MachineWineRack), "GetAgingDays")]
    internal static class AgerBatchRackPatch
    {
        static void Prefix()
        {
            try { AgerBatchAgePatch.BeginRack(); }
            catch (Exception e) { PerfDoctorMod.Log("ager batch: rack hook failed " + e.Message); }
        }
    }

    // 催陈器结算结束时落盘，保证本帧读 AGE_INT 的后续逻辑看到的是最终天数。
    [HarmonyPatch(typeof(MachineHelper), "OnMachineActioned")]
    internal static class AgerBatchFlushPatch
    {
        static void Postfix()
        {
            try { AgerBatchAgePatch.EndRack(); }
            catch (Exception e) { PerfDoctorMod.Log("ager batch: flush hook failed " + e.Message); }
        }
    }
}
