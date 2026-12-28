using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    // 票 04：落地寻位加速。移植自工坊模组 drag_perf_fix v1.31.14 的 PlacementFastScan，
    // 只取「同帧占用表跳过已知被占格」这一半，不搬它的 1x1 去重与 ForeignDrop 状态机。
    //
    // 为什么能省：玩家把一叠原料拖到地上或容器上时，EndDrag（反编译
    // Assembly-CSharp.decompiled.cs:216764）的循环里每个候选形状都要跑一遍
    // GameInventory.TryInventorySlot（GameGridInventory :195338 / GameGridScrollableInventory
    // :196237），其中必然失败的一句是
    //   items.All((GameItem o) => (item == o && requestedNum >= item.unitCount) || !tempShape.Intersects(o.modifiedShape))
    // Intersects 的默认条件是「同格同为非零且值相等」（GridShape.Intersects 内的
    // condition = (byte b, byte bOther) => b > 0 && b == bOther，:193759 起）。一叠货里
    // 相邻候选形状反复压到同一批已占格，每次都要把所有在库物品的形状重新过一遍。
    // 本类在同一帧内建一张「格子 -> 占格物品」表，候选形状里任一格已被别的物品完整覆盖时
    // 直接返回空 SlotMarker（numTransfer=0，SlotMarker.IsValid() 为假），让原版跳过这一格
    // 后续的 CheckIsStateValid / CheckAcceptParentShapeStateModifier / MaxNumAdd 评估。
    //
    // 边界（每一条都是「拿不准就走原版」的落点）：
    //   1. 只挂 GameGridInventory 与 GameGridScrollableInventory 的五参 TryInventorySlot。
    //   2. 只在 itemGraphicsCenterPosition.x 非有限值时生效 —— 有限值时原版会先
    //      GetGridPosition 重新定位 tempShape（:195352 / :196251），传进来的形状坐标不作数。
    //      真正走快速通道的是 TryFindOneValidInventorySlot 里的候选扫描：4 朝向 x 2 翻转，
    //      每格调 TryInventorySlot(item, num, gridShapeBuilder)（:195596），经 :196739 的
    //      Vector2.negativeInfinity 重载进来。玩家显式落点（ItemMouseDragHandler.Drag
    //      :216709 / EndDrag :216792）传 GetFakeRotatorCenteredPosition()，是有限值，自动让行。
    //   3. 占用表只在「同帧 + 在库件数不变」时复用；每次命中还要回读占格者当前的
    //      modifiedShape 并要求值相等、且占格者仍在本库存（parentInventory == __instance，
    //      GameItem.AddParent 在 :199782-199794 赋值）。挪走、转向、被移出后自动失效，
    //      宁可少跳，不误杀可放位置。
    //   4. 占用源用私有 items 字段（private readonly List<GameItem>，引用稳定）；
    //      不用 childItems —— GameGridInventory 的 childItems 每次调用都新分配一个 List。
    //   5. 任一异常立即停用本补丁（_disabled），此后恒走原版并留一行 warning。
    //   6. 让位给原模组：装了 drag_perf_fix 就不装（同一靶点不双重补丁）。
    //   7. 开关关时 Prefix 首行放行，不建表不计数；配置热改（Config.cs:1059）立即生效。
    internal static class PlacementFastScan
    {
        // 占用表最多记多少个库存：拖拽期一般 1~3 个，512 只防异常增长。
        const int MaxMaps = 512;
        // stat 汇总间隔（秒）。
        const float LogInterval = 60f;

        internal static bool Installed;
        internal static bool Absent;
        // 补丁一旦挂上，IL 不因开关关闭回滚，所以不能补第二遍（同 ShapeBatch / IdleSnapshot）。
        static bool _patched;
        // 任一异常后永久停用：之后恒走原版。
        static bool _disabled;
        static MethodInfo _prefix;
        static FieldInfo _gridItems;
        static FieldInfo _scrollItems;
        // 空 marker：与原生「这一格放不下」的返回同形（numTransfer=0）。
        // 原生每次调用都 new 一个 SlotMarker（反编译 :194511），调用方可能持有该实例，
        // 故这里也逐次新建，不复用静态对象，避免跨次调用互相改写字段。
        static readonly Dictionary<GameInventory, OccMap> Maps = new Dictionary<GameInventory, OccMap>(new InventoryComparer());

        // stat 计数。
        static int _calls;
        static int _skips;
        static int _evals;
        static int _maps;
        static int _items;
        static float _lastLog;

        static bool On
        {
            get { return Config.DropScanFastOn; }
        }

        // 每个库存一张占用表：同帧内可复用，跨帧或件数变了就重建。
        sealed class OccMap
        {
            internal readonly Dictionary<long, GameItem> Cells = new Dictionary<long, GameItem>();
            internal List<GameItem> Items;
            internal int Frame = int.MinValue;
            internal int Count = -1;
        }

        // 按引用比较：GameInventory 没有覆写 Equals/GetHashCode，但别指望它以后不覆写。
        sealed class InventoryComparer : IEqualityComparer<GameInventory>
        {
            public bool Equals(GameInventory a, GameInventory b)
            {
                return ReferenceEquals(a, b);
            }

            public int GetHashCode(GameInventory o)
            {
                return RuntimeHelpers.GetHashCode(o);
            }
        }

        internal static void Install(Harmony h)
        {
            if (!On)
            {
                return;
            }
            Acquire(h);
        }

        static void Acquire(Harmony h)
        {
            if (Installed || (object)h == null)
            {
                return;
            }
            if (_patched)
            {
                Installed = true;
                return;
            }
            try
            {
                // 让位：原模组在装就整项不装（同一个 TryInventorySlot 不叠两层）。
                // TypeByName 实参用内联字面量（H6），启动期只查一次。
                if ((object)AccessTools.TypeByName("DragPerfFix.ModEntry") != null)
                {
                    Absent = true;
                    PerfDoctorMod.Log("drop scan: drag_perf_fix 在装，本项让位");
                    return;
                }
                Type grid = AccessTools.TypeByName("GameGridInventory");
                Type scroll = AccessTools.TypeByName("GameGridScrollableInventory");
                if ((object)grid == null || (object)scroll == null)
                {
                    Absent = true;
                    Installed = true;
                    PerfDoctorMod.Log("drop scan: 目标缺席 GameGridInventory / GameGridScrollableInventory，本项不装");
                    return;
                }
                MethodInfo gridSlot = AccessTools.Method(grid, "TryInventorySlot",
                    new Type[] { typeof(GameItem), typeof(int), typeof(Vector2), typeof(GridShape), typeof(TagSystem) });
                MethodInfo scrollSlot = AccessTools.Method(scroll, "TryInventorySlot",
                    new Type[] { typeof(GameItem), typeof(int), typeof(Vector2), typeof(GridShape), typeof(TagSystem) });
                _prefix = AccessTools.Method(typeof(PlacementFastScan), "TryInventorySlotPrefix");
                _gridItems = AccessTools.Field(grid, "items");
                _scrollItems = AccessTools.Field(scroll, "items");
                if ((object)gridSlot == null || (object)scrollSlot == null || (object)_prefix == null)
                {
                    Absent = true;
                    Installed = true;
                    PerfDoctorMod.Log("drop scan: 目标缺席 TryInventorySlot 五参重载，本项不装");
                    return;
                }
                if ((object)_gridItems == null || (object)_scrollItems == null)
                {
                    Absent = true;
                    Installed = true;
                    PerfDoctorMod.Log("drop scan: 目标缺席 items 字段，本项不装");
                    return;
                }
                try
                {
                    h.Patch(gridSlot, prefix: new HarmonyMethod(_prefix));
                    h.Patch(scrollSlot, prefix: new HarmonyMethod(_prefix));
                }
                catch (Exception e)
                {
                    Absent = true;
                    Installed = true;
                    PerfDoctorMod.Log("drop scan: 挂载失败 " + e.GetType().Name + ": " + e.Message);
                    return;
                }
                _patched = true;
                Installed = true;
                PerfDoctorMod.Log("drop scan: 已挂 GameGridInventory + GameGridScrollableInventory 的 TryInventorySlot");
            }
            catch (Exception e)
            {
                Absent = true;
                PerfDoctorMod.Log("drop scan: 安装异常 " + e.GetType().Name + ": " + e.Message);
            }
        }

        // 五参重载的 Prefix：签名与靶点一一对应（GameItem, int, Vector2, GridShape, TagSystem）。
        // requestedNum / tempState 本补丁不用，只为对上形参位置。
        internal static bool TryInventorySlotPrefix(GameInventory __instance, GameItem item, int requestedNum,
            Vector2 itemGraphicsCenterPosition, GridShape tempShape, TagSystem tempState, ref SlotMarker __result)
        {
            if (!On || _disabled)
            {
                return true;
            }
            if (__instance == null || item == null || tempShape == null)
            {
                return true;
            }
            // 有限中心点意味着原版要先 GetGridPosition 重定位，传进来的 tempShape 不作数。
            if (float.IsFinite(itemGraphicsCenterPosition.x))
            {
                return true;
            }
            try
            {
                _calls++;
                OccMap map = EnsureMap(__instance);
                if (map == null)
                {
                    return true;
                }
                if (!IsBlocked(map, __instance, tempShape, item))
                {
                    _evals++;
                    return true;
                }
                _skips++;
                __result = NewEmpty(__instance, item, tempShape);
                return false;
            }
            catch (Exception e)
            {
                _disabled = true;
                PerfDoctorMod.Log("drop scan: 已停用 " + e.GetType().Name + ": " + e.Message);
                return true;
            }
            finally
            {
                MaybeLog();
            }
        }

        // 取本库存这一帧的占用表；库存类型不认识、字段读不到、件数与帧都没变但表没建过时返回 null。
        static OccMap EnsureMap(GameInventory inv)
        {
            OccMap map;
            if (!Maps.TryGetValue(inv, out map))
            {
                if (Maps.Count >= MaxMaps)
                {
                    Maps.Clear();
                }
                map = new OccMap();
                Maps[inv] = map;
            }
            if (map.Items == null)
            {
                FieldInfo field = inv is GameGridScrollableInventory ? _scrollItems : _gridItems;
                if ((object)field == null)
                {
                    return null;
                }
                map.Items = field.GetValue(inv) as List<GameItem>;
                if (map.Items == null)
                {
                    return null;
                }
            }
            List<GameItem> list = map.Items;
            int frame = Time.frameCount;
            if (map.Frame == frame && map.Count == list.Count)
            {
                return map;
            }
            map.Frame = frame;
            map.Count = list.Count;
            map.Cells.Clear();
            _maps++;
            _items = list.Count;
            for (int i = 0; i < list.Count; i++)
            {
                GameItem owner = list[i];
                if (owner == null)
                {
                    continue;
                }
                GridShape shape = owner.modifiedShape;
                if (shape == null)
                {
                    continue;
                }
                AddCells(map, shape, owner);
            }
            return map;
        }

        // 把形状 bbox 内的非零格登记成「该格被 owner 占」。后写覆盖先写：多件叠在同一格时
        // 只留最后一件，只影响命中率，不影响正确性（命中时还会回读校验）。
        static void AddCells(OccMap map, GridShape shape, GameItem owner)
        {
            int minX = shape.minX;
            int maxX = shape.maxX;
            int minY = shape.minY;
            int maxY = shape.maxY;
            if (maxX < minX || maxY < minY)
            {
                return;
            }
            for (int y = minY; y <= maxY; y++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    if (shape.Get(x, y) != 0)
                    {
                        map.Cells[Key(x, y)] = owner;
                    }
                }
            }
        }

        // 候选形状是否必然与原版判据相交：任一格（值 v>0）被别的物品同值覆盖。
        static bool IsBlocked(OccMap map, GameInventory inv, GridShape shape, GameItem self)
        {
            int minX = shape.minX;
            int maxX = shape.maxX;
            int minY = shape.minY;
            int maxY = shape.maxY;
            if (maxX < minX || maxY < minY)
            {
                return false;
            }
            for (int y = minY; y <= maxY; y++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    byte value = shape.Get(x, y);
                    if (value == 0)
                    {
                        continue;
                    }
                    GameItem owner;
                    if (!map.Cells.TryGetValue(Key(x, y), out owner))
                    {
                        continue;
                    }
                    if (owner == null || owner == self)
                    {
                        continue;
                    }
                    // 占格者必须仍在本库存内：被移出/被搬走的那一件不再挡路。
                    if (owner.parentInventory != inv)
                    {
                        continue;
                    }
                    if (StillCovers(owner, x, y, value))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        // 回读占格者这一刻的形状：跨帧挪走、转向、换形状后这里会落空。
        static bool StillCovers(GameItem owner, int x, int y, byte value)
        {
            GridShape shape = owner.modifiedShape;
            if (shape == null)
            {
                return false;
            }
            if (x < shape.minX || x > shape.maxX || y < shape.minY || y > shape.maxY)
            {
                return false;
            }
            return shape.Get(x, y) == value;
        }

        // 与原生「放不下」的 SlotMarker 同形：numTransfer=0、index=-1、无 targetItem。
        static SlotMarker NewEmpty(GameInventory inventory, GameItem item, GridShape shape)
        {
            SlotMarker marker = new SlotMarker();
            marker.item = item;
            marker.inventory = inventory;
            marker.itemGridShape = shape;
            marker.targetItem = null;
            marker.index = -1;
            marker.priority = 0;
            marker.numTransfer = 0;
            return marker;
        }

        static long Key(int x, int y)
        {
            return ((long)x << 32) ^ (uint)y;
        }

        // 每 60 秒一行 stat；没有活动就静默。
        static void MaybeLog()
        {
            float now = Time.realtimeSinceStartup;
            if (now - _lastLog < LogInterval)
            {
                return;
            }
            _lastLog = now;
            if (_calls == 0 && _skips == 0 && _evals == 0 && _maps == 0)
            {
                return;
            }
            PerfDoctorMod.Log("drop scan: calls=" + _calls + " skips=" + _skips + " evals=" + _evals
                + " maps=" + _maps + " items=" + _items);
            _calls = 0;
            _skips = 0;
            _evals = 0;
            _maps = 0;
        }
    }
}
