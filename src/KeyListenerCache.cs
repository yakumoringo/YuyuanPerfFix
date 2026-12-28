using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    // 票 E1-T3：16 个 InputActionHandler 的 keyListeners getter 原本每次访问都
    // `new KeyCode[N] { ... }.ToList()`（一次数组 + 一次 List + 一次扩容），
    // 而 InputActionManager.Update 每帧对每个已注册 handler 各取一次。
    // 全库唯一的消费点是 UpdateKeys(actionHandlers[i].keyListeners)，
    // 它只 foreach 读、不写、不留下引用（Assembly-CSharp.decompiled.cs:231083-231119），
    // 所以缓存同一个 List 实例是语义安全的。
    //
    // 键值来源有两类：Inspector 序列化字段（key / scrollMult10Key ...，运行期不会变），
    // 以及 KeyBindHelper.Get("id") 派生属性（改键会变）。因此缓存带版本号，
    // 版本只在 KeyBindHelper 真正写 bound 字典的三处方法后递增（Set / ResetToDefaults / EnsureLoaded）。
    internal static class KeyCache
    {
        // 1.0.1.5 LoadModDll:263691–263693 每装一份程序集都枚举当前全部挂点。
        // getter 首次由 InputActionManager.Update:231083 消费，首帧前走原版即可。
        // 三个改键通知仍随 PatchAll 安装，保证启动期改键和首次读取都能使缓存失效。
        internal static void InstallGetters(Harmony h)
        {
            Bump();
            int installed = 0;
            installed += InstallGetter(h, AccessTools.Method(typeof(DebugHandler), "get_keyListeners", Type.EmptyTypes),
                AccessTools.Method(typeof(PKeyDebug), "Prefix"));
            installed += InstallGetter(h, AccessTools.Method(typeof(DialogueHandler), "get_keyListeners", Type.EmptyTypes),
                AccessTools.Method(typeof(PKeyDialogue), "Prefix"));
            installed += InstallGetter(h, AccessTools.Method(typeof(ItemContextHandler), "get_keyListeners", Type.EmptyTypes),
                AccessTools.Method(typeof(PKeyItemContext), "Prefix"));
            installed += InstallGetter(h, AccessTools.Method(typeof(ItemDefaultActivateHandler), "get_keyListeners", Type.EmptyTypes),
                AccessTools.Method(typeof(PKeyDefaultActivate), "Prefix"));
            installed += InstallGetter(h, AccessTools.Method(typeof(ItemMouseDoubleClickHandler), "get_keyListeners", Type.EmptyTypes),
                AccessTools.Method(typeof(PKeyDoubleClick), "Prefix"));
            installed += InstallGetter(h, AccessTools.Method(typeof(ItemMouseDragHandler), "get_keyListeners", Type.EmptyTypes),
                AccessTools.Method(typeof(PKeyMouseDrag), "Prefix"));
            installed += InstallGetter(h, AccessTools.Method(typeof(ItemMouseHandler), "get_keyListeners", Type.EmptyTypes),
                AccessTools.Method(typeof(PKeyMouse), "Prefix"));
            installed += InstallGetter(h, AccessTools.Method(typeof(ItemMultiSelectHandler), "get_keyListeners", Type.EmptyTypes),
                AccessTools.Method(typeof(PKeyMultiSelect), "Prefix"));
            installed += InstallGetter(h, AccessTools.Method(typeof(ItemQuickTransferAltHandler), "get_keyListeners", Type.EmptyTypes),
                AccessTools.Method(typeof(PKeyQuickTransferAlt), "Prefix"));
            installed += InstallGetter(h, AccessTools.Method(typeof(ItemQuickTransferAltHandler1), "get_keyListeners", Type.EmptyTypes),
                AccessTools.Method(typeof(PKeyQuickTransferAlt1), "Prefix"));
            installed += InstallGetter(h, AccessTools.Method(typeof(ItemQuickTransferHandler), "get_keyListeners", Type.EmptyTypes),
                AccessTools.Method(typeof(PKeyQuickTransfer), "Prefix"));
            installed += InstallGetter(h, AccessTools.Method(typeof(ItemSelectHandler), "get_keyListeners", Type.EmptyTypes),
                AccessTools.Method(typeof(PKeySelect), "Prefix"));
            installed += InstallGetter(h, AccessTools.Method(typeof(ItemTooltipHandler), "get_keyListeners", Type.EmptyTypes),
                AccessTools.Method(typeof(PKeyTooltip), "Prefix"));
            installed += InstallGetter(h, AccessTools.Method(typeof(QuickChooseHandler), "get_keyListeners", Type.EmptyTypes),
                AccessTools.Method(typeof(PKeyQuickChoose), "Prefix"));
            installed += InstallGetter(h, AccessTools.Method(typeof(RecipeSelectHandler), "get_keyListeners", Type.EmptyTypes),
                AccessTools.Method(typeof(PKeyRecipeSelect), "Prefix"));
            installed += InstallGetter(h, AccessTools.Method(typeof(SelectableElementHandler), "get_keyListeners", Type.EmptyTypes),
                AccessTools.Method(typeof(PKeySelectableElement), "Prefix"));
            PerfDoctorMod.Log("key cache: 首帧安装 " + installed + "/16 个按键读取补丁");
        }

        private static int InstallGetter(Harmony h, MethodInfo target, MethodInfo prefix)
        {
            if (target == null || prefix == null)
            {
                PerfDoctorMod.Log("key cache: 方法缺失，保留原版 " + (prefix?.DeclaringType?.Name ?? target?.DeclaringType?.Name));
                return 0;
            }
            try
            {
                h.Patch(target, prefix: new HarmonyMethod(prefix));
                return 1;
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("key cache: " + target.DeclaringType.Name + " 安装失败，保留原版 " + e.Message);
                return 0;
            }
        }

        internal static int Version;

        internal static void Bump()
        {
            Version++;
        }

        // 命中：同一个 handler 实例 + 版本没变 + 缓冲已建好。
        internal static bool Fresh(InputActionHandler inst, InputActionHandler owner, int ver, List<KeyCode> cache)
        {
            return cache != null && (object)owner == (object)inst && ver == Version;
        }

        // 未命中：复用已有 List（Clear 不释放底层数组），只在第一次分配。
        internal static List<KeyCode> Rebuild(ref InputActionHandler owner, ref int ver, ref List<KeyCode> cache,
            InputActionHandler inst, int cap)
        {
            if (cache == null)
            {
                cache = new List<KeyCode>(cap);
            }
            else
            {
                cache.Clear();
            }
            owner = inst;
            ver = Version;
            return cache;
        }
    }

    internal static class PKeyDebug
    {
        static InputActionHandler _owner;
        static int _ver = -1;
        static List<KeyCode> _cache;

        static bool Prefix(DebugHandler __instance, ref List<KeyCode> __result)
        {
            if (!Config.KeyCacheOn) return true;
            if ((object)__instance == null) return true;
            if (KeyCache.Fresh(__instance, _owner, _ver, _cache))
            {
                __result = _cache;
                return false;
            }
            List<KeyCode> c = KeyCache.Rebuild(ref _owner, ref _ver, ref _cache, __instance, 7);
            c.Add(__instance.spawnKey);
            c.Add(__instance.quitToMenuKey);
            c.Add(__instance.killAllKey);
            c.Add(__instance.nextTurnKey);
            c.Add(__instance.copyIdentifierKey);
            c.Add(__instance.multiplierKey);
            c.Add(__instance.unblockMouseKey);
            __result = c;
            return false;
        }
    }

    internal static class PKeyDialogue
    {
        static InputActionHandler _owner;
        static int _ver = -1;
        static List<KeyCode> _cache;

        static bool Prefix(DialogueHandler __instance, ref List<KeyCode> __result)
        {
            if (!Config.KeyCacheOn) return true;
            if ((object)__instance == null) return true;
            if (KeyCache.Fresh(__instance, _owner, _ver, _cache))
            {
                __result = _cache;
                return false;
            }
            List<KeyCode> c = KeyCache.Rebuild(ref _owner, ref _ver, ref _cache, __instance, 2);
            c.Add(__instance.key);
            c.Add(__instance.key2);
            __result = c;
            return false;
        }
    }

    internal static class PKeyItemContext
    {
        static InputActionHandler _owner;
        static int _ver = -1;
        static List<KeyCode> _cache;

        static bool Prefix(ItemContextHandler __instance, ref List<KeyCode> __result)
        {
            if (!Config.KeyCacheOn) return true;
            if ((object)__instance == null) return true;
            if (KeyCache.Fresh(__instance, _owner, _ver, _cache))
            {
                __result = _cache;
                return false;
            }
            List<KeyCode> c = KeyCache.Rebuild(ref _owner, ref _ver, ref _cache, __instance, 3);
            c.Add(__instance.key);
            c.Add(__instance.triggerKey);
            c.Add(__instance.sortMenuKey);
            __result = c;
            return false;
        }
    }

    internal static class PKeyDefaultActivate
    {
        static InputActionHandler _owner;
        static int _ver = -1;
        static List<KeyCode> _cache;

        static bool Prefix(ItemDefaultActivateHandler __instance, ref List<KeyCode> __result)
        {
            if (!Config.KeyCacheOn) return true;
            if ((object)__instance == null) return true;
            if (KeyCache.Fresh(__instance, _owner, _ver, _cache))
            {
                __result = _cache;
                return false;
            }
            List<KeyCode> c = KeyCache.Rebuild(ref _owner, ref _ver, ref _cache, __instance, 1);
            c.Add(__instance.key);
            __result = c;
            return false;
        }
    }

    internal static class PKeyDoubleClick
    {
        static InputActionHandler _owner;
        static int _ver = -1;
        static List<KeyCode> _cache;

        static bool Prefix(ItemMouseDoubleClickHandler __instance, ref List<KeyCode> __result)
        {
            if (!Config.KeyCacheOn) return true;
            if ((object)__instance == null) return true;
            if (KeyCache.Fresh(__instance, _owner, _ver, _cache))
            {
                __result = _cache;
                return false;
            }
            List<KeyCode> c = KeyCache.Rebuild(ref _owner, ref _ver, ref _cache, __instance, 1);
            c.Add(__instance.key);
            __result = c;
            return false;
        }
    }

    internal static class PKeyMouseDrag
    {
        static InputActionHandler _owner;
        static int _ver = -1;
        static List<KeyCode> _cache;

        static bool Prefix(ItemMouseDragHandler __instance, ref List<KeyCode> __result)
        {
            if (!Config.KeyCacheOn) return true;
            if ((object)__instance == null) return true;
            if (KeyCache.Fresh(__instance, _owner, _ver, _cache))
            {
                __result = _cache;
                return false;
            }
            List<KeyCode> c = KeyCache.Rebuild(ref _owner, ref _ver, ref _cache, __instance, 10);
            c.Add(__instance.key);
            c.Add(__instance.rotateCWKey);
            c.Add(__instance.rotateCCWKey);
            c.Add(__instance.flipKey);
            c.Add(__instance.resetKey);
            c.Add(__instance.scrollMult10Key);
            c.Add(__instance.scrollMult100Key);
            c.Add(__instance.scrollIgnoreKey);
            c.Add(__instance.flipAltKey);
            c.Add(__instance.secondaryKey);
            __result = c;
            return false;
        }
    }

    internal static class PKeyMouse
    {
        static InputActionHandler _owner;
        static int _ver = -1;
        static List<KeyCode> _cache;

        static bool Prefix(ItemMouseHandler __instance, ref List<KeyCode> __result)
        {
            if (!Config.KeyCacheOn) return true;
            if ((object)__instance == null) return true;
            if (KeyCache.Fresh(__instance, _owner, _ver, _cache))
            {
                __result = _cache;
                return false;
            }
            List<KeyCode> c = KeyCache.Rebuild(ref _owner, ref _ver, ref _cache, __instance, 1);
            c.Add(__instance.key);
            __result = c;
            return false;
        }
    }

    internal static class PKeyMultiSelect
    {
        static InputActionHandler _owner;
        static int _ver = -1;
        static List<KeyCode> _cache;

        static bool Prefix(ItemMultiSelectHandler __instance, ref List<KeyCode> __result)
        {
            if (!Config.KeyCacheOn) return true;
            if ((object)__instance == null) return true;
            if (KeyCache.Fresh(__instance, _owner, _ver, _cache))
            {
                __result = _cache;
                return false;
            }
            List<KeyCode> c = KeyCache.Rebuild(ref _owner, ref _ver, ref _cache, __instance, 3);
            // 1.0.1.5 ItemMultiSelectHandler:243941，组拖拽也需要两个旋转键。
            c.Add(__instance.key);
            c.Add(__instance.rotateCWKey);
            c.Add(__instance.rotateCCWKey);
            __result = c;
            return false;
        }
    }

    internal static class PKeyQuickTransferAlt
    {
        static InputActionHandler _owner;
        static int _ver = -1;
        static List<KeyCode> _cache;

        static bool Prefix(ItemQuickTransferAltHandler __instance, ref List<KeyCode> __result)
        {
            if (!Config.KeyCacheOn) return true;
            if ((object)__instance == null) return true;
            if (KeyCache.Fresh(__instance, _owner, _ver, _cache))
            {
                __result = _cache;
                return false;
            }
            List<KeyCode> c = KeyCache.Rebuild(ref _owner, ref _ver, ref _cache, __instance, 2);
            c.Add(__instance.key);
            c.Add(__instance.quickTransferKey);
            __result = c;
            return false;
        }
    }

    internal static class PKeyQuickTransferAlt1
    {
        static InputActionHandler _owner;
        static int _ver = -1;
        static List<KeyCode> _cache;

        static bool Prefix(ItemQuickTransferAltHandler1 __instance, ref List<KeyCode> __result)
        {
            if (!Config.KeyCacheOn) return true;
            if ((object)__instance == null) return true;
            if (KeyCache.Fresh(__instance, _owner, _ver, _cache))
            {
                __result = _cache;
                return false;
            }
            List<KeyCode> c = KeyCache.Rebuild(ref _owner, ref _ver, ref _cache, __instance, 2);
            c.Add(__instance.key);
            c.Add(__instance.quickTransferKey);
            __result = c;
            return false;
        }
    }

    internal static class PKeyQuickTransfer
    {
        static InputActionHandler _owner;
        static int _ver = -1;
        static List<KeyCode> _cache;

        static bool Prefix(ItemQuickTransferHandler __instance, ref List<KeyCode> __result)
        {
            if (!Config.KeyCacheOn) return true;
            if ((object)__instance == null) return true;
            if (KeyCache.Fresh(__instance, _owner, _ver, _cache))
            {
                __result = _cache;
                return false;
            }
            List<KeyCode> c = KeyCache.Rebuild(ref _owner, ref _ver, ref _cache, __instance, 2);
            c.Add(__instance.key);
            c.Add(__instance.quickTransferKey);
            __result = c;
            return false;
        }
    }

    internal static class PKeySelect
    {
        static InputActionHandler _owner;
        static int _ver = -1;
        static List<KeyCode> _cache;

        static bool Prefix(ItemSelectHandler __instance, ref List<KeyCode> __result)
        {
            if (!Config.KeyCacheOn) return true;
            if ((object)__instance == null) return true;
            if (KeyCache.Fresh(__instance, _owner, _ver, _cache))
            {
                __result = _cache;
                return false;
            }
            List<KeyCode> c = KeyCache.Rebuild(ref _owner, ref _ver, ref _cache, __instance, 2);
            c.Add(__instance.key);
            c.Add(__instance.secondaryKey);
            __result = c;
            return false;
        }
    }

    internal static class PKeyTooltip
    {
        static InputActionHandler _owner;
        static int _ver = -1;
        static List<KeyCode> _cache;

        static bool Prefix(ItemTooltipHandler __instance, ref List<KeyCode> __result)
        {
            if (!Config.KeyCacheOn) return true;
            if ((object)__instance == null) return true;
            if (KeyCache.Fresh(__instance, _owner, _ver, _cache))
            {
                __result = _cache;
                return false;
            }
            List<KeyCode> c = KeyCache.Rebuild(ref _owner, ref _ver, ref _cache, __instance, 1);
            c.Add(__instance.key);
            __result = c;
            return false;
        }
    }

    internal static class PKeyQuickChoose
    {
        static InputActionHandler _owner;
        static int _ver = -1;
        static List<KeyCode> _cache;

        static bool Prefix(QuickChooseHandler __instance, ref List<KeyCode> __result)
        {
            if (!Config.KeyCacheOn) return true;
            if ((object)__instance == null) return true;
            if (KeyCache.Fresh(__instance, _owner, _ver, _cache))
            {
                __result = _cache;
                return false;
            }
            List<KeyCode> c = KeyCache.Rebuild(ref _owner, ref _ver, ref _cache, __instance, 2);
            c.Add(__instance.cancelKey);
            c.Add(__instance.confirmKey);
            __result = c;
            return false;
        }
    }

    internal static class PKeyRecipeSelect
    {
        static InputActionHandler _owner;
        static int _ver = -1;
        static List<KeyCode> _cache;

        static bool Prefix(RecipeSelectHandler __instance, ref List<KeyCode> __result)
        {
            if (!Config.KeyCacheOn) return true;
            if ((object)__instance == null) return true;
            if (KeyCache.Fresh(__instance, _owner, _ver, _cache))
            {
                __result = _cache;
                return false;
            }
            List<KeyCode> c = KeyCache.Rebuild(ref _owner, ref _ver, ref _cache, __instance, 1);
            c.Add(__instance.key);
            __result = c;
            return false;
        }
    }

    internal static class PKeySelectableElement
    {
        static InputActionHandler _owner;
        static int _ver = -1;
        static List<KeyCode> _cache;

        static bool Prefix(SelectableElementHandler __instance, ref List<KeyCode> __result)
        {
            if (!Config.KeyCacheOn) return true;
            if ((object)__instance == null) return true;
            if (KeyCache.Fresh(__instance, _owner, _ver, _cache))
            {
                __result = _cache;
                return false;
            }
            List<KeyCode> c = KeyCache.Rebuild(ref _owner, ref _ver, ref _cache, __instance, 1);
            c.Add(__instance.key);
            __result = c;
            return false;
        }
    }

    // 绑定真正变化的三个入口（Assembly-CSharp.decompiled.cs:56692 Set / :56698 ResetToDefaults / :56748 EnsureLoaded）。
    // 三处之外没有任何代码写 KeyBindHelper.bound，所以这三处覆盖了全部改键路径（含读档首次加载）。
    [HarmonyPatch(typeof(KeyBindHelper), "Set", new Type[] { typeof(string), typeof(KeyCode) })]
    internal static class PKeyBindSet
    {
        static void Postfix()
        {
            KeyCache.Bump();
        }
    }

    [HarmonyPatch(typeof(KeyBindHelper), "ResetToDefaults", new Type[] { })]
    internal static class PKeyBindReset
    {
        static void Postfix()
        {
            KeyCache.Bump();
        }
    }

    [HarmonyPatch(typeof(KeyBindHelper), "EnsureLoaded", new Type[] { })]
    internal static class PKeyBindLoad
    {
        // loaded 时原方法立即返回；只观察入口状态，不跳过其他补丁或原方法。
        static void Prefix(bool ___loaded, out bool __state)
        {
            __state = !___loaded;
        }

        static void Postfix(bool __state)
        {
            if (__state) KeyCache.Bump();
        }
    }
}
