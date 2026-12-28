using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace PerfDoctor
{
    // 票 04：读档换父的真凶是 GameGridInventory.ValidateBackground —— 一条占
    // 读档 135315 次 SetParent 里的 121400 次（89.7%）。它的写法是
    //   TreeNodeRender.Instantiate().SetParent(dynamicBackgroundBase)
    // 而原生 Instantiate() = InstantiateAsRoot(tempRoot).SetParent(tempRoot)，
    // 于是每个节点都先挂临时根、再搬去目标父：一次创建 = 一次真实的层级变更。
    //
    // 这里在 ValidateBackground 执行期间记下目标父：Instantiate() 的 Prefix 直接把
    // 节点建在目标父下（Object.Instantiate(prefab, parent) 与「建好再 SetParent(false)」
    // 语义等价），再用反射只写 parent 字段，不碰 Transform。调用方随后的
    // .SetParent(target) 会命中 drag_perf_fix 的 ReparentFast —— 已是目标父 → 只写字段
    // 并短路，零额外成本。语义与原版一致，省掉临时根那一跳。
    internal static class LoadNodeDirect
    {
        private static readonly List<TreeNodeRender> Stack = new List<TreeNodeRender>();
        private static long _hits;

        private static Action<TreeNodeRender, TreeNodeRender> _setParentField;
        private static bool _setterProbed;

        internal static TreeNodeRender Current
        {
            get
            {
                if (Stack.Count == 0) return null;
                return Stack[Stack.Count - 1];
            }
        }

        internal static void Begin(TreeNodeRender target)
        {
            if (!Config.LoadNodeDirectOn) return;
            if ((object)target == null || (object)target.rectTransform == null) return;
            Stack.Add(target);
        }

        internal static void End()
        {
            int n = Stack.Count;
            if (n == 0) return;
            Stack.RemoveAt(n - 1);
        }

        private static bool EnsureSetter()
        {
            if (_setterProbed) return _setParentField != null;
            _setterProbed = true;
            try
            {
                PropertyInfo p = typeof(TreeNodeRender).GetProperty("parent",
                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                MethodInfo m = p == null ? null : p.GetSetMethod(true);
                if (m != null)
                {
                    _setParentField = (Action<TreeNodeRender, TreeNodeRender>)Delegate.CreateDelegate(
                        typeof(Action<TreeNodeRender, TreeNodeRender>), m);
                }
            }
            catch
            {
                _setParentField = null;
            }
            return _setParentField != null;
        }

        // 返回 true 表示已接管（__result 已填），false 表示放行原生。
        internal static bool TryInstantiate(ref TreeNodeRender __result)
        {
            TreeNodeRender target = Current;
            if ((object)target == null || (object)target.rectTransform == null) return false;
            if (!EnsureSetter()) return false;
            TreeNodeRender node = null;
            try
            {
                node = TreeNodeRender.InstantiateAsRoot(target.rectTransform, false);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("load node direct error: " + e.Message);
                return false;
            }
            if ((object)node == null) return false;
            try
            {
                _setParentField(node, target);
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("load node direct setfield error: " + e.Message);
                return false;
            }
            __result = node;
            _hits++;
            if (_hits == 1L || _hits % 20000L == 0L)
            {
                PerfDoctorMod.Log("load node direct: 已直挂 " + _hits + " 次（省掉临时根一跳）");
            }
            return true;
        }

        internal static void Report()
        {
            if (_hits > 0L)
            {
                PerfDoctorMod.Log("load node direct: 本轮共直挂 " + _hits + " 个节点");
            }
            _hits = 0L;
            Stack.Clear();
        }
    }

    // 原生 171 处 Instantiate() 调用点全部链式 .SetParent(...)；
    // 只在 LoadNodeDirect 有目标父时才改道，其余一律放行。
    [HarmonyPatch(typeof(TreeNodeRender), "Instantiate", new Type[0])]
    internal static class PNodeInstantiateDirect
    {
        static bool Prefix(ref TreeNodeRender __result)
        {
            return !LoadNodeDirect.TryInstantiate(ref __result);
        }
    }

    // ValidateBackground 是 private，动态背景节点全在它里面建。
    [HarmonyPatch(typeof(GameGridInventory), "ValidateBackground", new Type[0])]
    internal static class PValidateBackgroundDirect
    {
        // 延迟解析：静态字段初始化里直接调 FieldRefAccess 若取不到字段会抛
        // TypeInitializationException，进而让整个 PatchAll 失败、把全部补丁拖垮。
        static AccessTools.FieldRef<GameGridInventory, TreeNodeRender> _base;
        static bool _baseProbed;

        static void Prefix(GameGridInventory __instance)
        {
            try
            {
                if (!_baseProbed)
                {
                    _baseProbed = true;
                    try
                    {
                        _base = AccessTools.FieldRefAccess<GameGridInventory, TreeNodeRender>("dynamicBackgroundBase");
                    }
                    catch
                    {
                        _base = null;
                    }
                }
                if (_base == null) return;
                LoadNodeDirect.Begin(_base(__instance));
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("load node direct begin error: " + e.Message);
            }
        }

        static void Postfix()
        {
            LoadNodeDirect.End();
        }
    }

    [HarmonyPatch(typeof(PlayerStore), "LoadGame")]
    internal static class PLoadGameNodeDirectReport
    {
        static void Postfix()
        {
            LoadNodeDirect.Report();
        }
    }
}
