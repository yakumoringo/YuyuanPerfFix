using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace PerfDoctor
{
    /// <summary>
    /// 0.1.84：营业按钮锁死修复（修游戏 bug，不是性能功能，故不设配置开关）。
    ///
    /// 症状：玩家点卷帘门的「开始营业」按钮毫无反应，日志连续刷
    ///   NullReferenceException: Object reference not set to an instance of an object
    ///     at (wrapper dynamic-method) ...SoldItem.HandleSoldItem_Patch5()
    ///     at (wrapper dynamic-method) ...PlayerStore.OnShutterOpened_Patch10(PlayerStore)
    ///     at (wrapper dynamic-method) ...StoreShutterButton.OpenShutter_Patch1(StoreShutterButton)
    ///
    /// 原版 PlayerStore.OnShutterOpened（Assembly-CSharp.decompiled.cs:98756）:
    ///   :98763  SoldItem.HandleSoldItem();            &lt;- 在这里抛异常
    ///   :98764  callNextWhenPossible = false;
    ///   :98765  Instance.lockShutterButtonFlag = 0;   &lt;- 按钮解锁，异常后永远不执行
    ///   :98766  storeClientManager.GenerateClient();
    /// 只要 HandleSoldItem 抛异常，按钮就永久锁死。
    ///
    /// 原版 SoldItem.HandleSoldItem（:141526）的两处 NRE 来源：
    ///   :141528  foreach (SoldItem item in PlayerStore.Instance.soldItemsTracker)
    ///   :141530      GameItem gameItem = item.GetGameItem();   &lt;- item 为 null 直接崩，
    ///                                                              :141531 只判 gameItem 不判 item
    ///   :141572  for (... EmporiumEntry.Instance.soldElement.childItems.Count ...)
    ///            &lt;- EmporiumEntry.Instance 或 soldElement 为 null 时崩
    ///
    /// 本类做两件事：
    ///   1. Prefix：把 soldItemsTracker 里的 null 条目剔掉（原版没有这项防御），
    ///      顺带打一行收拾了多少条。
    ///   2. Finalizer：吞掉 HandleSoldItem 抛出的异常，保证 OnShutterOpened 后面几行
    ///      继续跑，lockShutterButtonFlag 能被清零，按钮恢复可用。
    ///      代价只有这一次的售出化学反馈丢了，比开不了店好得多。
    ///
    /// 与 PerfDoctor/ShapeBatch.cs 的关系：ShapeBatch 在同一个方法上也有 anchor 与
    /// Finalizer（:240 EndAnchor），但它 `if (__state &lt;= 0) return __exception;`、整体 try/catch，
    /// 既不吞异常也不替换异常；本类的 Finalizer 返回 null 后它收到 null 原样返回，互不冲突。
    /// </summary>
    internal static class SoldGuard
    {
        internal static bool Installed;
        internal static bool Absent;

        /// <summary>最后一类异常的文本，用来避免刷屏。</summary>
        static string _lastError;

        internal static void Install(Harmony h)
        {
            try
            {
                MethodInfo target = AccessTools.Method(typeof(SoldItem), "HandleSoldItem", Type.EmptyTypes);
                if ((object)target == null)
                {
                    Absent = true;
                    PerfDoctorMod.Log("sold guard: SoldItem.HandleSoldItem not found, skipped");
                    return;
                }
                MethodInfo pre = AccessTools.Method(typeof(SoldGuard), "Prefix", Type.EmptyTypes);
                MethodInfo fin = AccessTools.Method(typeof(SoldGuard), "Finalizer", new Type[] { typeof(Exception) });
                if ((object)pre == null || (object)fin == null)
                {
                    Absent = true;
                    PerfDoctorMod.Log("sold guard: Prefix/Finalizer not found, skipped");
                    return;
                }
                h.Patch(target,
                    prefix: new HarmonyMethod(pre),
                    finalizer: new HarmonyMethod(fin));
                Installed = true;
                PerfDoctorMod.Log("sold guard: patched SoldItem.HandleSoldItem -> null sweep + swallow exception (fixes shutter button lock)");
            }
            catch (Exception e)
            {
                Absent = true;
                PerfDoctorMod.Log("sold guard error: " + e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>开店前把 soldItemsTracker 里的 null 条目剔掉；其余一律放行给原版。</summary>
        static bool Prefix()
        {
            // P1-4：卖出结算会改动全店物品，先作废同帧的全店清单快照，
            // 避免本次结算之后同一帧里再取清单时拿到结算前的旧数据。
            // Invalidate 只清三个字段、不抛异常；真有意外由下面外层 catch 记录。
            ShopCache.Invalidate();
            try
            {
                PlayerStore store = PlayerStore.Instance;
                if ((object)store == null) return true;
                List<SoldItem> tracker = store.soldItemsTracker;
                if (tracker == null) return true;
                int removed = tracker.RemoveAll(IsNullSoldItem);
                if (removed > 0)
                {
                    PerfDoctorMod.Log("sold guard: removed " + removed + " null entries from soldItemsTracker (left " + tracker.Count + ")");
                }
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("sold guard prefix error: " + e.GetType().Name + ": " + e.Message);
            }
            return true;
        }

        static bool IsNullSoldItem(SoldItem s)
        {
            return (object)s == null;
        }

        /// <summary>把异常吃掉，让 OnShutterOpened 继续执行到 lockShutterButtonFlag = 0。</summary>
        static Exception Finalizer(Exception __exception)
        {
            if (__exception == null) return null;
            try
            {
                string msg = __exception.GetType().Name + ": " + __exception.Message;
                if (!string.Equals(msg, _lastError, StringComparison.Ordinal))
                {
                    _lastError = msg;
                    PerfDoctorMod.Log("sold guard: swallowed " + msg
                        + " from SoldItem.HandleSoldItem (tracker=" + TrackerCount()
                        + "); shutter button will still unlock");
                }
            }
            catch (Exception)
            {
                // Finalizer 里绝不能再抛。
            }
            return null;
        }

        static int TrackerCount()
        {
            try
            {
                PlayerStore store = PlayerStore.Instance;
                if ((object)store == null) return -1;
                List<SoldItem> tracker = store.soldItemsTracker;
                if (tracker == null) return -2;
                return tracker.Count;
            }
            catch (Exception)
            {
                return -3;
            }
        }
    }
}
