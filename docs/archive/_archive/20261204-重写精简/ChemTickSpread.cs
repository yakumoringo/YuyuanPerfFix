using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    // 票 05：营业态最大的单帧尖峰来自「液体容器的每秒化学结算全部挤在同一帧」。
    // 原生 EmporiumEntry.Update 每满 1 秒就 foreach 全部物品跑 onOneSecondItemFunc，
    // 其中 containerTempTick = HandleAmbientTempDrop + HandleTemperatureReaction
    // （后者串行跑 23 个化学反应 handler）。实测 364 个液体容器、单帧 13.1 万次
    // GetTagReadonly、Emp 段 196~197ms，正好对上 profiler 的慢帧。
    //
    // 这里只改「什么时候算」，公式与调用参数一律不动：
    //   前台容器（柜台正面子树；勾选 chem_front_showcase 后再加展示柜子树）：每 1 秒一次，
    //     按每帧预算摊开，不再集中在一帧。子树口径与原版 GetAllItems 的枚举一致，
    //     所以摆在柜台上的箱子、以及箱子里的瓶子都算前台（0.1.13 只认直接父库存，会漏）。
    //   其余容器（主背包、后仓、隐藏、售卖、机器内部等）：每 chem_back_seconds 秒一次，
    //     默认 5 秒，可在模组设置里改。
    // 每帧最多跑 chem_per_frame 个容器，单帧化学开销有硬上限。
    // 关掉 chem_tick_spread 即完全回到原版：原生每秒那一趟照跑。
    internal static class ChemTickSpread
    {
        // 前台根：柜台正面（默认唯一），勾选 chem_front_showcase 后并入展示柜。
        // 前台成员 = 各根子树里的全部物品（GraphUtils.FindAllChildrenType，与原版 GetAllItems 同一口径）。
        private static readonly List<GameInventory> FrontRoots = new List<GameInventory>();
        private static readonly HashSet<GameItem> FrontSet = new HashSet<GameItem>(ReferenceComparer.Instance);
        private static readonly List<GameItem> Items = new List<GameItem>();
        private static readonly List<GameItem> Front = new List<GameItem>();
        private static readonly List<GameItem> Back = new List<GameItem>();
        private static readonly Dictionary<GameItem, float> Due =
            new Dictionary<GameItem, float>(ReferenceComparer.Instance);

        private static int _frontCursor;
        private static int _backCursor;
        private static long _runs;
        private static int _frontCount;
        private static int _backCount;
        private static int _overdue;
        private static float _nextRebuild;
        private static float _nextLog = 30f;
        private static bool _rootsProbed;
        private static bool _probedShowcase;
        private static string _rootInfo = "?";
        // 探根时用的 EmporiumEntry 实例：换局/换场景后 Instance 换人，旧根引用必须作废。
        private static object _instanceRef;

        // 原生 Update 内的标记：这段时间里两个化学方法被短路，改由 Pump 排程。
        private static bool _inNativeTick;

        // 原生允许被接管的那个委托（containerTempTick）。只接管它，别的一秒回调照旧走原生。
        private static Action<GameItem, GameInventory, SlotMarker> _containerTick;
        private static bool _containerTickProbed;

        // 0.1.23：接住原生每秒分支里那次 GetAllItems 的结果，不再自己再枚举一遍。
        private static List<GameItem> _pendingAll;

        internal static bool On { get { return Config.ChemTickSpreadOn; } }

        // 只有真的接管成功（拿到原生委托）才允许短路原生调用，否则宁可不接管：
        // 若这里立旗却不排程，容器温度就永远不结算了。
        internal static void EnterNativeTick() { _inNativeTick = On && EnsureContainerTick(); }
        internal static void LeaveNativeTick() { _inNativeTick = false; }
        internal static bool AllowNativeCall() { return !_inNativeTick; }

        private static bool EnsureContainerTick()
        {
            if (_containerTickProbed) return _containerTick != null;
            _containerTickProbed = true;
            try
            {
                FieldInfo f = AccessTools.Field(typeof(ChemicalHelper), "containerTempTick");
                if (f != null)
                {
                    _containerTick = f.GetValue(null) as Action<GameItem, GameInventory, SlotMarker>;
                }
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("chem tick spread 取 containerTempTick 失败: " + e.Message);
                _containerTick = null;
            }
            return _containerTick != null;
        }

        private static void ProbeRoots()
        {
            EmporiumEntry e = EmporiumEntry.Instance;
            if ((object)e == null) return;
            // 三种情况要重探：从没探过、换局换场景（Instance 换人）、展示柜开关热改、根引用被替换。
            if (_rootsProbed && ReferenceEquals(_instanceRef, e) &&
                _probedShowcase == Config.ChemFrontShowcase && !RootsMoved(e)) return;
            try
            {
                FrontRoots.Clear();
                AddRoot(e.frontInvinvElement);
                if (Config.ChemFrontShowcase) AddRoot(e.showcaseElement);
                bool reProbe = _rootsProbed;
                _instanceRef = e;
                _probedShowcase = Config.ChemFrontShowcase;
                _rootsProbed = true;
                _rootInfo = "前台根=" + FrontRoots.Count + (Config.ChemFrontShowcase ? "（柜台+展示柜）" : "（仅柜台）");
                _nextRebuild = 0f;
                if (reProbe) RebuildFrontSet();
                PerfDoctorMod.Log("chem tick spread 根已探到（" + (reProbe ? "重探" : "首探") + "）: " +
                    _rootInfo + "，子树 " + FrontSet.Count + " 个物品");
            }
            catch (Exception ex)
            {
                _rootInfo = "根探测失败: " + ex.Message;
            }
        }

        // 根引用被替换（重开柜台库存、换局后未换 Instance）时也要重探，否则前台仍按旧引用判。
        private static bool RootsMoved(EmporiumEntry e)
        {
            if (FrontRoots.Count == 0) return true;
            if (!ReferenceEquals(FrontRoots[0], e.frontInvinvElement)) return true;
            if (Config.ChemFrontShowcase)
            {
                GameInventory show = e.showcaseElement;
                if (FrontRoots.Count < 2) return (object)show != null;
                if (!ReferenceEquals(FrontRoots[1], show)) return true;
            }
            return false;
        }

        private static void AddRoot(GameInventory inv)
        {
            if ((object)inv == null) return;
            if (FrontRoots.Contains(inv)) return;
            FrontRoots.Add(inv);
        }

        // 前台成员 = 各前台根的整棵子树（含套在柜台上的箱子里的瓶子），与原版 GetAllItems 同一口径。
        // 0.1.13 只沿 parentInventory.parent 上溯，而 inventory.parent 是物品不是库存，链路一步就断，
        // 等于只认「直接摆在柜台库存里」的容器，所以箱子里的瓶子全被判成后台（0.1.13 实测前台 0）。
        private static void RebuildFrontSet()
        {
            FrontSet.Clear();
            for (int i = 0; i < FrontRoots.Count; i++)
            {
                GameInventory root = FrontRoots[i];
                if ((object)root == null) continue;
                List<GameItem> sub = GraphUtils.FindAllChildrenType<GameItem>(root);
                if (sub == null) continue;
                for (int j = 0; j < sub.Count; j++)
                {
                    if ((object)sub[j] != null) FrontSet.Add(sub[j]);
                }
            }
        }

        private static bool IsFront(GameItem item)
        {
            try
            {
                return (object)item != null && FrontSet.Contains(item);
            }
            catch { }
            return false;
        }

        // 0.1.23：不再自己调 EmporiumEntry.GetAllItems()。
        // 原版 Update 的每秒分支本来就会调一次，而 GetAllItems 内部是 10 次
        // GraphUtils.FindAllChildrenType 全树遍历（每次还要建 HashSet + Queue + List）。
        // 我们自己再调一次，等于把这 10 次遍历翻倍——PerfWatch 里 EmporiumEntry.Update
        // 65ms/秒、峰值 78.5ms 的主要来源就在这里。
        // 现在改成在 GetAllItems 返回时顺手接住那份 List（见 PAllItemsCache），直接用。
        private static void RebuildFrom(List<GameItem> all, float now)
        {
            ProbeRoots();
            RebuildFrontSet();
            Items.Clear();
            Front.Clear();
            Back.Clear();
            _frontCount = 0;
            _backCount = 0;
            try
            {
                if (all == null) return;
                for (int i = 0; i < all.Count; i++)
                {
                    GameItem it = all[i];
                    if ((object)it == null) continue;
                    if (it.onOneSecondItemFunc == null) continue;
                    if (!ReferenceEquals(it.onOneSecondItemFunc, _containerTick)) continue;
                    Items.Add(it);
                    if (IsFront(it)) { Front.Add(it); _frontCount++; }
                    else { Back.Add(it); _backCount++; }
                }
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("chem tick spread 收集失败: " + e.Message);
            }
            if (_frontCursor >= Front.Count) _frontCursor = 0;
            if (_backCursor >= Back.Count) _backCursor = 0;
        }

        // 拿这一秒要用的物品清单：优先用原生 Update 自己已经枚举好的那份，
        // 拿不到（比如原版这次没走到每秒分支）才自己再调一次 GetAllItems。
        private static List<GameItem> TakeAllItems(float now)
        {
            List<GameItem> all = _pendingAll;
            _pendingAll = null;
            if (all != null) return all;
            try
            {
                return EmporiumEntry.Instance.GetAllItems();
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("chem tick spread 收集失败: " + e.Message);
                return null;
            }
        }

        // 原生 GetAllItems 返回时顺手接住这份清单，下一次重建直接拿来用。
        // 只收「原生 Update 每秒分支里」那一次（_inNativeTick 期间），别的时候不持引用：
        // 其它子系统也会调 GetAllItems，那些清单跟我们的重建节奏无关，收了只是白占内存。
        internal static void CaptureAllItems(List<GameItem> all)
        {
            if (!_inNativeTick) return;
            if ((object)all == null) return;
            if (_pendingAll != null) return;
            _pendingAll = all;
        }

        // 每帧推进：前台按「一帧该补多少才能 1 秒走完一轮」的速率推进，
        // 剩下的预算给后台到期容器。两部分合计不超过 chem_per_frame。
        internal static void Pump()
        {
            if (!On) return;
            if (!EnsureContainerTick()) return;
            float now = Time.unscaledTime;
            float dt = Time.unscaledDeltaTime;
            if (dt <= 0f) dt = 0.016f;
            if (now >= _nextRebuild)
            {
                _nextRebuild = now + 1f;
                RebuildFrom(TakeAllItems(now), now);
                for (int i = 0; i < Items.Count; i++)
                {
                    if (!Due.ContainsKey(Items[i])) Due[Items[i]] = now;
                }
            }
            int n = Items.Count;
            if (n == 0) return;

            float backGap = Config.ChemBackSeconds;
            if (backGap < 1f) backGap = 1f;
            int budget = Config.ChemPerFrame;
            if (budget < 1) budget = 1;

            int done = 0;

            // 前台：每帧补 ceil(前台数量 × dt) 个，保证 1 秒内全部过一遍。
            int fn = Front.Count;
            if (fn > 0)
            {
                int need = (int)Math.Ceiling(fn * dt);
                if (need < 1) need = 1;
                if (need > budget) need = budget;
                for (int i = 0; i < need; i++)
                {
                    if (_frontCursor >= fn) _frontCursor = 0;
                    GameItem it = Front[_frontCursor++];
                    if ((object)it == null) continue;
                    Run(it);
                    Due[it] = now + 1f;
                    done++;
                }
            }

            // 后台：在剩余预算里按轮转顺序把到期的算掉。
            int bn = Back.Count;
            if (bn > 0 && done < budget)
            {
                int scanned = 0;
                while (scanned < bn && done < budget)
                {
                    if (_backCursor >= bn) _backCursor = 0;
                    GameItem it = Back[_backCursor];
                    _backCursor++;
                    scanned++;
                    if ((object)it == null) continue;
                    float due;
                    if (!Due.TryGetValue(it, out due)) { Due[it] = now; continue; }
                    if (due > now) continue;
                    Run(it);
                    Due[it] = now + backGap;
                    done++;
                }
            }

            if (now >= _nextLog)
            {
                _nextLog = now + 30f;
                _overdue = 0;
                for (int i = 0; i < n; i++)
                {
                    GameItem it = Items[i];
                    if ((object)it == null) continue;
                    float due;
                    if (Due.TryGetValue(it, out due) && due <= now - 2f) _overdue++;
                }
                PerfDoctorMod.Log("chem tick spread: 前台 " + _frontCount + " / 后台 " + _backCount +
                    " | 后台每 " + backGap.ToString("0.0") + "s、每帧上限 " + budget +
                    " | 已跑 " + _runs + " 次、超期 " + _overdue + " 个 | " + _rootInfo);
            }
        }

        private static void Run(GameItem item)
        {
            try
            {
                item.onOneSecondItemFunc(item, item.parentInventory, null);
                _runs++;
            }
            catch { }
        }

        internal static string Stat()
        {
            return "chem 前台 " + _frontCount + "/后台 " + _backCount + " 后台 " +
                Config.ChemBackSeconds.ToString("0.0") + "s 每帧 " + Config.ChemPerFrame +
                " 已跑 " + _runs + " 超期 " + _overdue;
        }

        internal static void Reset()
        {
            Items.Clear();
            Front.Clear();
            Back.Clear();
            FrontSet.Clear();
            Due.Clear();
            FrontRoots.Clear();
            _frontCursor = 0;
            _backCursor = 0;
            _runs = 0L;
            _frontCount = 0;
            _backCount = 0;
            _overdue = 0;
            _nextRebuild = 0f;
            _nextLog = 30f;
            _rootsProbed = false;
            _probedShowcase = false;
            _rootInfo = "?";
            _instanceRef = null;
            _inNativeTick = false;
        }
    }

    // 原生 Update 的每秒分支会裸调两个化学方法；进入 Update 前立旗、离开即落旗，
    // 只有这段时间里的调用被短路（夜间结算 RunNightlyChemicalSimulation 不受影响）。
    [HarmonyPatch(typeof(EmporiumEntry), "Update")]
    internal static class PChemSpreadGate
    {
        static void Prefix()
        {
            if (!ChemTickSpread.On) return;
            ChemTickSpread.EnterNativeTick();
        }

        static void Postfix()
        {
            ChemTickSpread.LeaveNativeTick();
            try
            {
                ChemTickSpread.Pump();
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("chem tick spread 推进失败: " + e.Message);
            }
        }
    }

    // GameItem 不是 MonoBehaviour（没有 GetInstanceID），也未必重写 Equals/GetHashCode，
    // 所以显式用引用相等做键，避免把两件同款物品算成同一个。
    internal sealed class ReferenceComparer : IEqualityComparer<GameItem>
    {
        internal static readonly ReferenceComparer Instance = new ReferenceComparer();

        public bool Equals(GameItem a, GameItem b) { return ReferenceEquals(a, b); }

        public int GetHashCode(GameItem o) { return System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o); }
    }

    // 0.1.23：原生 Update 的每秒分支本来就会调一次 GetAllItems()（内部 10 次全树遍历）。
    // 这里把它的返回清单接住，交给 ChemTickSpread 下一次重建直接用，省掉我们自己那 10 次。
    // 只在「即将重建」的窗口里收，其余时候直接放行，不额外持有引用。
    [HarmonyPatch(typeof(EmporiumEntry), "GetAllItems", new Type[] { })]
    internal static class PAllItemsCache
    {
        static void Postfix(ref List<GameItem> __result)
        {
            ChemTickSpread.CaptureAllItems(__result);
        }
    }

    [HarmonyPatch(typeof(ChemicalHelper), "HandleAmbientTempDrop", new Type[] { typeof(GameItem) })]
    internal static class PChemSpreadSkipAmbient
    {
        static bool Prefix() { return ChemTickSpread.AllowNativeCall(); }
    }

    [HarmonyPatch(typeof(ChemicalHelper), "HandleTemperatureReaction", new Type[] { typeof(GameItem) })]
    internal static class PChemSpreadSkipReact
    {
        static bool Prefix() { return ChemTickSpread.AllowNativeCall(); }
    }
}