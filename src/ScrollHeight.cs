using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace PerfDoctor
{
    internal static class ScrollHeight
    {
        internal static void Install(Harmony harmony)
        {
            try
            {
                MethodInfo target = AccessTools.Method(typeof(GameGridScrollableInventory), "GetMinVisibleHeight", Type.EmptyTypes);
                MethodInfo children = AccessTools.Method(typeof(GameGridScrollableInventory), "get_childItems", Type.EmptyTypes);
                MethodInfo shape = AccessTools.Method(typeof(GameItem), "get_modifiedShape", Type.EmptyTypes);
                MethodInfo prefix = AccessTools.Method(typeof(ScrollHeight), nameof(Prefix));
                FieldInfo items = AccessTools.Field(typeof(GameGridScrollableInventory), "items");
                FieldInfo overflow = AccessTools.Field(typeof(GameGridScrollableInventory), "scrollOverflow");

                // 原版 27316719:222084、222104、222114、222381。字段注入依赖实例布局，签名变化时只跳过本项。
                if (target?.DeclaringType != typeof(GameGridScrollableInventory) || target.IsStatic || target.ReturnType != typeof(int)
                    || children?.DeclaringType != typeof(GameGridScrollableInventory) || children.ReturnType != typeof(List<GameItem>)
                    || shape?.ReturnType != typeof(GridShape) || prefix == null
                    || items?.FieldType != typeof(List<GameItem>) || items.IsStatic
                    || overflow?.FieldType != typeof(float) || overflow.IsStatic)
                {
                    PerfDoctorMod.Log("scroll_height 跳过，滚动库存方法或字段签名不匹配");
                    return;
                }

                // 原版 222384 复制一次 childItems、每件读两次 modifiedShape（225726）。
                // 直读列表、合并读取会绕过这些访问器的改写，替换方法体也会绕过已有的转译补丁。
                if (Harmony.GetPatchInfo(children)?.Owners.Count > 0 || Harmony.GetPatchInfo(shape)?.Owners.Count > 0
                    || Harmony.GetPatchInfo(target)?.Transpilers.Count > 0)
                {
                    PerfDoctorMod.Log("scroll_height 跳过，物品列表、形状访问器或高度方法体已有补丁");
                    return;
                }

                // AutomationGridSearch.cs:165–182 会先接管已注册的大库存，末位布尔前缀只处理它放行的调用。
                HarmonyMethod handler = new HarmonyMethod(prefix);
                handler.priority = Priority.Last;
                harmony.Patch(target, prefix: handler);
                PerfDoctorMod.Log("scroll_height 已安装，原版滚动库存按当前物品计算高度");
            }
            catch (Exception error)
            {
                PerfDoctorMod.Log("scroll_height 安装失败 " + error.Message);
            }
        }

        internal static bool Prefix(GameGridScrollableInventory __instance, List<GameItem> ___items,
            float ___scrollOverflow, ref int __result)
        {
            // OutputBayGrid.cs:8–18 的派生库存由虚拟视口决定高度，不能按原版列表推算。
            if (!Config.ScrollHeightOn || ___items == null || __instance == null
                || __instance.GetType() != typeof(GameGridScrollableInventory))
            {
                return true;
            }

            // 原版 222295、222319、222361 三次取值之间可能校验物品，每次重算。
            // 222384 的 DefaultIfEmpty 只给空表补零，非空表的最大值可能就是 int.MinValue。
            int count = ___items.Count;
            int maxBottom = count == 0 ? 0 : int.MinValue;
            for (int index = 0; index < count; index++)
            {
                // 原版 220137–220172、220369–220376。自定义形状的属性可能有副作用，读取坐标前让回原方法。
                GridShapeBuilder shape = ___items[index]?.modifiedShape as GridShapeBuilder;
                if (shape == null || shape.GetType() != typeof(GridShapeBuilder))
                {
                    return true;
                }
                int bottom = unchecked(shape.minY + shape.globalHeight);
                maxBottom = Math.Max(maxBottom, bottom);
            }

            // 原版 222376–222384。确认能接管后再读可见高度，避免回退时重复调用。
            // 保留单精度乘法、向零截断和整数溢出顺序，最后才限制库存高度。
            int visibleHeight = __instance.GetVisibleHeight();
            int paddedHeight = unchecked(Math.Max(maxBottom, visibleHeight) + (int)((float)visibleHeight * ___scrollOverflow));
            __result = Math.Min(paddedHeight, __instance.height);
            return false;
        }
    }
}
