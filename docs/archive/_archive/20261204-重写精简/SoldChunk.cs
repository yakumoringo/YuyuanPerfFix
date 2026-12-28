using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    // 票 04：卖出分帧。把「已售物品」的结算摊到多帧，每帧只花 Config.SoldChunkBudgetMs 毫秒。
    //
    // 靶点选 SoldItem.HandleSoldItem()（反编译 Assembly-CSharp.decompiled.cs:141526-141576）：
    // 它是唯一的已售物品结算入口，由 PlayerStore.OnShutterOpened() 在开闸时调用（:98756，调用点
    // :98763）。方法体本身干四件事，全在同一帧：
    //   1. 逐件犯罪/化学判定：遍历 PlayerStore.soldItemsTracker（字段 :97939），
    //      GetGameItem（:141615）后乘 CanReport（ChemicalFeedbackHelper:33506）再 CheckSoldChem
    //      （SecData:6698）——:141528-141539。
    //   2. 化学反馈选取：SelectEligibleChemicalItem（:141578-141613）按顾客分组并写 feedbackLevel。
    //   3. 反馈结算：分组内 RNG.Roll（:61828）与 GenerateReaction（:33525）——:141545-141570。
    //   4. 清 tracker（:141571）并销毁售出栏里所有展示物品（:141572-141575，soldElement 见
    //      EmporiumEntry:220176），一件一次 Destroy，上百件时就是单帧长卡顿的主因。
    //
    // 做法：HandleSoldItem 挂 Prefix。件数低于门槛时返回 true 完全走原版；达到门槛时把 tracker
    // 快照下来、返回 false 接管，之后每帧由 SoldChunk.Tick()（挂在 LateInstallHost.Update 里）
    // 按帧预算推进四个阶段：逐件判定 → 化学选取 → 反馈结算 → 销毁售出栏。推进单位是「一件/一组」，
    // 单帧超预算就停在下一帧继续。原版的读写顺序保持不变：tracker 在化学选取之后才清，所以直接调
    // 原版 SelectEligibleChemicalItem，不复制它的分组逻辑；反馈阶段的日志与判定条件与原版一致。
    //
    // 边界：
    //   1. 门槛 120 件（原模组 drag_perf_fix 的 MinChunkCount 也是 120）：低于门槛完全走原版，
    //      Runs/Chunked 都不增长。
    //   2. 与票 03（形状重建批处理）协调：接管期间手动开一个 ShapeBatch 批次区间，收尾时关掉并
    //      统一重放，否则分帧段内的形状重建会退化回逐件重建（03 自己的进/出锚点只覆盖原版那一帧）。
    //   3. 分帧中途异常（含单件处理异常、阶段推进异常、运行期关开关）：剩余物品同步补齐，不丢件；
    //      同步补齐也失败时 tracker 保持原样，下次 HandleSoldItem 照常处理。
    //   4. 让位 drag_perf_fix（入口类 DragPerfFix.ModEntry，反编译库
    //      drag_perf_fix/v1.31.14/DragPerfFix/DragPerfFix/ModEntry.cs:10,12）。不锁游戏程序集版本：
    //      靶点或任一被调符号解析不到就打日志跳过。
    //   5. 开关关闭时 Prefix 首行放行、Tick 首行早退，零计数零副作用。
    internal static class SoldChunk
    {
        // 低于这个件数完全走原版（票面：50 件走原版、300 件分帧；原模组取 120）。
        const int MinChunkCount = 120;

        // Stopwatch tick → 毫秒。每帧预算取 Config.SoldChunkBudgetMs（默认 12，面板范围 4-40）。
        static readonly double TickToMs = 1000.0 / (double)Stopwatch.Frequency;

        // 分帧阶段。推进顺序固定：判定 → 化学选取 → 反馈结算 → 销毁售出栏。
        const int PhaseNone = 0;
        const int PhaseChecks = 1;
        const int PhaseSelect = 2;
        const int PhaseFeedback = 3;
        const int PhaseDestroy = 4;

        // 同步补齐的循环上限：正常一批最多上万件，到顶说明推进逻辑没前进，停下来交给下一次调用。
        const int SyncGuard = 1000000;

        internal static bool Installed;
        internal static bool Absent;
        // stat 行用：进入分帧的次数 / 实际被摊到多帧的物品数。
        internal static int Runs;
        internal static int Chunked;

        // 补丁一旦挂上，IL 不会因 Reset 回滚，所以不能补第二遍（同 IdleSnapshot）。
        static bool _patched;
        static MethodInfo _prefix;

        static bool _running;
        static int _phase;
        // 本批的 tracker 快照（顺序与 tracker 前 N 条一致）。
        static SoldItem[] _snapshot;
        static int _items;
        static int _checkAt;
        // 原版 SelectEligibleChemicalItem 的返回：代表性条目 / 同顾客的相关条目。
        static List<SoldItem> _eligible;
        static List<List<SoldItem>> _related;
        static int _feedbackAt;
        // 售出栏展示物品快照：从末尾往前销毁，与原版 :141572 的倒序一致。
        static GameItem[] _destroyItems;
        static int _destroyAt;
        static int _destroyed;
        // 票 03 的批次区间是否由本批开过；收尾或异常时据此配对关闭。
        static bool _shapeOpened;
        // 收尾日志用：本批开始时刻与帧号。
        static long _startTicks;
        static int _startFrame;

        internal static void Install(Harmony h)
        {
            if (!Config.SoldChunkOn) return;
            Acquire(h);
        }

        static void Acquire(Harmony h)
        {
            if (Installed || (object)h == null) return;
            try
            {
                // H6：TypeByName 实参必须是内联字面量。让位：原模组在装就让它来干，
                // 两边同时挂 SoldItem.HandleSoldItem 就是双重补丁。
                if ((object)AccessTools.TypeByName("DragPerfFix.ModEntry") != null)
                {
                    Absent = true;
                    PerfDoctorMod.Log("sold chunk: yielding to drag-perf-fix");
                    return;
                }
                if (_patched)
                {
                    // 开关关掉再打开会走 Reset（Installed 置假），但 IL 补丁还在。
                    Installed = true;
                    return;
                }
                // H7：查目标方法必须传准确参数类型（HandleSoldItem 为静态无参）。
                MethodInfo target = AccessTools.Method(typeof(SoldItem), "HandleSoldItem", Type.EmptyTypes);
                if ((object)target == null)
                {
                    Absent = true;
                    PerfDoctorMod.Log("sold chunk: target missing: SoldItem.HandleSoldItem, skip install (game updated?)");
                    return;
                }
                if (!Resolve())
                {
                    // 被调符号解析不到（游戏更新/改名）：跳过并置 Absent，别让 LateInstallHost
                    // 每秒重试（0.1.70 之前 handbook 就是这么刷屏的）。
                    Absent = true;
                    return;
                }
                try
                {
                    h.Patch(target, prefix: new HarmonyMethod(_prefix));
                }
                catch (Exception e)
                {
                    Absent = true;
                    PerfDoctorMod.Log("sold chunk: target patch failed: " + e.Message);
                    return;
                }
                _patched = true;
                Installed = true;
                // 票面第一验收项要求这一行逐字出现。
                PerfDoctorMod.Log("sold chunk: patched (>=120 items)");
            }
            catch (Exception e)
            {
                // 装不上就彻底放弃这一项，别让异常冒到安装器循环里拖累别的补丁。
                Absent = true;
                PerfDoctorMod.Log("sold chunk install error: " + e.Message);
            }
        }

        // 逐项核对运行期真正调用的游戏符号，并解析本类补丁入口；任一缺失就整项不装。
        // 行号出处见文件头；H7：查目标方法必须传准确参数类型。
        static bool Resolve()
        {
            // 本类补丁方法只给名字，不传 Type.EmptyTypes（同 IdleSnapshot）。
            _prefix = AccessTools.Method(typeof(SoldChunk), "Prefix");
            MethodInfo select = AccessTools.Method(typeof(SoldItem), "SelectEligibleChemicalItem", Type.EmptyTypes);
            MethodInfo getItem = AccessTools.Method(typeof(SoldItem), "GetGameItem", Type.EmptyTypes);
            MethodInfo canReport = AccessTools.Method(typeof(ChemicalFeedbackHelper), "CanReport",
                new Type[] { typeof(GameItem), typeof(SoldItem) });
            MethodInfo reaction = AccessTools.Method(typeof(ChemicalFeedbackHelper), "GenerateReaction",
                new Type[] { typeof(GameItem), typeof(SoldItem), typeof(List<SoldItem>) });
            MethodInfo checkSoldChem = AccessTools.Method(typeof(SecData), "CheckSoldChem",
                new Type[] { typeof(GameItem), typeof(SoldItem) });
            MethodInfo roll = AccessTools.Method(typeof(RNG), "Roll", new Type[] { typeof(int) });

            MethodInfo[] methods = new MethodInfo[]
            {
                _prefix, select, getItem, canReport, reaction, checkSoldChem, roll,
            };
            string[] names = new string[]
            {
                "SoldChunk.Prefix",
                "SoldItem.SelectEligibleChemicalItem",
                "SoldItem.GetGameItem",
                "ChemicalFeedbackHelper.CanReport",
                "ChemicalFeedbackHelper.GenerateReaction",
                "SecData.CheckSoldChem",
                "RNG.Roll",
            };
            for (int i = 0; i < methods.Length; i++)
            {
                if ((object)methods[i] != null) continue;
                PerfDoctorMod.Log("sold chunk: target missing: " + names[i] + ", skip install (game updated?)");
                return false;
            }
            return true;
        }

        // ---- Prefix：按件数决定是否接管 ----

        static bool Prefix()
        {
            if (!Config.SoldChunkOn) return true;
            // 已在分帧中：原版这次调用（清 tracker + 销毁售出栏）的活已经由 Tick 接手，
            // 直接跳过；分帧期间新登记的条目留在 tracker 里，下次调用再处理。
            if (_running) return false;
            PlayerStore store = PlayerStore.Instance;
            if ((object)store == null || store.soldItemsTracker == null) return true;
            List<SoldItem> tracker = store.soldItemsTracker;
            int count = tracker.Count;
            if (count < MinChunkCount) return true;
            try
            {
                // 只快照，不动 tracker：原版顺序是「逐件判定 → 从 tracker 选化学反馈 → 清 tracker」，
                // 化学选取那一步还要读 tracker，所以清空推迟到销毁阶段之前。
                _snapshot = new SoldItem[count];
                for (int i = 0; i < count; i++)
                {
                    _snapshot[i] = tracker[i];
                }
                _items = count;
                _checkAt = 0;
                _eligible = null;
                _related = null;
                _feedbackAt = 0;
                _destroyItems = null;
                _destroyAt = -1;
                _destroyed = 0;
                _phase = PhaseChecks;
                _startTicks = Stopwatch.GetTimestamp();
                _startFrame = Time.frameCount;
                Runs++;
                _running = true;
                // 票面与 03 的协调：分帧段内手动替形状重建批次开区间，收尾时 EndInterval 关。
                _shapeOpened = true;
                ShapeBatch.ExternalBegin();
                return false;
            }
            catch (Exception e)
            {
                // 快照都没取成：状态什么都没动，交回原版。
                PerfDoctorMod.Log("sold chunk: takeover failed, fallback to vanilla: " + e.Message);
                ResetState();
                return true;
            }
        }

        // ---- Tick：每帧按预算推进（由 LateInstallHost.Update 调用）----

        internal static void Tick()
        {
            if (!Config.SoldChunkOn)
            {
                // 运行期把开关关掉时把这批同步补齐，别把半截状态留到下次营业。
                if (_running) FinishSync("sold chunk: switch off mid-batch, finishing synchronously");
                return;
            }
            if (!_running) return;
            try
            {
                long started = Stopwatch.GetTimestamp();
                while (_running && !OutOfBudget(started))
                {
                    Step();
                }
            }
            catch (Exception e)
            {
                FinishSync("sold chunk: mid-batch error, finishing synchronously: " + e.Message);
            }
        }

        static bool OutOfBudget(long started)
        {
            int budget = Config.SoldChunkBudgetMs;
            if (budget < 1) budget = 1;
            double usedMs = (double)(Stopwatch.GetTimestamp() - started) * TickToMs;
            return usedMs >= budget;
        }

        static void Step()
        {
            if (_phase == PhaseChecks)
            {
                StepChecks();
                return;
            }
            if (_phase == PhaseSelect)
            {
                BeginFeedback();
                return;
            }
            if (_phase == PhaseFeedback)
            {
                StepFeedback();
                return;
            }
            if (_phase == PhaseDestroy)
            {
                StepDestroy();
                return;
            }
            Finish();
        }

        // 阶段一：逐件犯罪/化学判定（原版 :141528-141539）。
        static void StepChecks()
        {
            if (_checkAt >= _snapshot.Length)
            {
                _phase = PhaseSelect;
                return;
            }
            SoldItem item = _snapshot[_checkAt];
            _checkAt++;
            Chunked++;
            if ((object)item == null) return;
            try
            {
                GameItem gameItem = item.GetGameItem();
                if ((object)gameItem == null)
                {
                    PerfDoctorMod.Log("sold chunk: HandleSoldItem found null item");
                }
                else if (ChemicalFeedbackHelper.CanReport(gameItem, item))
                {
                    PlayerStore.Instance.secData.CheckSoldChem(gameItem, item);
                }
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("sold chunk: per-item check error: " + e.Message);
            }
        }

        // 阶段二：化学反馈选取（原版 :141540，直接调原版方法，不复制分组逻辑）。
        static void BeginFeedback()
        {
            try
            {
                (List<SoldItem>, List<List<SoldItem>>) picked = SoldItem.SelectEligibleChemicalItem();
                _eligible = picked.Item1;
                _related = picked.Item2;
                _feedbackAt = 0;
                if (_eligible.Count != _related.Count)
                {
                    PerfDoctorMod.Log("sold chunk: chem feedback error: eligible count " + _eligible.Count
                        + " != related count " + _related.Count);
                }
            }
            catch (Exception e)
            {
                // 选取失败不推进阶段：抛出给 Tick/FinishSync 处理，tracker 原样保留。
                throw new Exception("SelectEligibleChemicalItem failed: " + e.Message, e);
            }
            _phase = PhaseFeedback;
        }

        // 阶段三：反馈结算（原版 :141545-141570，一组一帧内最多一组，按预算切）。
        static void StepFeedback()
        {
            if (_feedbackAt >= _eligible.Count)
            {
                _phase = PhaseDestroy;
                return;
            }
            int index = _feedbackAt;
            _feedbackAt++;
            SoldItem soldItem = _eligible[index];
            List<SoldItem> related = _related[index];
            if ((object)soldItem == null || related == null) return;
            try
            {
                int total = 0;
                bool flag = soldItem.alwaysFeedback;
                for (int i = 0; i < related.Count; i++)
                {
                    SoldItem item2 = related[i];
                    if ((object)item2 == null) continue;
                    int chance = item2.feedbackLevel * 8;
                    total += chance;
                    if (RNG.Roll(chance))
                    {
                        PerfDoctorMod.Log("ROLLED SUCCESS: Client " + item2.clientName
                            + " item " + item2.itemName + " (% Chance: " + chance + ")");
                        flag = true;
                    }
                }
                if (flag)
                {
                    PerfDoctorMod.Log("sold chunk: client " + soldItem.clientName
                        + " chemical feedback: " + soldItem.itemName);
                    ChemicalFeedbackHelper.GenerateReaction(soldItem.GetGameItem(), soldItem, related);
                }
                else
                {
                    PerfDoctorMod.Log("sold chunk: client " + soldItem.clientName
                        + " no reaction generated. Total Roll Chance: " + total + "%");
                }
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("sold chunk: chem feedback error: " + e.Message);
            }
        }

        // 阶段四：清 tracker（原版 :141571）后倒序销毁售出栏（:141572-141575）。
        static void StepDestroy()
        {
            if (_destroyAt < 0)
            {
                BeginDestroy();
                return;
            }
            GameItem item = _destroyItems[_destroyAt];
            _destroyAt--;
            try
            {
                if ((object)item != null) item.Destroy();
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("sold chunk: sold item destroy error: " + e.Message);
            }
            _destroyed++;
        }

        static void BeginDestroy()
        {
            PlayerStore store = PlayerStore.Instance;
            if ((object)store != null && store.soldItemsTracker != null)
            {
                List<SoldItem> tracker = store.soldItemsTracker;
                int kept = tracker.Count - _snapshot.Length;
                if (kept > 0)
                {
                    // 分帧期间新登记的条目不归这一批，留在 tracker 里等下一次调用处理（原版一次性
                    // 调用的语义：调用之后才登记的本来就归下一次）。
                    PerfDoctorMod.Log("sold chunk: " + kept + " item(s) tracked during batch, left for the next call");
                    tracker.RemoveRange(0, _snapshot.Length);
                }
                else
                {
                    tracker.Clear();
                }
            }
            EmporiumEntry entry = EmporiumEntry.Instance;
            if (entry == null || entry.soldElement == null)
            {
                Finish();
                return;
            }
            List<GameItem> children = entry.soldElement.childItems;
            if (children == null || children.Count == 0)
            {
                Finish();
                return;
            }
            _destroyItems = children.ToArray();
            _destroyAt = _destroyItems.Length - 1;
        }

        static void Finish()
        {
            int frames = Math.Max(1, Time.frameCount - _startFrame + 1);
            int elapsedMs = (int)((double)(Stopwatch.GetTimestamp() - _startTicks) * TickToMs);
            PerfDoctorMod.Log("sold chunk: " + _items + " items in " + frames + " frame(s) / "
                + elapsedMs + "ms (destroyed " + _destroyed + ", budget " + Config.SoldChunkBudgetMs + "ms)");
            EndInterval();
            ResetState();
        }

        // 异常/关闭时的同步补齐：把剩余阶段一次跑完，一件都不留在半截状态里。
        static void FinishSync(string reason)
        {
            if (!_running) return;
            PerfDoctorMod.Log(reason);
            try
            {
                int guard = 0;
                while (_running && guard < SyncGuard)
                {
                    Step();
                    guard++;
                }
                if (_running)
                {
                    PerfDoctorMod.Log("sold chunk: sync finish guard hit, tracker left for the next call");
                }
            }
            catch (Exception e)
            {
                // 同步补齐也失败：tracker 与售出栏都保持原样，下一次 HandleSoldItem 会重新处理。
                PerfDoctorMod.Log("sold chunk: sync finish error, tracker left for the next call: " + e.Message);
            }
            finally
            {
                EndInterval();
                ResetState();
            }
        }

        // 与票 03 的配对关闭。只关本批开过的区间，重复调用无副作用。
        static void EndInterval()
        {
            if (!_shapeOpened) return;
            _shapeOpened = false;
            try
            {
                ShapeBatch.ExternalEnd();
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("sold chunk: shape batch external end error: " + e.Message);
            }
        }

        static void ResetState()
        {
            _running = false;
            _phase = PhaseNone;
            _snapshot = null;
            _items = 0;
            _checkAt = 0;
            _eligible = null;
            _related = null;
            _feedbackAt = 0;
            _destroyItems = null;
            _destroyAt = -1;
            _destroyed = 0;
        }

        internal static void Reset()
        {
            // 正在分帧的那一批不在这里丢弃：Tick 下帧看到开关关闭会同步补齐。
            Installed = false;
            Absent = false;
            Runs = 0;
            Chunked = 0;
        }

        internal static string Stat()
        {
            return "sold chunk runs=" + Runs + "/chunked=" + Chunked;
        }
    }
}
