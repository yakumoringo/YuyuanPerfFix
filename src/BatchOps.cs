using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace PerfDoctor
{
    // 第 9 轮：借鉴 chiqingsan.BetterPerformance 的四项批量优化。
    // 只做语义等价移植：不在游戏里留计时/计数探针，不改 Canvas 结构，不重建图集。
    internal static class BatchOps
    {
        internal static bool On => Config.BatchOpsOn;

        internal static int Depth;

        internal static readonly List<GameItem> ShapeItems = new List<GameItem>();
        internal static readonly List<GameInventory> Inventories = new List<GameInventory>();
        internal static readonly Dictionary<GameItem, ChemRow> Chems = new Dictionary<GameItem, ChemRow>();

        private static readonly HashSet<GameItem> ShapeSeen = new HashSet<GameItem>();
        private static readonly HashSet<GameInventory> InvSeen = new HashSet<GameInventory>();

        internal static bool InBatch
        {
            get
            {
                return Depth > 0;
            }
        }

        internal static void Begin(GameInventory parent)
        {
            if (!On)
            {
                return;
            }
            if (Depth == 0)
            {
                Clear();
            }
            Depth++;
            AddInventory(parent);
        }

        private static void AddInventory(GameInventory inv)
        {
            if (inv == null)
            {
                return;
            }
            if (InvSeen.Add(inv))
            {
                Inventories.Add(inv);
            }
        }

        internal static void End()
        {
            if (Depth <= 0)
            {
                return;
            }
            Depth--;
            if (Depth > 0)
            {
                return;
            }
            try
            {
                Flush();
                // P1-4：批量操作会改动库存，作废同帧的全店清单快照，
                // 避免同一帧后续取清单时读到改动前的旧数据。
                ShopCache.Invalidate();
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("batch ops: flush failed " + e.Message);
            }
            finally
            {
                Clear();
            }
        }

        private static void Clear()
        {
            ShapeItems.Clear();
            Inventories.Clear();
            Chems.Clear();
            ShapeSeen.Clear();
            InvSeen.Clear();
        }

        internal static void Reset()
        {
            Depth = 0;
            Clear();
        }



        private static void Flush()
        {
            int count = ShapeItems.Count;
            for (int i = 0; i < count; i++)
            {
                GameItem it = ShapeItems[i];
                if (it == null)
                {
                    continue;
                }
                try
                {
                    it.ValidateShapeState();
                }
                catch (Exception e)
                {
                    PerfDoctorMod.Log("batch ops: shape flush failed " + e.Message);
                }
            }
            int invCount = Inventories.Count;
            for (int i = 0; i < invCount; i++)
            {
                GameInventory inv = Inventories[i];
                if (inv == null)
                {
                    continue;
                }
                try
                {
                    inv.Validate();
                }
                catch (Exception e)
                {
                    PerfDoctorMod.Log("batch ops: inventory flush failed " + e.Message);
                }
            }
            if (count > 0)
            {
                try
                {
                    Canvas.ForceUpdateCanvases();
                }
                catch (Exception e)
                {
                    PerfDoctorMod.Log("batch ops: canvas flush failed " + e.Message);
                }
            }
        }

        internal static void WantShape(GameItem item)
        {
            if (item == null)
            {
                return;
            }
            if (ShapeSeen.Add(item))
            {
                ShapeItems.Add(item);
            }
        }

        internal struct ChemRow
        {
            internal bool HasLethal;
            internal bool Lethal;
            internal bool HasToxic;
            internal bool Toxic;
            internal bool HasNarcotic;
            internal bool Narcotic;
            internal bool HasEuphoria;
            internal int Euphoria;
            internal bool HasFeedback;
            internal int Feedback;
            internal bool HasPurity;
            internal int Purity;
        }

        internal static ChemRow Row(GameItem item)
        {
            ChemRow row;
            if (Chems.TryGetValue(item, out row))
            {
                return row;
            }
            row = new ChemRow();
            Chems[item] = row;
            return row;
        }

        internal static void Store(GameItem item, ChemRow row)
        {
            Chems[item] = row;
        }
    }

    // 卖出作用域：化学反馈逐件查询的批量窗口。
    [HarmonyPatch(typeof(SoldItem), "HandleSoldItem", new Type[0])]
    internal static class BatchOpsSoldScopePatch
    {
        private static void Prefix()
        {
            BatchOps.Begin(null);
        }

        private static void Finalizer()
        {
            BatchOps.End();
        }
    }

    // 多选拖放结束、批量卖出：把形状校验与库存刷新挪到作用域末尾统一做一次。
    [HarmonyPatch(typeof(ItemMultiSelectHandler), "EndGroupDrag", new Type[0])]
    internal static class BatchOpsGroupDragPatch
    {
        private static void Prefix()
        {
            BatchOps.Begin(null);
        }

        private static void Finalizer()
        {
            BatchOps.End();
        }
    }

    [HarmonyPatch(typeof(NegociationUIManager), "SellMultiple", new Type[] { typeof(List<GameItem>), typeof(bool) })]
    internal static class BatchOpsSellMultiplePatch
    {
        private static void Prefix(NegociationUIManager __instance)
        {
            BatchOps.Begin(EmporiumEntry.Instance == null ? null : EmporiumEntry.Instance.backInvinvElement);
        }

        private static void Finalizer()
        {
            BatchOps.End();
        }
    }

    [HarmonyPatch(typeof(GameItem), "ValidateShapeState", new Type[0])]
    internal static class BatchOpsShapePatch
    {
        private static bool Prefix(GameItem __instance)
        {
            if (!BatchOps.On || !BatchOps.InBatch)
            {
                return true;
            }
            // 新建/未入栏物品必须立即校验：EnableTag 靠 ValidateShapeState 重建 modifiedState
            //（GameItem.EnableTag:226459-226471、ValidateShapeState:227121-227142）。
            // 批内跳过会使 InitLiquidContainerItem(:88104-88257) 启用的 LIQUID_CONTAINER_TAG 缺失，
            // 随后 GetWaterFeature(:87620-87648) 返回 null、InitWaterFeature(:87650-87671) 空引用。
            if (__instance == null || __instance.parentInventory == null)
            {
                return true;
            }
            BatchOps.WantShape(__instance);
            return false;
        }
    }

    // 布局重建抑制：只在批量作用域内丢掉 MarkLayoutForRebuild，作用域末尾统一刷一次 Canvas。
    [HarmonyPatch]
    internal static class BatchOpsLayoutPatch
    {
        private static bool Prepare()
        {
            try
            {
                return TargetMethod() != null;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static System.Reflection.MethodBase TargetMethod()
        {
            Type type = AccessTools.TypeByName("UnityEngine.UI.LayoutRebuilder");
            if (type == null)
            {
                return null;
            }
            return AccessTools.Method(type, "MarkLayoutForRebuild", new Type[] { typeof(RectTransform) });
        }

        private static bool Prefix()
        {
            // 只在本模组自己的批量作用域内抑制；作用域末尾统一 Canvas.ForceUpdateCanvases。
            return !(BatchOps.On && BatchOps.InBatch);
        }
    }

    internal static class ChemBatch
    {
        internal static bool TryBool(GameItem item, int which, ref bool result)
        {
            if (!BatchOps.On || !BatchOps.InBatch || item == null)
            {
                return false;
            }
            BatchOps.ChemRow row = BatchOps.Row(item);
            if (which == 0 && row.HasLethal)
            {
                result = row.Lethal;
                return true;
            }
            if (which == 1 && row.HasToxic)
            {
                result = row.Toxic;
                return true;
            }
            if (which == 2 && row.HasNarcotic)
            {
                result = row.Narcotic;
                return true;
            }
            return false;
        }

        internal static void StoreBool(GameItem item, int which, bool value)
        {
            if (!BatchOps.On || !BatchOps.InBatch || item == null)
            {
                return;
            }
            BatchOps.ChemRow row = BatchOps.Row(item);
            if (which == 0)
            {
                row.HasLethal = true;
                row.Lethal = value;
            }
            else if (which == 1)
            {
                row.HasToxic = true;
                row.Toxic = value;
            }
            else
            {
                row.HasNarcotic = true;
                row.Narcotic = value;
            }
            BatchOps.Store(item, row);
        }

        internal static bool TryInt(GameItem item, int which, ref int result)
        {
            if (!BatchOps.On || !BatchOps.InBatch || item == null)
            {
                return false;
            }
            BatchOps.ChemRow row = BatchOps.Row(item);
            if (which == 0 && row.HasEuphoria)
            {
                result = row.Euphoria;
                return true;
            }
            if (which == 1 && row.HasFeedback)
            {
                result = row.Feedback;
                return true;
            }
            if (which == 2 && row.HasPurity)
            {
                result = row.Purity;
                return true;
            }
            return false;
        }

        internal static void StoreInt(GameItem item, int which, int value)
        {
            if (!BatchOps.On || !BatchOps.InBatch || item == null)
            {
                return;
            }
            BatchOps.ChemRow row = BatchOps.Row(item);
            if (which == 0)
            {
                row.HasEuphoria = true;
                row.Euphoria = value;
            }
            else if (which == 1)
            {
                row.HasFeedback = true;
                row.Feedback = value;
            }
            else
            {
                row.HasPurity = true;
                row.Purity = value;
            }
            BatchOps.Store(item, row);
        }
    }

    [HarmonyPatch(typeof(ChemicalFeedbackHelper), "IsLethal", new Type[] { typeof(GameItem) })]
    internal static class ChemLethalPatch
    {
        private static bool Prefix(GameItem item, ref bool __result)
        {
            return !ChemBatch.TryBool(item, 0, ref __result);
        }

        private static void Postfix(GameItem item, bool __result)
        {
            ChemBatch.StoreBool(item, 0, __result);
        }
    }

    [HarmonyPatch(typeof(ChemicalFeedbackHelper), "IsToxic", new Type[] { typeof(GameItem) })]
    internal static class ChemToxicPatch
    {
        private static bool Prefix(GameItem item, ref bool __result)
        {
            return !ChemBatch.TryBool(item, 1, ref __result);
        }

        private static void Postfix(GameItem item, bool __result)
        {
            ChemBatch.StoreBool(item, 1, __result);
        }
    }

    [HarmonyPatch(typeof(ChemicalFeedbackHelper), "IsNarcotic", new Type[] { typeof(GameItem) })]
    internal static class ChemNarcoticPatch
    {
        private static bool Prefix(GameItem item, ref bool __result)
        {
            return !ChemBatch.TryBool(item, 2, ref __result);
        }

        private static void Postfix(GameItem item, bool __result)
        {
            ChemBatch.StoreBool(item, 2, __result);
        }
    }

    [HarmonyPatch(typeof(ChemicalFeedbackHelper), "GetEuphoriaLevel", new Type[] { typeof(GameItem) })]
    internal static class ChemEuphoriaPatch
    {
        private static bool Prefix(GameItem item, ref int __result)
        {
            return !ChemBatch.TryInt(item, 0, ref __result);
        }

        private static void Postfix(GameItem item, int __result)
        {
            ChemBatch.StoreInt(item, 0, __result);
        }
    }

    [HarmonyPatch(typeof(ChemicalFeedbackHelper), "GetItemFeedbackLevel", new Type[] { typeof(GameItem) })]
    internal static class ChemFeedbackPatch
    {
        private static bool Prefix(GameItem item, ref int __result)
        {
            return !ChemBatch.TryInt(item, 1, ref __result);
        }

        private static void Postfix(GameItem item, int __result)
        {
            ChemBatch.StoreInt(item, 1, __result);
        }
    }

    [HarmonyPatch(typeof(ChemicalFeedbackHelper), "GetPurityGradeDifference", new Type[] { typeof(GameItem) })]
    internal static class ChemPurityPatch
    {
        private static bool Prefix(GameItem gameItem, ref int __result)
        {
            return !ChemBatch.TryInt(gameItem, 2, ref __result);
        }

        private static void Postfix(GameItem gameItem, int __result)
        {
            ChemBatch.StoreInt(gameItem, 2, __result);
        }
    }
}
