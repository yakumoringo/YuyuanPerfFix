// ItemScanFast.cs —— 物品全子项扫描的空子项快路径（纯省分配，结果一致）
//
// 靶点：Assembly-CSharp.decompiled.cs:193525
//   public static List<T> FindAllChildrenType<T>(GraphNodeStorage currentNode,
//                                                Func<T,bool> filter = null,
//                                                Func<T,bool> passthrough = null)
// 原版每次调用都 new HashSet<T> + new Queue<GraphNodeStorage> + 两个委托 + ToList()，
// 即使节点没有任何子项也要走这一整套。读档 / 进店 / 批量创建物品时该函数被调用
// 500 次以上（探针 stall trace: DirectoryMaster.Item 命中=500 合计=17951ms）。
//
// 本补丁只做一件确定性的事：当
//   filter == null && passthrough == null && currentNode != null && 子项数为 0
// 时直接返回 new List<T>()（与原版返回的空列表等价），跳过 HashSet / Queue / 委托分配。
// 任何条件不满足、取不到 children 字段、或中途抛异常 → 立即回退原版，绝不影响结果。
//
// 语义边界：不跳过任何遍历，不缓存跨帧结果，不改 filter 判定；只省分配。
// 开关：item_scan_fast（默认开；关掉后 Prefix 首行返回 true，走原版）。

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace PerfDoctor
{
    internal static class ItemScanFast
    {
        // 任一异常后永久停用：之后恒走原版。
        static bool _off;
        static bool _resolved;

        // 挂载流程走过一次就置 true（无论挂上、目标缺席还是失败），宿主据此停止重试。
        internal static bool Done;
        static PropertyInfo _children;
        static MethodInfo _prefix;

        internal static long Calls;
        internal static long Hits;

        internal static void Reset()
        {
            Calls = 0;
            Hits = 0;
        }

        internal static void Install(Harmony h)
        {
            if (!Config.ItemScanFastOn || (object)h == null)
            {
                return;
            }
            try
            {
                if (!_resolved)
                {
                    _resolved = true;
                    _children = AccessTools.Property(typeof(GraphNodeStorage), "children");
                    _prefix = AccessTools.Method(typeof(PFindAllChildrenItem), "Prefix");
                    if ((object)_children == null)
                    {
                        PerfDoctorMod.Log("item scan: 取不到 GraphNodeStorage.children，本项不挂");
                        Done = true;
                    }
                }
                if ((object)_children == null || (object)_prefix == null)
                {
                    return;
                }
                MethodInfo target = AccessTools.Method(typeof(GraphUtils), "FindAllChildrenType");
                if ((object)target == null)
                {
                    PerfDoctorMod.Log("item scan: 找不到 GraphUtils.FindAllChildrenType，本项不挂");
                    Done = true;
                    return;
                }
                MethodInfo closed = target.MakeGenericMethod(typeof(GameItem));
                h.Patch(closed, new HarmonyMethod(_prefix), null, null);
                Done = true;
                PerfDoctorMod.Log("item scan: GraphUtils.FindAllChildrenType<GameItem> 空子项快路径已挂");
            }
            catch (Exception e)
            {
                _off = true;
                Done = true;
                PerfDoctorMod.Log("item scan: 挂载失败，已永久交还原版 " + e);
            }
        }

        // 子项数（取不到字段就恒返回 -1 → 不快路径）。
        internal static int ChildCount(GraphNodeStorage node)
        {
            try
            {
                object v = _children.GetValue(node, null);
                // children 是 List<GraphNodeStorage>；用 ICollection 取 Count 避免泛型擦除问题。
                ICollection c = v as ICollection;
                if (c != null)
                {
                    return c.Count;
                }
                return -1;
            }
            catch
            {
                _off = true;
                return -1;
            }
        }

        internal static bool Off
        {
            get { return _off; }
        }

        internal static void OnCall()
        {
            Calls++;
        }

        internal static void OnHit()
        {
            Hits++;
        }

        internal static void Stat()
        {
            if (Calls <= 0)
            {
                return;
            }
            PerfDoctorMod.Log("item scan: 快路径 " + Hits + "/" + Calls + " 次（省下同量 HashSet+Queue+委托分配）");
        }
    }

    // 手动挂：不写 [HarmonyPatch]，由 ItemScanFast.Install 用闭合后的泛型方法挂。
    internal static class PFindAllChildrenItem
    {
        static bool Prefix(GraphNodeStorage currentNode, Func<GameItem, bool> filter,
                           Func<GameItem, bool> passthrough, ref List<GameItem> __result)
        {
            if (!Config.ItemScanFastOn || ItemScanFast.Off)
            {
                return true;
            }
            try
            {
                if ((object)filter != null || (object)passthrough != null || (object)currentNode == null)
                {
                    return true;
                }
                ItemScanFast.OnCall();
                if (ItemScanFast.ChildCount(currentNode) != 0)
                {
                    return true;
                }
                ItemScanFast.OnHit();
                __result = new List<GameItem>();
                return false;
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("item scan: 快路径异常，已永久交还原版 " + e);
                return true;
            }
        }
    }
}
