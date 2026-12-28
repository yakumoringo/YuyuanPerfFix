using System;
using System.Reflection;
using HarmonyLib;

namespace PerfDoctor
{
    /// <summary>
    /// 0.1.84：水容器初始化失败修复（修游戏流程 bug，不是性能功能，故不设配置开关）。
    ///
    /// 症状：排水口无法销毁水容器里多余的液体；日志里反复出现
    ///   NullReferenceException
    ///     at (wrapper dynamic-method) ...WaterFeatureHelper.InitWaterFeature_Patch1()
    ///     at (wrapper dynamic-method) ...WaterHelper.InitLiquidContainerItem_Patch6(...)
    ///     at MoreGirls.MilkGirl.CreateBottle()
    ///   （同类调用者还有 TankNativeBar.BarItems / MachineRAS.CreateWater /
    ///     WaterTankHelper.Create / FoodItemDirectory.Large*，整份日志共 21 次）
    ///
    /// 原版 WaterFeatureHelper.InitWaterFeature（Assembly-CSharp.decompiled.cs:68282）倒数第二段：
    ///   :68299  if (ItemMouseDragHandler.current.GetCurrentItem() != gameItem &amp;&amp; (ItemMultiSelectHandler.current == null || ...))
    ///   :68301      SpriteHelper.UpdateWaterContainerSprite(gameItem);
    /// 这一行**没有 null 判断**，而 ItemMouseDragHandler.current 只在
    /// ItemMouseDragHandler.Awake()（:216263 内部 current = this;）里赋值，从不清空。
    /// 于是任何在 ItemMouseDragHandler 的 Awake 之前创建水容器的路径
    /// （模组在初始化阶段造瓶子、造水箱）都会在这里抛 NRE，
    /// 于是 InitWaterFeature 后半段的 unitValue / 精灵刷新整段不执行，
    /// 容器带着半套 waterFeature 活下来 —— 排水口读它的液体数据时判定不出来，
    /// 表现就是「倒不掉多余液体」。
    ///
    /// 本类只做一件事：进 InitWaterFeature 之前如果 current 还是 null，
    /// 就用 FindObjectOfType 把它补上（找到才补，找不到不动），让原版按正常路径跑完。
    /// 只在 current 为 null 的极少数调用上付一次查找成本，正常情况下一次都不查。
    ///
    /// 0.13.6：补第二条成因。模组在 Directory&lt;T&gt;.Create 的构造器里造水容器时
    /// （GameItem）：Directory.Create 是「先跑构造器、返回后才写 identifier」——
    /// 构造器里 InitLiquidContainerItem → InitWaterFeature → UpdateWaterContainerSprite
    /// 时 identifier 还是 null，而 UpdateWaterContainerSprite 从 :65048 起全是
    /// `gameItem.identifier.Equals(...)`，于是每次构造都抛一次空引用
    /// （Player.log 24440 / 24597，Fishkeeper.AquaItems.WaterCell）。
    /// 修法：只在 identifier 为 null 的窗口内临时置空串（空串不匹配任何分支，
    /// :65110 就提前 return，走不到 :65124 的 spritePath.Equals），
    /// 调用结束由 Postfix 用 __state 严格还原 null，真正的 id 由 Directory.Create :8147 随后写入。
    ///
    /// 补丁：再加一道 Finalizer。原版 InitWaterFeature :87667 在 ItemMouseDragHandler.current
    /// 为 null 时抛 NRE；场景里没有 handler 时 Prefix 的 FindObjectOfType 补不上 current。
    /// Finalizer 只吞「current 按 Unity 判空为 null 且栈顶帧在 InitWaterFeature」的 NRE，
    /// 其余异常原样放行；此时 :87652-87666 已执行完（waterFeature/unitValue/UpdateContainerGoodType
    /// 都已生效），仅跳过 :87669 的 UpdateWaterContainerSprite，真实 GameItem 不会变空壳。
    /// </summary>
    internal static class WaterInitGuard
    {
        internal static bool Installed;
        internal static bool Absent;

        /// <summary>读到的游戏版本（测试版 1.0.0.16；稳定版无 ModGameVersion 类型，为 unknown）。</summary>
        internal static string GameVersion = "unknown";

        /// <summary>实际采用的形参绑定方式。</summary>
        internal static string BindMode = "unknown";

        static bool _loggedNullId;
        static bool _loggedNoHandler;
        static bool _loggedSwallowed;

        // 0.13.7：两版目标方法的形参名不同（旧稳定版反编译写作 item，实际 dll 与测试版都是 gameItem），
        // 按名字绑定会被上游改名静默击穿（Player.log:23687 Parameter "item" not found）。
        // 改为 Harmony 的位置参数 __0/__1：命中 args 索引表，永不按名字查。
        // 版本号只用于日志与分支说明；读不到也不影响绑定（位置绑定与名字无关）。
        /// <summary>0.13.7 起也被 DeadListAllocationFix 复用，判断两版差异。</summary>
        internal static string ReadGameVersion()
        {
            try
            {
                // 直接读玩家包自带的版本串：稳定版 0.46D、测试版 1.0.0.16。
                // 出处：稳定版 Assembly-CSharp.decompiled.cs:234892 `"[ModLoader] audit: game " + Application.version`
                //      测试版同段（:239207）直接写死 "1.0.0.16"，值来自 globalgamemanagers 的 bundle 版本。
                // 不用反射查类型名：那会在扫描器里被记为 reflection-external。
                string v = UnityEngine.Application.version;
                return string.IsNullOrEmpty(v) ? "unknown" : v;
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("water init guard: 版本号读取失败（按形参位置绑定继续）" + e.GetType().Name + ": " + e.Message);
                return "unknown";
            }
        }

        internal static void Install(Harmony h)
        {
            try
            {
                GameVersion = ReadGameVersion();
                MethodInfo target = AccessTools.Method(
                    typeof(WaterFeatureHelper),
                    "InitWaterFeature",
                    new Type[] { typeof(GameItem), typeof(bool) });
                if ((object)target == null)
                {
                    Absent = true;
                    PerfDoctorMod.Log("water init guard: WaterFeatureHelper.InitWaterFeature(GameItem,bool) not found, skipped");
                    return;
                }
                MethodInfo pre = AccessTools.Method(typeof(WaterInitGuard), nameof(Prefix));
                MethodInfo post = AccessTools.Method(typeof(WaterInitGuard), nameof(Postfix));
                // 补丁方法按名查找（H7）：Finalizer 实际签名为 (Exception, GameItem, bool)，
                // 只筛 typeof(Exception) 会查不到，导致 Prefix/Postfix/Finalizer 整组跳过。
                MethodInfo fin = AccessTools.Method(typeof(WaterInitGuard), nameof(Finalizer));
                if ((object)pre == null || (object)post == null || (object)fin == null)
                {
                    Absent = true;
                    PerfDoctorMod.Log("water init guard: Prefix/Postfix/Finalizer not found, skipped");
                    return;
                }
                h.Patch(target,
                    prefix: new HarmonyMethod(pre),
                    postfix: new HarmonyMethod(post),
                    finalizer: new HarmonyMethod(fin));
                Installed = true;
                BindMode = "position(__0)";
                PerfDoctorMod.Log("water init guard: patched WaterFeatureHelper.InitWaterFeature -> refill ItemMouseDragHandler.current when null + guard its NRE");
                PerfDoctorMod.Log("water init guard: game=" + GameVersion + ", bind=" + BindMode
                    + (GameVersion == "unknown" ? "（版本号读不到，按形参位置绑定，不依赖名字）" : ""));
            }
            catch (Exception e)
            {
                Absent = true;
                PerfDoctorMod.Log("water init guard error: " + e.GetType().Name + ": " + e.Message);
            }
        }

        static void Prefix(GameItem __0, ref bool __state)
        {
            try
            {
                GameItem item = __0;
                if ((object)item != null && item.identifier == null)
                {
                    item.identifier = string.Empty; // 仅存活于本次 InitWaterFeature
                    __state = true;
                    if (!_loggedNullId)
                    {
                        _loggedNullId = true;
                        PerfDoctorMod.Log("water init guard: identifier 为空，已临时占位（调用结束还原）");
                    }
                }
                // Unity 判空语义：current 为 null 或已销毁都视为不可用。
                if (ItemMouseDragHandler.current != null) return;
                ItemMouseDragHandler found = UnityEngine.Object.FindObjectOfType<ItemMouseDragHandler>();
                if ((object)found == null)
                {
                    if (!_loggedNoHandler)
                    {
                        _loggedNoHandler = true;
                        PerfDoctorMod.Log("water init guard: ItemMouseDragHandler.current 为空且场景中没有可用 handler，改由 Finalizer 兜底");
                    }
                    return;
                }
                ItemMouseDragHandler.current = found;
                PerfDoctorMod.Log("water init guard: ItemMouseDragHandler.current was null during InitWaterFeature, refilled");
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("water init guard prefix error: " + e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>
        /// 只拦 :87667 这一处 NRE：异常是 NullReferenceException、current 按 Unity 判空为 null，
        /// 且栈顶帧就是 WaterFeatureHelper.InitWaterFeature（含 Harmony 动态包装名）。
        /// 返回 null 吞掉，其余返回原异常放行。绝不能在 Finalizer 里再抛。
        /// </summary>
        static Exception Finalizer(Exception __exception, GameItem __0, bool __state)
        {
            if (__exception == null) return null;
            try
            {
                if (!IsMissingDragHandlerNre(__exception)) return __exception;
                // 原方法因异常跳过了 Postfix，这里补做 identifier 还原，避免空串外泄。
                if (__state && (object)__0 != null) __0.identifier = null;
                if (!_loggedSwallowed)
                {
                    _loggedSwallowed = true;
                    PerfDoctorMod.Log("water init guard: swallowed NullReferenceException from InitWaterFeature (ItemMouseDragHandler.current is null; sprite refresh skipped, item keeps water feature)");
                }
                return null;
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("water init guard finalizer error: " + e.GetType().Name + ": " + e.Message);
                return __exception;
            }
        }

        static bool IsMissingDragHandlerNre(Exception ex)
        {
            if (!(ex is NullReferenceException)) return false;
            // Unity 判空：null 与已销毁都算缺失。
            if (ItemMouseDragHandler.current != null) return false;
            string trace = ex.StackTrace;
            if (string.IsNullOrEmpty(trace)) return false;
            int end = trace.IndexOf('\n');
            string top = end < 0 ? trace : trace.Substring(0, end);
            return top.IndexOf("WaterFeatureHelper.InitWaterFeature", StringComparison.Ordinal) >= 0
                || top.IndexOf("InitWaterFeature_Patch", StringComparison.Ordinal) >= 0;
        }

        // 还原 identifier 为 null；真正的 id 由调用方 Directory<T>.Create 随后写入。
        static void Postfix(GameItem __0, bool __state)
        {
            if (!__state) return;
            try
            {
                __0.identifier = null;
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("water init guard postfix error: " + e.GetType().Name + ": " + e.Message);
            }
        }
    }
}
