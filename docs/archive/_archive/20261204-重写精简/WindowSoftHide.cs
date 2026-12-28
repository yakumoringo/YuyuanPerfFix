using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    // 窗口软关闭：大容器关窗不再整棵 SetActive(false)，改为 CanvasGroup 透明 + 断交互。
    //
    // 移植来源：创意工坊 DragPerfFix v1.31.14（DragPerfFix/SoftHide.cs 主实现；
    // ForeignWindows.IsWaterTower 提供水塔判据）。同靶另一家 performance_fixes v1.3.1
    // （FastHide.cs）只用于对回避坑：FastHide 的 Show Prefix 里有 if (__instance.isLocked) return;，
    // 即锁定的窗口 Show 不该被还原——本实现把还原放在 Show Prefix 内（先还原、再交原版），语义一致。
    // 为什么要它：大窗口（节点数 >= 400）每次关闭都 SetActive(false)、下次打开再整棵启用并重排，
    // 「停帧」里这一段很贵；软关闭只改 CanvasGroup 的三个字段、不碰 activeSelf，
    // 下次打开省掉整棵 UI 的重新启用（图元重建 / 布局 / Canvas 重算）。
    //
    // 挂点（出处：反编译/decomp/asm/Assembly-CSharp.decompiled.cs，class PixelWindow :212249）：
    //   PixelWindow.Hide()                      :212917  Prefix 接管，返回 false
    //   PixelWindow.Show()                      :212841  Prefix 还原后交回原版
    //   PixelWindow.Show(Vector2,bool)          :212866  Prefix（内部转调三参重载，重复进入无副作用）
    //   PixelWindow.Show(Vector2,Vector2,bool)  :212872  Prefix
    //   PixelWindow.IsVisible()                 :212969  Postfix 软关闭的窗口对外报 false
    //   PixelWindow.Destroy()                   :212929  Prefix 清表（原版 Destroy 内部会再调 Hide）
    // 原版 Hide :212917-212927 会逐个 parentItem 调 RememberContentWindowPositionIfMine，再
    // UIFamilyLayer.ReleaseWindow :219849、WindowsHandler.TryRemoveWindow :224228；
    // 我们照抄这三步，保证窗口账本与原生一致。TryRemoveWindow 的条件是
    // current.visibleWindows.Contains(window) && !window.IsVisible()，
    // 所以必须先把窗口写进软关闭表（让 IsVisible Postfix 返 false），再调它。
    //
    // 边界（为什么不是全接管）：
    //   1. 节点数 < 400 的窗口走原版：小窗口开关便宜，接管只增加风险。
    //   2. 水塔窗口不接管：见 IsWaterTower。
    //   3. 任一钩子抛异常即整项停用（打一条 warning），之后恒走原版；已软关闭的窗口在 Show 时照常还原。
    //   4. 与 DragPerfFix / performance_fixes 同靶：检测到任一家在装就整项让位，避免双重补丁叠加。
    //   5. 不动 UIFamilyLayer.Adopt / KeepAdopted，不做源模组那条 45 秒 GC。
    internal static class WindowSoftHide
    {
        // 节点数门槛：低于它的窗口不接管（沿用源实现同值）。
        const int MinNodes = 400;
        // 计数播报周期（秒）。
        const float ReportSeconds = 30f;

        internal static bool Installed;
        internal static bool Absent;

        static bool _patched;
        static bool _failed;
        static int _hiddenTotal;
        static int _restoredTotal;
        static int _skippedTotal;
        static float _nextReport = -1f;
        // Destroy Prefix 期间放行原版 Hide 用（原版 Destroy 内部会再调 Hide，不能在那里再软关闭一次）。
        static PixelWindow _destroying;

        readonly struct Entry
        {
            internal readonly PixelWindow Window;
            internal readonly CanvasGroup Group;
            internal readonly float Alpha;
            internal readonly bool Interactable;
            internal readonly bool BlocksRaycasts;

            internal Entry(PixelWindow window, CanvasGroup group, float alpha, bool interactable, bool blocksRaycasts)
            {
                Window = window;
                Group = group;
                Alpha = alpha;
                Interactable = interactable;
                BlocksRaycasts = blocksRaycasts;
            }
        }

        // 键是 gameObject.GetInstanceID()，值是软关闭时的原值快照。
        static readonly Dictionary<int, Entry> Hidden = new Dictionary<int, Entry>();

        static bool On
        {
            get { return Config.WindowSoftHideOn; }
        }
        internal static void Install(Harmony h)
        {
            if (!On) return;
            Acquire(h);
        }

        static void Acquire(Harmony h)
        {
            if (Installed) return;
            if (h == null) return;
            try
            {
                // 让位：同靶第三方实现优先（它们改写 PixelWindow 的同一组方法）。
                if (AccessTools.TypeByName("DragPerfFix.ModEntry") != null)
                {
                    Absent = true;
                    PerfDoctorMod.Log("window soft hide: drag_perf_fix 已装，跳过");
                    return;
                }
                if (AccessTools.TypeByName("PerformanceFixes.PerformanceMod") != null)
                {
                    Absent = true;
                    PerfDoctorMod.Log("window soft hide: performance_fixes 已装，跳过");
                    return;
                }
                if (_patched)
                {
                    Installed = true;
                    return;
                }

                MethodInfo hide = AccessTools.Method(typeof(PixelWindow), "Hide", Type.EmptyTypes);
                MethodInfo show0 = AccessTools.Method(typeof(PixelWindow), "Show", Type.EmptyTypes);
                MethodInfo showPos = AccessTools.Method(typeof(PixelWindow), "Show",
                    new Type[] { typeof(Vector2), typeof(bool) });
                MethodInfo showPosWorld = AccessTools.Method(typeof(PixelWindow), "Show",
                    new Type[] { typeof(Vector2), typeof(Vector2), typeof(bool) });
                MethodInfo isVisible = AccessTools.Method(typeof(PixelWindow), "IsVisible", Type.EmptyTypes);
                MethodInfo destroy = AccessTools.Method(typeof(PixelWindow), "Destroy", Type.EmptyTypes);
                MethodInfo hidePrefix = Hook("HidePrefix",
                    new Type[] { typeof(PixelWindow), typeof(PixelWindow).MakeByRefType() });
                MethodInfo showPrefix = Hook("ShowPrefix", new Type[] { typeof(PixelWindow) });
                MethodInfo isVisiblePostfix = Hook("IsVisiblePostfix",
                    new Type[] { typeof(PixelWindow), typeof(bool).MakeByRefType() });
                MethodInfo destroyPrefix = Hook("DestroyPrefix", new Type[] { typeof(PixelWindow) });

                if (hide == null || show0 == null || showPos == null || showPosWorld == null ||
                    isVisible == null || destroy == null || hidePrefix == null || showPrefix == null ||
                    isVisiblePostfix == null || destroyPrefix == null)
                {
                    Absent = true;
                    PerfDoctorMod.Log("window soft hide: 目标缺席，跳过安装");
                    return;
                }

                int ok = 0;
                ok += Patch(h, hide, hidePrefix, null);
                ok += Patch(h, show0, showPrefix, null);
                ok += Patch(h, showPos, showPrefix, null);
                ok += Patch(h, showPosWorld, showPrefix, null);
                ok += Patch(h, isVisible, null, isVisiblePostfix);
                ok += Patch(h, destroy, destroyPrefix, null);
                if (ok == 0)
                {
                    Absent = true;
                    PerfDoctorMod.Log("window soft hide: 无任何挂点成功，跳过");
                    return;
                }
                _patched = true;
                Installed = true;
                PerfDoctorMod.Log("window soft hide: patched " + ok + "/6");
            }
            catch (Exception e)
            {
                Absent = true;
                PerfDoctorMod.Log("window soft hide: install error: " + e.Message);
            }
        }

        static MethodInfo Hook(string name, Type[] parameters)
        {
            try
            {
                return AccessTools.Method(typeof(WindowSoftHide), name, parameters);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("window soft hide: hook lookup error: " + name + ": " + e.Message);
                return null;
            }
        }

        static int Patch(Harmony h, MethodInfo target, MethodInfo prefix, MethodInfo postfix)
        {
            if (target == null) return 0;
            if (prefix == null && postfix == null) return 0;
            try
            {
                h.Patch(target,
                    prefix: prefix == null ? null : new HarmonyMethod(prefix),
                    postfix: postfix == null ? null : new HarmonyMethod(postfix));
                return 1;
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("window soft hide: patch failed: " + target.Name + ": " + e.Message);
                return 0;
            }
        }
        // 热路径：每次关窗都进这里。只有 >= 400 节点的窗口才接管。
        static bool HidePrefix(PixelWindow __instance, ref PixelWindow __result)
        {
            // 原生 Hide() 返回 this（反编译 :212917-212927）；跳过原版时必须补上返回值，
            // 否则调用方若链式使用会拿到 null。返回 true 时 Harmony 会用原版结果覆盖，无副作用。
            __result = __instance;
            if (!On) return true;
            if (_failed) return true;
            try
            {
                Report();
                if (__instance == null) return true;
                TreeNodeRender handler = __instance.handler;
                if (handler == null) return true;
                GameObject go = handler.gameObject;
                if (go == null) return true;
                int id = go.GetInstanceID();

                if (ReferenceEquals(_destroying, __instance))
                {
                    // Destroy 正在走（原版 Destroy :212929 内部会调 Hide）：放行原版，标记用完即弃。
                    _destroying = null;
                    Forget(id);
                    return true;
                }
                if (IsWaterTower(__instance))
                {
                    RestoreEntry(id);
                    _skippedTotal++;
                    return true;
                }

                Entry existing;
                if (Hidden.TryGetValue(id, out existing))
                {
                    if (existing.Group != null) return false;
                    // CanvasGroup 已销毁但条目还在（实例 id 被复用）：当新窗口处理。
                    Hidden.Remove(id);
                }
                if (!go.activeSelf) return true;
                if (CountNodes(go.transform) < MinNodes)
                {
                    _skippedTotal++;
                    return true;
                }

                CanvasGroup group = go.GetComponent<CanvasGroup>();
                float alpha = 1f;
                bool interactable = true;
                bool blocksRaycasts = true;
                if (group == null)
                {
                    group = go.AddComponent<CanvasGroup>();
                }
                else
                {
                    alpha = group.alpha;
                    interactable = group.interactable;
                    blocksRaycasts = group.blocksRaycasts;
                }

                // 先记表、再改值：中途抛异常时 Show/Destroy 仍能把窗口救回来。
                Entry entry = new Entry(__instance, group, alpha, interactable, blocksRaycasts);
                Hidden[id] = entry;
                RememberParentPositions(__instance);
                group.alpha = 0f;
                group.interactable = false;
                group.blocksRaycasts = false;
                _hiddenTotal++;
                try
                {
                    UIFamilyLayer.ReleaseWindow(__instance);
                    WindowsHandler.TryRemoveWindow(__instance);
                }
                catch (Exception e)
                {
                    PerfDoctorMod.Log("window soft hide: release failed: " + e.Message);
                }
                Prune();
                return false;
            }
            catch (Exception e)
            {
                Fail("hide", e);
                return true;
            }
        }

        static bool ShowPrefix(PixelWindow __instance)
        {
            if (!On)
            {
                // 开关关掉后仍可能有残留的透明窗口（Reset 未接线时）；先还原，否则该窗口永远看不见。
                if (Hidden.Count > 0) RestoreFor(__instance);
                return true;
            }
            try
            {
                RestoreFor(__instance);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("window soft hide: show restore failed: " + e.Message);
            }
            return true;
        }

        static void IsVisiblePostfix(PixelWindow __instance, ref bool __result)
        {
            if (!On) return;
            try
            {
                Report();
                if (!__result || Hidden.Count == 0 || __instance == null) return;
                TreeNodeRender handler = __instance.handler;
                if (handler == null) return;
                GameObject go = handler.gameObject;
                if (go == null) return;
                if (Hidden.ContainsKey(go.GetInstanceID())) __result = false;
            }
            catch (Exception e)
            {
                Fail("isvisible", e);
            }
        }

        static bool DestroyPrefix(PixelWindow __instance)
        {
            if (!On) return true;
            try
            {
                Report();
                _destroying = __instance;
                Forget(__instance);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("window soft hide: destroy cleanup failed: " + e.Message);
            }
            return true;
        }

        static void RestoreFor(PixelWindow window)
        {
            if (window == null) return;
            TreeNodeRender handler = window.handler;
            if (handler == null) return;
            GameObject go = handler.gameObject;
            if (go == null) return;
            RestoreEntry(go.GetInstanceID());
        }

        static bool RestoreEntry(int id)
        {
            Entry entry;
            if (!Hidden.TryGetValue(id, out entry)) return false;
            Hidden.Remove(id);
            Apply(entry);
            _restoredTotal++;
            return true;
        }

        static void Apply(Entry entry)
        {
            CanvasGroup group = entry.Group;
            if (group == null) return;
            group.alpha = entry.Alpha;
            group.interactable = entry.Interactable;
            group.blocksRaycasts = entry.BlocksRaycasts;
        }

        static void Forget(PixelWindow window)
        {
            if (window == null) return;
            TreeNodeRender handler = window.handler;
            if (handler == null) return;
            GameObject go = handler.gameObject;
            if (go == null) return;
            Hidden.Remove(go.GetInstanceID());
        }

        static void Forget(int id)
        {
            Hidden.Remove(id);
        }
        // 清掉已销毁窗口的残留条目（原版 Destroy 之后可能留下 Group 已假的条目）。
        static void Prune()
        {
            if (Hidden.Count == 0) return;
            List<int> dead = null;
            foreach (KeyValuePair<int, Entry> pair in Hidden)
            {
                Entry entry = pair.Value;
                if (entry.Group == null || entry.Window == null || entry.Window.handler == null)
                {
                    if (dead == null) dead = new List<int>();
                    dead.Add(pair.Key);
                }
            }
            if (dead == null) return;
            for (int i = 0; i < dead.Count; i++) Hidden.Remove(dead[i]);
        }

        static void RememberParentPositions(PixelWindow window)
        {
            try
            {
                List<GameItem> items = window.parentItems;
                if (items == null) return;
                for (int i = 0; i < items.Count; i++)
                {
                    GameItem item = items[i];
                    if (item != null) item.RememberContentWindowPositionIfMine(window);
                }
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("window soft hide: remember position failed: " + e.Message);
            }
        }

        // 水塔窗口不接管。
        // 源判据（DragPerfFix/ForeignWindows.cs:15-44）：窗口标题含「水塔」（Ordinal）或
        // 「Water Tower」（OrdinalIgnoreCase）。同语义在 WaterTower v1.0.3 里成立：
        // WaterTowerConfig.cs:193 WindowTitle => Loc.T("win.title", "水塔", "Water Tower")，
        // WaterTowerWindow.cs:177 用该标题构造 PixelWindow。
        // 替代判据（拿不到标题时也让开，更保守）：parentItems 里有 identifier 含 water_tower 的物品。
        static bool IsWaterTower(PixelWindow window)
        {
            try
            {
                if (window == null) return false;
                string title = window.titleString;
                if (!string.IsNullOrEmpty(title) &&
                    (title.IndexOf("水塔", StringComparison.Ordinal) >= 0 ||
                     title.IndexOf("Water Tower", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    return true;
                }
                List<GameItem> items = window.parentItems;
                if (items == null) return false;
                for (int i = 0; i < items.Count; i++)
                {
                    GameItem item = items[i];
                    if (item == null || string.IsNullOrEmpty(item.identifier)) continue;
                    if (item.identifier.IndexOf("water_tower", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                }
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("window soft hide: water tower check failed: " + e.Message);
            }
            return false;
        }

        // 递归数节点：UI 层级浅（一般 < 50），只在 Hide 时算一次。
        static int CountNodes(Transform root)
        {
            if (root == null) return 0;
            int count = 1;
            int childCount = root.childCount;
            for (int i = 0; i < childCount; i++) count += CountNodes(root.GetChild(i));
            return count;
        }

        static void Fail(string what, Exception e)
        {
            if (_failed) return;
            _failed = true;
            PerfDoctorMod.Log("window soft hide: " + what + " failed, 停用本项: " + e.Message);
        }

        static void Report()
        {
            float now = Time.unscaledTime;
            if (_nextReport < 0f)
            {
                // 首次只对表，避免启动阶段刷 0/0/0。
                _nextReport = now + ReportSeconds;
                return;
            }
            if (now < _nextReport) return;
            _nextReport = now + ReportSeconds;
            PerfDoctorMod.Log("window soft hide: hidden=" + _hiddenTotal + " restored=" + _restoredTotal +
                " skipped=" + _skippedTotal);
        }

        internal static string Stat()
        {
            return "hidden=" + _hiddenTotal + " restored=" + _restoredTotal + " skipped=" + _skippedTotal;
        }

        // 开关热切换 / 卸载时调用：把仍处软关闭的窗口交回原版停用语义。
        // 必须在 Config.WindowSoftHideOn 已经变成 false 之后调用（此时 HidePrefix 首行放行原版 Hide）。
        internal static void Reset()
        {
            RestoreHidden();
            _patched = false;
            _failed = false;
            Installed = false;
            Absent = false;
            _destroying = null;
            _hiddenTotal = 0;
            _restoredTotal = 0;
            _skippedTotal = 0;
            _nextReport = -1f;
            Hidden.Clear();
        }

        static void RestoreHidden()
        {
            if (Hidden.Count == 0) return;
            List<Entry> entries = new List<Entry>(Hidden.Values);
            Hidden.Clear();
            for (int i = 0; i < entries.Count; i++)
            {
                Entry entry = entries[i];
                try
                {
                    Apply(entry);
                    PixelWindow window = entry.Window;
                    if (window != null && window.handler != null && window.handler.gameObject.activeSelf)
                    {
                        // 交回原版停用语义：否则还原 alpha 后这扇「已关闭」的窗口会重新出现在画面上。
                        window.Hide();
                    }
                }
                catch (Exception e)
                {
                    PerfDoctorMod.Log("window soft hide: restore all failed: " + e.Message);
                }
            }
        }
    }
}
