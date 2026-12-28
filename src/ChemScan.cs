using System;
using HarmonyLib;

namespace PerfDoctor
{
    // C1：化学反馈判定「一次调用只扫一遍液体」
    //
    // 反编译：反编译/decomp/asm/Assembly-CSharp.decompiled.cs:33419 GetItemFeedbackLevel(GameItem item)
    //   在一次调用里依次走 GetPurityGradeDifference、IsLethal(:33319)、IsToxic(:33341)、
    //   IsBirthControl(:33361)、IsSynaprest(:33352)、IsNarcotic(:33370)、GetEuphoriaLevel(:33392)、
    //   GetPurity，其中四个判定各自完整遍历一遍 Liquid.Liquids，每次迭代都调
    //   item.GetTagReadonly(liquid.currentPart)（:199951 → TagSystem.GetTag + TagState.Clone，
    //   每液体每趟一份 TagState 分配）。同一件物品在一次调用里最多扫 5–6 趟。
    //
    // 做法：在 GetItemFeedbackLevel 入口按原版相同的遍历顺序与同样的表达式
    //   （num += (double)amount * liquid.lethality / liquid.euphoria）先求一次 lethality 与 euphoria，
    //   四个判定在作用域内直接用这份和，不再各自重扫；比较阈值与原版逐字一致
    //   （IsLethal >= 1000.0、IsToxic >= 750.0、IsNarcotic >= 750.0、GetEuphoriaLevel 2200/1600/1000/750）。
    //   作用域外（例如 GenerateReaction 直接调这四个方法）一律走原版；
    //   形参与目标同名（item），Finalizer 保证异常时弹栈。
    //   不缓存跨调用的结果、不缓存结算取值（B5），每次调用重新取快照。
    internal static class ChemScan
    {
        private sealed class Scope
        {
            internal GameItem Item;
            internal double Lethality;
            internal double Euphoria;
            internal Scope Prev;
        }

        [ThreadStatic]
        private static Scope _top;

        // 线程内的空闲栈帧链：Scope 只保存一次调用的快照，弹出后即可复用。
        [ThreadStatic]
        private static Scope _free;

        internal static void Begin(GameItem item)
        {
            double lethality = 0.0;
            double euphoria = 0.0;
            foreach (Liquid liquid in Liquid.Liquids)
            {
                int amount = item.GetTagReadonly(liquid.currentPart).GetInt();
                lethality += (double)amount * liquid.lethality;
                euphoria += (double)amount * liquid.euphoria;
            }
            Scope scope;
            // 重入保护：同线程已有活跃栈帧时说明是嵌套调用，外层可能仍持有实例，
            // 这里退回新建，只在不重入时才复用空闲实例。
            if ((object)_top == null && (object)_free != null)
            {
                scope = _free;
                _free = scope.Prev;
            }
            else
            {
                scope = new Scope();
            }
            scope.Item = item;
            scope.Lethality = lethality;
            scope.Euphoria = euphoria;
            scope.Prev = _top;
            _top = scope;
        }

        internal static void End()
        {
            Scope scope = _top;
            if ((object)scope == null) return;
            _top = scope.Prev;
            // 字段全部重置后再入空闲链：Item 置空，避免池子强引用已结算的物品。
            scope.Item = null;
            scope.Lethality = 0.0;
            scope.Euphoria = 0.0;
            scope.Prev = _free;
            _free = scope;
        }

        internal static bool TryUse(GameItem item, out double lethality, out double euphoria)
        {
            Scope scope = _top;
            if ((object)scope == null || !ReferenceEquals(scope.Item, item))
            {
                lethality = 0.0;
                euphoria = 0.0;
                return false;
            }
            lethality = scope.Lethality;
            euphoria = scope.Euphoria;
            return true;
        }
    }

    [HarmonyPatch(typeof(ChemicalFeedbackHelper), "GetItemFeedbackLevel", new Type[] { typeof(GameItem) })]
    internal static class ChemScanEnterPatch
    {
        static bool Prefix(GameItem item, out bool __state)
        {
            __state = false;
            if (!Config.ChemScanOn) return true;
            if ((object)item == null) return true;
            try
            {
                if (ChemicalFeedbackHelper.GetChemicalIntent(item) == ChemicalFeedbackHelper.ChemicalIntent.NONE) return true;
                ChemScan.Begin(item);
                __state = true;
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("chem scan: 快照失败，本次走原版 " + e.Message);
            }
            return true;
        }

        static void Finalizer(bool __state)
        {
            if (__state) ChemScan.End();
        }
    }

    [HarmonyPatch(typeof(ChemicalFeedbackHelper), "IsLethal", new Type[] { typeof(GameItem) })]
    internal static class ChemScanLethalPatch
    {
        static bool Prefix(GameItem item, ref bool __result)
        {
            if (!Config.ChemScanOn) return true;
            double lethality;
            double euphoria;
            if (!ChemScan.TryUse(item, out lethality, out euphoria)) return true;
            __result = lethality >= 1000.0;
            return false;
        }
    }

    [HarmonyPatch(typeof(ChemicalFeedbackHelper), "IsToxic", new Type[] { typeof(GameItem) })]
    internal static class ChemScanToxicPatch
    {
        static bool Prefix(GameItem item, ref bool __result)
        {
            if (!Config.ChemScanOn) return true;
            double lethality;
            double euphoria;
            if (!ChemScan.TryUse(item, out lethality, out euphoria)) return true;
            __result = lethality >= 750.0;
            return false;
        }
    }

    [HarmonyPatch(typeof(ChemicalFeedbackHelper), "IsNarcotic", new Type[] { typeof(GameItem) })]
    internal static class ChemScanNarcoticPatch
    {
        static bool Prefix(GameItem item, ref bool __result)
        {
            if (!Config.ChemScanOn) return true;
            double lethality;
            double euphoria;
            if (!ChemScan.TryUse(item, out lethality, out euphoria)) return true;
            __result = euphoria >= 750.0;
            return false;
        }
    }

    [HarmonyPatch(typeof(ChemicalFeedbackHelper), "GetEuphoriaLevel", new Type[] { typeof(GameItem) })]
    internal static class ChemScanEuphoriaPatch
    {
        static bool Prefix(GameItem item, ref int __result)
        {
            if (!Config.ChemScanOn) return true;
            double lethality;
            double euphoria;
            if (!ChemScan.TryUse(item, out lethality, out euphoria)) return true;
            if (euphoria >= 2200.0) { __result = 4; return false; }
            if (euphoria >= 1600.0) { __result = 3; return false; }
            if (euphoria >= 1000.0) { __result = 2; return false; }
            if (euphoria >= 750.0) { __result = 1; return false; }
            __result = 0;
            return false;
        }
    }
}
