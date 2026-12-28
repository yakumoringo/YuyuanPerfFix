using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    // 票 03：形状重建批处理。批量操作（卖出 / 进店加载 / 清档案袋 / 睡觉结算）进行中时，
    // GameItem.ValidateShapeState（反编译 Assembly-CSharp.decompiled.cs:200631-200652）会被
    // 同一批物品反复触发：每次都重算 ComputeModifiedShapeState（:200654）再递归校验父物品
    // （:200647-200650）。本类把批量期内的重建压掉，深度归零时统一重放一次。
    //
    // 三层结构：
    //   1. 深度计数：四条锚点 Prefix 里 _depth++，Finalizer 里 _depth--（用 Finalizer 而不是
    //      Postfix，异常路径也回落）；_depth 归零时重放登记表并清空。
    //   2. 批次内去重登记：_depth > 0 时 ValidateShapeState 的 Prefix 把实例登记进
    //      HashSet + List（List 保顺序重放）并返回 false 压掉本次重建；已登记过的直接 true
    //      路径返回 false，不再重复登记。
    //   3. 深度归零统一重放：逐个调原始 ValidateShapeState。_replaying 护栏让重放期间该方法的
    //      Prefix 放行原版（含它自己的父物品递归），避免重放里再被登记成递归。
    //
    // 锚点（各挂一对进/出，行号为反编译出处）：
    //   PlayerStore.SellItem(GameItem)                :100192  卖出
    //   EmporiumEntry.Start()                         :220218  进店加载
    //   SoldItem.HandleSoldItem()                     :141526  清档案袋
    //   ChemicalHelper.RunNightlyChemicalSimulation() :34933   睡觉结算
    //
    // 边界：
    //   1. 主体取覆盖面最广的 perf_tuner 方案（Burst.cs：深度计数 + 去重登记 + 统一重放）；
    //      另外只借用 performance_fixes / ps_performance_compat 的 ShapeChecks.cs 一个判据
    //      （走查层早返回，见第四层），不叠加 chiqingsan 的 BatchValidateSkip.cs。
    //   2. 任一锚点解析不到只少挂那条，其余照常；靶点本身解析不到才整项不装。
    //   3. 让位给原模组：同一靶点上已有别人的补丁就不装（避免双重补丁）。判定先按
    //      manifest ID 认已知同类模组（TypeByName 分不开 performance_fixes 与
    //      ps_performance_compat，两家同名同命名空间），再按 Harmony.GetPatchInfo 兜
    //      未知模组。启动期只查一次，之后不再重判。
    //   4. 开关关闭时 Prefix 首行直接放行，走原版，不计数。
    //   5. 不引入配置键：深度与登记上限用常量。
    internal static class ShapeBatch
    {
        // 深度上限：正常批量最多 2~3 层嵌套，64 足够；超了不再计数（该次 Prefix 的 __state
        // 留 0，Finalizer 就不动），避免某条链路没回落时把后续重建一直吞掉。
        const int MaxDepth = 64;
        // 登记上限：一次批量涉及的物品量级远小于此；到顶就放行原版，不让登记表无限长。
        const int MaxTouched = 32768;

        internal static bool Installed;
        internal static bool Absent;
        // stat 行用：批次区间开合次数 / 批次内被压掉的重复重建次数。
        internal static int Bursts;
        internal static int Suppressed;

        static int _depth;
        // 0.1.87 帧级泄漏保护：_depth 只在同一帧内才允许嵌套。跨帧还没回落，说明某条锚点
        // 的 Finalizer 没跑到（原方法被别的 Prefix 跳过、或 ExternalEnd 提前 return），
        // 不兜的话 _depth 会永久 >0，之后全游戏所有 ValidateShapeState 都被压掉 ——
        // 这正是鼠标拖拽原料进雪克杯失灵、而键盘投料不受影响的那条路（键盘不经过本方法）。
        static int _depthFrame = -1;
        internal static int LeakedDepths;
        // 重放期间为真：ValidatePrefix 直接放行，重放里不再登记。
        static bool _replaying;
        // 补丁一旦挂上，IL 不会因 Reset 回滚，所以不能补第二遍（同 IdleSnapshot）。
        static bool _patched;
        // 去重 + 顺序重放的双结构。
        static readonly HashSet<GameItem> _touched = new HashSet<GameItem>();
        static readonly List<GameItem> _touchedList = new List<GameItem>();
        static MethodInfo _validatePrefix;
        static MethodInfo _beginAnchor;
        static MethodInfo _endAnchor;
        static MethodInfo _walkTranspiler;
        // 第四层计数：走查次数与早返回次数（并入 Stat）。
        internal static long Walks;
        internal static long WalksSkipped;
        // 早返回复用的空表，避免每次分配（同 ShapeChecks.none）。
        static readonly List<GameInventory> _noInventories = new List<GameInventory>();

        internal static void Install(Harmony h)
        {
            if (!Config.ShapeBatchOn) return;
            Acquire(h);
        }

        static void Acquire(Harmony h)
        {
            if (Installed || (object)h == null) return;
            try
            {
                if (_patched)
                {
                    // 开关关掉再打开会走 Reset（Installed 置假），但 IL 补丁还在。
                    Installed = true;
                    return;
                }
                // 让位：同一靶点上已有别人的补丁就不装，两边各挂一套就是双重补丁。
                // 判据两步：①按 manifest ID 认已知同类模组 —— TypeByName 分不开
                // performance_fixes 与 ps_performance_compat（两家都叫
                // PerformanceFixes.PerformanceMod），只有 ID 唯一；②认不出来时看靶点上
                // 已有的 Harmony 补丁，别人挂过 Prefix/Postfix/Transpiler 任一种就退让
                // （hyper_warehouse 只挂 Postfix 做 NotifyChanged，压掉它会漏刷新）。
                string yielder = YieldOwner();
                if ((object)yielder != null)
                {
                    Absent = true;
                    PerfDoctorMod.Log("shape batch: yielding to " + yielder);
                    return;
                }
                MethodInfo target = Resolve();
                if ((object)target == null)
                {
                    // 目标解析不到（游戏更新/改名）：跳过并置 Absent，别让 LateInstallHost
                    // 每秒重试（0.1.70 之前 handbook 就是这么刷屏的）。
                    Absent = true;
                    return;
                }
                try
                {
                    h.Patch(target, prefix: new HarmonyMethod(_validatePrefix));
                }
                catch (Exception e)
                {
                    Absent = true;
                    PerfDoctorMod.Log("shape batch: target patch failed: " + e.Message);
                    return;
                }
                int anchors = PatchAnchors(h);
                PatchShapeWalk(h);
                _patched = true;
                Installed = true;
                PerfDoctorMod.Log("shape batch: patched " + anchors + "/4 anchors");
            }
            catch (Exception e)
            {
                // 装不上就彻底放弃这一项，别让异常冒到安装器循环里拖累别的补丁。
                Absent = true;
                PerfDoctorMod.Log("shape batch install error: " + e.Message);
            }
        }

        // 让位判定：靶点（GameItem.ValidateShapeState）上已有别人的 Harmony 补丁就让开。
        // 不看类型名 —— performance_fixes 与 ps_performance_compat 都是
        // namespace PerformanceFixes + PerformanceMod，TypeByName 分不开；而
        // hyper_warehouse 只挂 Postfix 做 NotifyChanged，类型名也认不出来。
        // 这里四种补丁全看：本项会在作用域内直接压掉靶点，别人的 Prefix/Postfix
        // 一个都不会跑到，Postfix 丢的就是它的副作用（同 R1 的柜子目录不刷新）。
        // 只判安装期一次：比本补丁更晚加载的模组看不到，这点写在日志里。
        // 返回要让位的描述，没人占位返回 null。
        static string YieldOwner()
        {
            MethodInfo target = AccessTools.Method(typeof(GameItem), "ValidateShapeState", Type.EmptyTypes);
            if ((object)target == null) return null;
            Patches info = Harmony.GetPatchInfo(target);
            if ((object)info == null) return null;
            string self = PerfDoctorMod.H.Id;
            string owner = ForeignOwner(info.Prefixes, self);
            if ((object)owner == null) owner = ForeignOwner(info.Postfixes, self);
            if ((object)owner == null) owner = ForeignOwner(info.Transpilers, self);
            if ((object)owner == null) owner = ForeignOwner(info.Finalizers, self);
            if ((object)owner == null) return null;
            return "foreign ValidateShapeState patch, owner=" + owner;
        }

        static string ForeignTranspilerOwner(MethodInfo method)
        {
            Patches info = Harmony.GetPatchInfo(method);
            if ((object)info == null) return null;
            return ForeignOwner(info.Transpilers, PerfDoctorMod.H.Id);
        }

        static string ForeignOwner(System.Collections.Generic.IList<Patch> list, string self)
        {
            if ((object)list == null) return null;
            for (int i = 0; i < list.Count; i++)
            {
                Patch patch = list[i];
                if ((object)patch == null) continue;
                if (patch.owner == self) continue;
                return patch.owner;
            }
            return null;
        }

        // 第四层：走查层早返回（判据来自 ps_performance_compat 的 ShapeChecks.cs）。
        // ComputeModifiedShapeState 首行就是 GraphUtils.FindChildrenType<GameInventory>(this)
        // 全量 BFS；而 GameItem.children 只装 child 与 examineWindow 两项，两者皆空时
        // BFS 除根节点外必然为空 —— 这时直接返回空表，结果与原方法一致。
        // 失败只记日志，不影响前三层（主补丁已经挂上，这一层是纯增益）。
        static void PatchShapeWalk(Harmony h)
        {
            try
            {
                MethodInfo target = AccessTools.Method(typeof(GameItem), "ComputeModifiedShapeState");
                if ((object)target == null)
                {
                    PerfDoctorMod.Log("shape batch: shape walk skipped, ComputeModifiedShapeState missing");
                    return;
                }
                // 这一层挂的是 Transpiler，同一方法上再叠别人的 Transpiler 会互相看不到对方的
                // 调用形态（ps_performance_compat 就断言「必须正好一处」否则抛异常），
                // 所以只让第四层退出，前三层照常。
                string walkOwner = ForeignTranspilerOwner(target);
                if ((object)walkOwner != null)
                {
                    PerfDoctorMod.Log("shape batch: shape walk skipped, foreign transpiler on ComputeModifiedShapeState, owner=" + walkOwner);
                    return;
                }
                _walkTranspiler = AccessTools.Method(typeof(ShapeBatch), "WalkTranspiler");
                if ((object)_walkTranspiler == null)
                {
                    PerfDoctorMod.Log("shape batch: shape walk skipped, transpiler entry missing");
                    return;
                }
                h.Patch(target, transpiler: new HarmonyMethod(_walkTranspiler));
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("shape batch: shape walk patch failed: " + e.Message);
            }
        }

        // 把 ComputeModifiedShapeState 里的 FindChildrenType<GameInventory> 调用换成
        // WalkInventories。必须正好命中一处，否则不动（游戏更新改了体，宁可少优化）。
        static IEnumerable<CodeInstruction> WalkTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            List<CodeInstruction> list = new List<CodeInstruction>(instructions);
            MethodInfo walk = AccessTools.Method(typeof(GraphUtils), "FindChildrenType");
            MethodInfo self = AccessTools.Method(typeof(ShapeBatch), "WalkInventories");
            if ((object)walk == null || (object)self == null)
            {
                PerfDoctorMod.Log("shape batch: shape walk transpiler skipped, resolve failed");
                return list;
            }
            // 两遍：先只计数，确认唯一调用点后再就地改写，回滚时原序列没被动过。
            int hit = 0;
            for (int i = 0; i < list.Count; i++)
            {
                MethodInfo operand = list[i].operand as MethodInfo;
                if ((object)operand == null) continue;
                if (!operand.IsGenericMethod) continue;
                if (!operand.GetGenericMethodDefinition().Equals(walk)) continue;
                Type[] args = operand.GetGenericArguments();
                if (args.Length != 1 || args[0] != typeof(GameInventory)) continue;
                hit++;
            }
            if (hit != 1)
            {
                PerfDoctorMod.Log("shape batch: shape walk skipped, expected 1 call site but found " + hit);
                return list;
            }
            for (int i = 0; i < list.Count; i++)
            {
                MethodInfo operand = list[i].operand as MethodInfo;
                if ((object)operand == null) continue;
                if (!operand.IsGenericMethod) continue;
                if (!operand.GetGenericMethodDefinition().Equals(walk)) continue;
                Type[] args = operand.GetGenericArguments();
                if (args.Length != 1 || args[0] != typeof(GameInventory)) continue;
                list[i].opcode = OpCodes.Call;
                list[i].operand = self;
            }
            PerfDoctorMod.Log("shape batch: shape walk early-return installed");
            return list;
        }

        // 与原 FindChildrenType<GameInventory> 同签名。child 与 examineWindow 皆空时
        // 子树里不可能再出现 GameInventory，返回共享空表；否则原样交给原方法。
        static List<GameInventory> WalkInventories(GraphNodeStorage node, Func<GameInventory, bool> filter, Func<GameInventory, bool> passthrough)
        {
            Walks++;
            GameItem item = node as GameItem;
            if ((object)item != null && (object)filter == null && (object)passthrough == null
                && (object)item.child == null && (object)item.examineWindow == null)
            {
                WalksSkipped++;
                return _noInventories;
            }
            return GraphUtils.FindChildrenType<GameInventory>(node, filter, passthrough);
        }

        // 解析靶点与三个补丁入口。任一为空就整项不装。
        static MethodInfo Resolve()
        {
            // H7：查目标方法必须传准确参数类型（ValidateShapeState 无参实例方法）。
            MethodInfo target = AccessTools.Method(typeof(GameItem), "ValidateShapeState", Type.EmptyTypes);
            if ((object)target == null)
            {
                PerfDoctorMod.Log("shape batch: target missing: GameItem.ValidateShapeState, skip install (game updated?)");
                return null;
            }
            // H7：本类补丁方法只给名字，不传 Type.EmptyTypes（同 IdleSnapshot）。
            _validatePrefix = AccessTools.Method(typeof(ShapeBatch), "ValidatePrefix");
            _beginAnchor = AccessTools.Method(typeof(ShapeBatch), "BeginAnchor");
            _endAnchor = AccessTools.Method(typeof(ShapeBatch), "EndAnchor");
            if ((object)_validatePrefix == null || (object)_beginAnchor == null || (object)_endAnchor == null)
            {
                PerfDoctorMod.Log("shape batch: patch entry missing, skip install");
                return null;
            }
            return target;
        }

        // 四条锚点各挂一对进/出。单条解析或挂接失败只少那条，返回实际挂上的数量。
        static int PatchAnchors(Harmony h)
        {
            MethodInfo[] anchors = new MethodInfo[]
            {
                Anchor(typeof(PlayerStore), "SellItem", new Type[] { typeof(GameItem) }),
                Anchor(typeof(EmporiumEntry), "Start", Type.EmptyTypes),
                Anchor(typeof(SoldItem), "HandleSoldItem", Type.EmptyTypes),
                Anchor(typeof(ChemicalHelper), "RunNightlyChemicalSimulation", Type.EmptyTypes),
            };
            string[] labels = new string[]
            {
                "PlayerStore.SellItem",
                "EmporiumEntry.Start",
                "SoldItem.HandleSoldItem",
                "ChemicalHelper.RunNightlyChemicalSimulation",
            };
            int ok = 0;
            for (int i = 0; i < anchors.Length; i++)
            {
                if ((object)anchors[i] == null)
                {
                    PerfDoctorMod.Log("shape batch: anchor missing: " + labels[i] + ", skip this anchor");
                    continue;
                }
                try
                {
                    h.Patch(anchors[i],
                        prefix: new HarmonyMethod(_beginAnchor),
                        finalizer: new HarmonyMethod(_endAnchor));
                    ok++;
                }
                catch (Exception e)
                {
                    PerfDoctorMod.Log("shape batch: anchor patch failed: " + labels[i] + ": " + e.Message);
                }
            }
            return ok;
        }

        // 单条锚点解析，异常只打日志并返回空，避免一条歧义匹配拖垮整项安装。
        static MethodInfo Anchor(Type type, string name, Type[] parameters)
        {
            try
            {
                return AccessTools.Method(type, name, parameters);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("shape batch: anchor lookup error: " + type.Name + "." + name + ": " + e.Message);
                return null;
            }
        }

        // ---- 第三层：靶方法压制 ----

        // 批量内：登记一次并压掉本次重建。已登记过的只返回 false，不再重复登记。
        static bool ValidatePrefix(GameItem __instance)
        {
            if (!Config.ShapeBatchOn) return true;
            if (_depth <= 0 || _replaying) return true;
            if ((object)__instance == null) return true;
            if (_touchedList.Count >= MaxTouched) return true;
            if (_touched.Add(__instance))
            {
                _touchedList.Add(__instance);
            }
            Suppressed++;
            return false;
        }

        // ---- 第一层：批量锚点进出 ----

        // __state = 1 表示本次调用的深度是我加的，Finalizer 据此配对，未计数时不动。
        static bool BeginAnchor(out int __state)
        {
            __state = 0;
            if (!Config.ShapeBatchOn) return true;
            if (_depth >= MaxDepth) return true;
            EnterDepth();
            if (_depth == 1) Bursts++;
            __state = 1;
            return true;
        }

        // 进批次：跨帧的旧 _depth 一律当泄漏清掉（登记表也一并清，那批物品已经过了一帧）。
        static void EnterDepth()
        {
            int frame = Time.frameCount;
            if (_depthFrame != frame)
            {
                if (_depth > 0)
                {
                    LeakedDepths++;
                    if (LeakedDepths <= 8)
                    {
                        PerfDoctorMod.Log("shape batch: depth leak " + _depth + " reset at frame " + frame);
                    }
                    _touched.Clear();
                    _touchedList.Clear();
                }
                _depth = 0;
                _depthFrame = frame;
            }
            _depth++;
        }

        // 出批次：归零时把帧标记也清掉。
        static void LeaveDepth()
        {
            if (_depth > 0) _depth--;
            if (_depth == 0) _depthFrame = -1;
        }

        // Finalizer 而不是 Postfix：锚点里抛异常（含原方法抛的）也要把深度吐回去，
        // 否则会卡在「永久在批次内」导致形状永不刷新。
        static Exception EndAnchor(Exception __exception, int __state)
        {
            if (__state <= 0) return __exception;
            LeaveDepth();
            if (_depth == 0)
            {
                try
                {
                    Flush();
                }
                catch (Exception e)
                {
                    PerfDoctorMod.Log("shape batch flush error: " + e.Message);
                }
            }
            return __exception;
        }

        // ---- 第二层：深度归零统一重放 ----

        static void Flush()
        {
            // 重放途中又有锚点开合时不再嵌套重放（那批物品本来就会各自跑原版）。
            if (_replaying) return;
            int count = _touchedList.Count;
            if (count == 0) return;
            _replaying = true;
            try
            {
                for (int i = 0; i < count; i++)
                {
                    GameItem item = _touchedList[i];
                    if ((object)item == null) continue;
                    GameItemElement element = item as GameItemElement;
                    if ((object)element != null && element.IsDestroyed()) continue;
                    try
                    {
                        // 走的仍是打过 Prefix 的方法，_replaying 让 Prefix 放行原版。
                        item.ValidateShapeState();
                    }
                    catch (Exception e)
                    {
                        PerfDoctorMod.Log("shape batch replay error: " + e.Message);
                    }
                }
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("shape batch replay outer error: " + e.Message);
            }
            finally
            {
                _replaying = false;
                _touched.Clear();
                _touchedList.Clear();
            }
        }

        internal static void Reset()
        {
            // 配置开关切换会走这里：先把攒着的物品刷掉，别让它们停在旧形状上。
            try
            {
                Flush();
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("shape batch reset flush error: " + e.Message);
            }
            Installed = false;
            Absent = false;
            Bursts = 0;
            Suppressed = 0;
            LeakedDepths = 0;
            _depth = 0;
            _depthFrame = -1;
        }

        // 票 04 用：分帧接管期间手动替本票开合批次区间。逻辑与 BeginAnchor/EndAnchor 同源，
        // 只是不需要 Harmony 的 __state 配对。
        internal static void ExternalBegin()
        {
            if (!Config.ShapeBatchOn) return;
            if (_depth >= MaxDepth) return;
            EnterDepth();
            if (_depth == 1) Bursts++;
        }

        internal static void ExternalEnd()
        {
            // 0.1.87：原来首行是 if (!Installed) return;，Installed 被 Reset 清掉时这里会跳过
            // _depth--，直接造成永久泄漏。改成只看 _depth，谁开的谁负责吐回去。
            if (_depth <= 0) return;
            LeaveDepth();
            if (_depth == 0)
            {
                try
                {
                    Flush();
                }
                catch (Exception e)
                {
                    PerfDoctorMod.Log("shape batch flush error: " + e.Message);
                }
            }
        }

        internal static string Stat()
        {
            return "shape batch bursts=" + Bursts + "/suppressed=" + Suppressed
                + "/depth=" + _depth + "/leak=" + LeakedDepths
                + "/walk=" + Walks + "/walkskip=" + WalksSkipped;
        }
    }
}
