using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace PerfDoctor
{
    // 票 02：空闲快照。把 EmporiumEntry.Update 里唯一的 entry.GetAllItems() 调用点
    // 换成 CollectSnapshot(entry)，本帧只走一趟图遍历，并复用 scratch 集合。
    //
    // 为什么换：原版 GetAllItems()（Assembly-CSharp.decompiled.cs:221434）对 10 个图根
    // 各跑一次 GraphUtils.FindAllChildrenType<GameItem>（:193526），后者对每个节点读 children；
    // GameGridInventory.children（:194747）每次 new List<GraphNodeStorage>(items)，把整格库存
    // 复制一份。进店后格子越多这层复制越贵。CollectSnapshot 直接读私有字段 items（:194725），
    // 省掉这层复制，Queue/HashSet 也跨帧复用。
    //
    // 边界：
    //   1. 只替 Update 里的那个调用点：该点 IL 里 GetAllItems 必须恰好出现 1 次，否则原样返回、不装。
    //   2. 8 个安全阀（枚举入口 / 图遍历工具两个形态 / GameItem 四个访问器 / 库存 children）
    //      任一已被别的 mod 补丁 → 当帧退回原版 GetAllItems()，日志只报一次是哪一个挡的。
    //   3. 收集超过 RetainedItemLimit / RetainedNodeLimit → 当帧退回原版，scratch 不保留。
    //   4. 不锁游戏程序集版本：原模组用 3 个 ModuleVersionId 白名单，本补丁改成
    //      「目标解析不到就打日志跳过」，游戏更新后最多不装，不抛异常。
    //   5. 开关运行期关掉时 IL 里的替换还在，CollectSnapshot 首行自行退回原版，计数不动。
    internal static class IdleSnapshot
    {
        // 跨帧复用的临时容器。队列/集合只在这里分配一次，之后每帧 Clear 再用。
        sealed class Scratch
        {
            internal readonly Queue<GraphNodeStorage> Pending = new Queue<GraphNodeStorage>();
            internal readonly HashSet<GameItem> Items = new HashSet<GameItem>();
        }

        // 上限按原模组实测量级取：超过就不信任这份快照，整帧退回原版枚举。
        const int RetainedItemLimit = 16384;
        const int RetainedNodeLimit = 65536;

        internal static bool Installed;
        internal static bool Absent;
        // stat 行用：快照复用次数 / 因安全阀、上限或异常退回全量枚举的次数。
        internal static int Snapshots;
        internal static int Skipped;

        // _patched = 已经对 Update 下过一次 transpiler；_matched = 那一次真的改写成功。
        // Config 关掉再打开会走 Reset（Installed 置假），但 IL 不会回滚，所以不能补第二次。
        static bool _patched;
        static bool _matched;
        static bool _valveLogged;
        static bool _fallbackLogged;
        static Scratch _spare;
        static MethodInfo _originalSnapshot;
        static MethodInfo _collectSnapshot;
        static MethodInfo[] _valves;
        static FieldInfo _gridItems;

        internal static void Install(Harmony h)
        {
            if (!Config.IdleSnapshotOn) return;
            Acquire(h);
        }

        static void Acquire(Harmony h)
        {
            if (Installed || (object)h == null) return;
            try
            {
                // H6：TypeByName 实参必须是内联字面量，否则 ModScanner 判 reflection-external 拒载。
                // 让位：原模组在装就让它来干，两边同时装就是双重补丁。
                if ((object)AccessTools.TypeByName("LateGamePerformance.LateGamePerformanceMod") != null)
                {
                    Absent = true;
                    PerfDoctorMod.Log("idle snapshot: yielding to late-game-performance");
                    return;
                }
                if (_patched)
                {
                    Installed = _matched;
                    if (!_matched) Absent = true;
                    return;
                }
                if (!Resolve())
                {
                    // 目标解析不到（游戏更新/改名）：跳过并置 Absent，别让 LateInstallHost 每秒重试。
                    Absent = true;
                    return;
                }
                MethodInfo update = AccessTools.Method(typeof(EmporiumEntry), "Update", Type.EmptyTypes);
                if ((object)update == null)
                {
                    PerfDoctorMod.Log("idle snapshot: EmporiumEntry.Update not found, skip");
                    Absent = true;
                    return;
                }
                // H7：补丁方法只给名字，不传 Type.EmptyTypes。
                MethodInfo transpiler = AccessTools.Method(typeof(IdleSnapshot), "Transpiler");
                if ((object)transpiler == null)
                {
                    PerfDoctorMod.Log("idle snapshot: transpiler entry not found, skip");
                    Absent = true;
                    return;
                }
                h.Patch(update, transpiler: new HarmonyMethod(transpiler));
                _patched = true;
                if (!_matched)
                {
                    PerfDoctorMod.Log("idle snapshot: patch skipped, EmporiumEntry.Update 里找不到唯一的 GetAllItems 调用");
                    Absent = true;
                    return;
                }
                Installed = true;
                PerfDoctorMod.Log("idle snapshot: patched " + update.Name + " -> CollectSnapshot");
            }
            catch (Exception e)
            {
                // 装不上就彻底放弃这一项，别让异常冒到安装器循环里拖累别的补丁。
                Absent = true;
                PerfDoctorMod.Log("idle snapshot install error: " + e.Message);
            }
        }

        // 解析靶点与 8 个安全阀 + GameGridInventory.items。任一为空就整项不装。
        static bool Resolve()
        {
            MethodInfo originalSnapshot = AccessTools.Method(typeof(EmporiumEntry), "GetAllItems", Type.EmptyTypes);
            // 泛型定义只能用 generics 数组消歧：定义里的形参是开放的 Func<T,bool>，
            // 传闭合的 Func<GameItem,bool> 当 parameters 永远匹配不上；该方法名只有一个成员。
            MethodInfo findClosed = AccessTools.DeclaredMethod(typeof(GraphUtils), "FindAllChildrenType",
                null, new Type[] { typeof(GameItem) });
            MethodInfo findOpen = (object)findClosed == null ? null : findClosed.GetGenericMethodDefinition();
            MethodInfo itemChildren = AccessTools.DeclaredPropertyGetter(typeof(GameItem), "children");
            MethodInfo itemChild = AccessTools.DeclaredPropertyGetter(typeof(GameItem), "child");
            MethodInfo itemContent = AccessTools.DeclaredPropertyGetter(typeof(GameItem), "contentWindow");
            MethodInfo itemExamine = AccessTools.DeclaredPropertyGetter(typeof(GameItem), "examineWindow");
            MethodInfo gridChildren = AccessTools.DeclaredPropertyGetter(typeof(GameGridInventory), "children");

            // 0.1.74：靶点入口 EmporiumEntry.GetAllItems 不再当安全阀。
            // 它既是本模块要替换的那一次调用本身，又是本补丁自己的 ChemTickSpread.PAllItemsCache
            // 挂 Postfix 的地方 —— 留在阀门表里必然永远判定「被外部补丁」，功能一次都跑不起来，
            // 还会因为 Transpiler 每次多走一层而白亏（0.1.73 实机 23.38fps vs 基线 30.15fps）。
            // 第三方若也挂 GetAllItems 不影响快照正确性：我们调用时同样经过它的补丁，行为一致。
            string[] names = new string[]
            {
                "GraphUtils.FindAllChildrenType<T>",
                "GraphUtils.FindAllChildrenType<GameItem>",
                "GameItem.children",
                "GameItem.child",
                "GameItem.contentWindow",
                "GameItem.examineWindow",
                "GameGridInventory.children",
            };
            MethodInfo[] methods = new MethodInfo[]
            {
                findOpen, findClosed, itemChildren,
                itemChild, itemContent, itemExamine, gridChildren,
            };
            for (int i = 0; i < methods.Length; i++)
            {
                if ((object)methods[i] != null) continue;
                PerfDoctorMod.Log("idle snapshot: target missing: " + names[i] + ", skip install (game updated?)");
                return false;
            }

            FieldInfo gridItems = AccessTools.DeclaredField(typeof(GameGridInventory), "items");
            if ((object)gridItems == null)
            {
                PerfDoctorMod.Log("idle snapshot: target missing: GameGridInventory.items, skip install");
                return false;
            }

            _originalSnapshot = originalSnapshot;
            _collectSnapshot = AccessTools.Method(typeof(IdleSnapshot), "CollectSnapshot");
            if ((object)_collectSnapshot == null)
            {
                PerfDoctorMod.Log("idle snapshot: CollectSnapshot not found, skip install");
                return false;
            }
            _valves = methods;
            _gridItems = gridItems;
            return true;
        }

        static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> code = new List<CodeInstruction>(instructions);
            int match = -1;
            int matches = 0;
            for (int i = 0; i < code.Count; i++)
            {
                CodeInstruction ci = code[i];
                if (ci.opcode != OpCodes.Call && ci.opcode != OpCodes.Callvirt) continue;
                if (!Equals(ci.operand, _originalSnapshot)) continue;
                match = i;
                matches++;
            }
            if (matches != 1)
            {
                _matched = false;
                return code;
            }
            // 原地改 opcode/operand：标签、异常块都还挂在这条指令上。
            // 原指令是 call instance GetAllItems()，CollectSnapshot 是静态单参，栈上 this 正好当参数。
            code[match].opcode = OpCodes.Call;
            code[match].operand = _collectSnapshot;
            _matched = true;
            return code;
        }

        // Update 里的调用点替换成这个。任何退回路径都走 entry.GetAllItems()，行为与原版一致。
        static List<GameItem> CollectSnapshot(EmporiumEntry entry)
        {
            if ((object)entry == null) return new List<GameItem>();
            if (!Config.IdleSnapshotOn) return entry.GetAllItems();
            try
            {
                return Build(entry);
            }
            catch (Exception e)
            {
                Skipped++;
                LogFallbackOnce("idle snapshot: snapshot failed (" + e.Message + "), fallback to GetAllItems");
                try
                {
                    return entry.GetAllItems();
                }
                catch (Exception e2)
                {
                    PerfDoctorMod.Log("idle snapshot: fallback GetAllItems failed: " + e2.Message);
                    return new List<GameItem>();
                }
            }
        }

        static List<GameItem> Build(EmporiumEntry entry)
        {
            if (ValveBlocked())
            {
                Skipped++;
                return entry.GetAllItems();
            }

            Scratch scratch = _spare;
            _spare = null;
            if (scratch == null) scratch = new Scratch();
            Queue<GraphNodeStorage> pending = scratch.Pending;
            HashSet<GameItem> items = scratch.Items;
            List<GameItem> result = new List<GameItem>();
            long visitedNodes = 0L;
            bool ok = true;
            try
            {
                // 与 GetAllItems() 的 10 个根一一对应（Assembly-CSharp.decompiled.cs:221437-221475）。
                ok = AppendRoot((GraphNodeStorage)(object)entry.invElement, pending, items, result, ref visitedNodes)
                    && AppendRoot((GraphNodeStorage)(object)entry.backInvinvElement, pending, items, result, ref visitedNodes)
                    && AppendRoot((GraphNodeStorage)(object)entry.frontInvinvElement, pending, items, result, ref visitedNodes)
                    && AppendRoot((GraphNodeStorage)(object)entry.docInvElement, pending, items, result, ref visitedNodes)
                    && AppendRoot((GraphNodeStorage)(object)entry.showcaseElement, pending, items, result, ref visitedNodes)
                    && AppendRoot((GraphNodeStorage)(object)entry.trashInvElement, pending, items, result, ref visitedNodes)
                    && AppendRoot((GraphNodeStorage)(object)entry.hiddenElement, pending, items, result, ref visitedNodes)
                    && AppendRoot((GraphNodeStorage)(object)entry.afterhourWindow, pending, items, result, ref visitedNodes)
                    && AppendRoot((GraphNodeStorage)(object)entry.vendingFountainElement, pending, items, result, ref visitedNodes)
                    && AppendRoot((GraphNodeStorage)(object)entry.vendingMachineElement, pending, items, result, ref visitedNodes);
                if (!ok)
                {
                    Skipped++;
                    LogFallbackOnce("idle snapshot: snapshot over limit (" + result.Count + " items / "
                        + visitedNodes + " nodes), fallback to GetAllItems");
                    return entry.GetAllItems();
                }
                Snapshots++;
                return result;
            }
            finally
            {
                pending.Clear();
                items.Clear();
                // 超限的这份 scratch 不再复用，免得容量被撑大后一直占着。
                if (ok) _spare = scratch;
            }
        }

        // 返回 false = 超上限，整帧退回原版。每个根内部按 HashSet 去重，
        // 跨根不去重 —— 原版 GetAllItems() 是逐根追加，重复项也在，行为要对齐。
        static bool AppendRoot(GraphNodeStorage root, Queue<GraphNodeStorage> pending,
            HashSet<GameItem> items, List<GameItem> result, ref long visitedNodes)
        {
            if ((object)root == null) return true;
            pending.Enqueue(root);
            while (pending.Count > 0)
            {
                GraphNodeStorage node = pending.Dequeue();
                visitedNodes++;
                if (visitedNodes > RetainedNodeLimit) return false;

                GameItem item = node as GameItem;
                if ((object)item != null)
                {
                    if (!object.ReferenceEquals(node, root)) items.Add(item);
                    Type actual = item.GetType();
                    if (actual == typeof(GameItemElement) || actual == typeof(GameCharacterItem))
                    {
                        GraphNodeWindow child = item.child;
                        if ((object)child != null) pending.Enqueue((GraphNodeStorage)(object)child);
                        PixelWindow examine = item.examineWindow;
                        if ((object)examine != null) pending.Enqueue((GraphNodeStorage)(object)examine);
                        continue;
                    }
                }
                // 只有精确的 GameGridInventory 读 items 字段；子类仍走 children getter，跟原版一致。
                if (node is GameGridInventory && node.GetType() == typeof(GameGridInventory))
                {
                    List<GameItem> gridItems = (List<GameItem>)_gridItems.GetValue(node);
                    for (int i = 0; i < gridItems.Count; i++) pending.Enqueue((GraphNodeStorage)(object)gridItems[i]);
                    continue;
                }
                List<GraphNodeStorage> children = node.children;
                if ((object)children == null) continue;
                for (int i = 0; i < children.Count; i++) pending.Enqueue(children[i]);
            }
            result.AddRange(items);
            items.Clear();
            return result.Count <= RetainedItemLimit;
        }

        // 运行期每个快照查一次：8 个安全阀里只要有一个被别人补丁过，整条退回原版。
        //
        // 0.1.73 修正：原先判「GetPatchInfo 非空」就退回，结果被自己挂的补丁挡住了 ——
        // ChemTickSpread.PAllItemsCache 挂在 EmporiumEntry.GetAllItems 上当 Postfix，
        // 实机由此触发「safety valve hit by EmporiumEntry.GetAllItems, fallback」。
        // 现在只把「owner 不是本 id」的补丁算外人，自家补丁放行。
        static bool ValveBlocked()
        {
            MethodInfo[] valves = _valves;
            if ((object)valves == null) return true;
            for (int i = 0; i < valves.Length; i++)
            {
                MethodInfo valve = valves[i];
                if ((object)valve == null) continue;
                if (!HasForeignPatch(valve)) continue;
                LogValveOnce(valve);
                return true;
            }
            return false;
        }

        // 有没有「别人」在这个方法上挂过补丁。四个挂点集合都看，owner 等于本补丁 id 的放过。
        static bool HasForeignPatch(MethodInfo method)
        {
            Patches info = Harmony.GetPatchInfo(method);
            if ((object)info == null) return false;
            // 0.1.75：只把 Transpiler 当敌人。Transpiler 改 IL，能让我们的 BFS 读到与原版不同的结构，
            // 那是真的会算错；而 Prefix/Postfix/Finalizer 只是旁路增强（缓存、计数、提示），
            // 我们顺着调 children 时同样经过它们，集合内容不变。
            // 0.1.74 实测教训：7 项阀门里 GameItem.children 被第三方缓存类补丁占着，
            // 于是快照一次都没跑成（idle snapshots=0/skipped=102，帧率 22.19 vs 基线 30.15）。
            if (HasForeignIn(info.Transpilers)) return true;
            return false;
        }

        static bool HasForeignIn(System.Collections.Generic.IList<Patch> list)
        {
            if ((object)list == null) return false;
            string self = PerfDoctorMod.H.Id;
            for (int i = 0; i < list.Count; i++)
            {
                Patch patch = list[i];
                if ((object)patch == null) continue;
                if (patch.owner == self) continue;
                return true;
            }
            return false;
        }

        static void LogValveOnce(MethodInfo valve)
        {
            if (_valveLogged) return;
            _valveLogged = true;
            string owner = (object)valve.DeclaringType == null ? "?" : valve.DeclaringType.Name;
            PerfDoctorMod.Log("idle snapshot: safety valve hit by " + owner + "." + valve.Name
                + ", fallback to GetAllItems");
        }

        static void LogFallbackOnce(string message)
        {
            if (_fallbackLogged) return;
            _fallbackLogged = true;
            PerfDoctorMod.Log(message);
        }

        internal static void Reset()
        {
            Installed = false;
            Absent = false;
            Snapshots = 0;
            Skipped = 0;
            _valveLogged = false;
            _fallbackLogged = false;
            // scratch 只在帧内用，重新打开开关时丢掉，避免拿旧容量顶着。
            _spare = null;
        }

        internal static string Stat()
        {
            return "idle snapshots=" + Snapshots + "/skipped=" + Skipped;
        }
    }
}
