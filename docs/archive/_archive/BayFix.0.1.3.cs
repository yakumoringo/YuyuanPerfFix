using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace PerfDoctor
{
    // MachineBayEnhancements(3832908416) 会把机器区的 4/9 个货位合成成一张新贴图，
    // 写进 Bay.background.image.sprite 和 fakeBackground.image.sprite。
    // 它的 BayView.Rebuild() 有缓存签名，只算「货位里的物品」，不算机器区自身那张图
    // 有没有被别人换掉；而原生/别的模组会重新贴回自己的图：
    //   ValidatePartialSprite()  Assembly-CSharp:202092
    //   ValidateSelectLocked()   :202138（spriteChanged 分支）
    //   ApplyAnimationFrame()    :202102（储藏区美化 3837983447 的动画每帧都会调这个）
    // 一旦覆盖，签名不变 → Rebuild 永远早退 → 机器区就一直显示成没有货位窗口的箱子。
    //
    // 0.1.2 的做法是「这三处一律不许贴」，实测更糟（变成了一个小方块）：
    // 连带挡掉了 SetNativeSize()，Image 尺寸没设对。所以 0.1.3 不再拦任何调用，
    // 只做「事后还原」：
    //   - 合成图是 MBE 用 Sprite.Create 现做的，Sprite.name 与底层 Texture2D.name 都是空；
    //     图集图（原版 / 储藏区美化）都有名字。用这个特征认出合成图并记下来。
    //   - 每次原生/其它模组重贴图之后，如果是机器区、且我们记过合成图，就把合成图贴回去。
    //   - 没见过合成图时什么都不做 —— 保证不会比原版更坏。
    // 全程零反射：只读 GameItemElement / GameItem 的公开属性。
    internal static class BayFix
    {
        internal static bool Done;
        internal static long Restored;
        internal static long Seen;

        static readonly Dictionary<int, Sprite> _composed = new Dictionary<int, Sprite>();
        static bool _dumpDone;

        internal static bool Install(Harmony h)
        {
            if (Done) return true;
            try
            {
                bool present = false;
                foreach (LoadedMod m in ModLoader.Mods)
                {
                    if (m != null && m.Manifest != null && m.Manifest.ID == "machinebayenhancements")
                    {
                        present = true;
                        break;
                    }
                }
                if (!present)
                {
                    Done = true;
                    PerfDoctorMod.Log("bay fix: machinebayenhancements not installed, skipped");
                    return true;
                }

                MethodInfo partial = AccessTools.Method(typeof(GameItemElement), "ValidatePartialSprite", Type.EmptyTypes);
                MethodInfo select = AccessTools.Method(typeof(GameItemElement), "ValidateSelectLocked", new Type[] { typeof(bool) });
                MethodInfo anim = AccessTools.Method(typeof(GameItemElement), "ApplyAnimationFrame", new Type[] { typeof(Sprite) });

                int n = 0;
                n += Add(h, partial, "PostPartial");
                n += Add(h, select, "PostSelect");
                n += Add(h, anim, "PostAnim");

                Done = true;
                PerfDoctorMod.Log("bay fix: machine bay sprite restore installed (" + n + "/3)"
                    + " targets=" + (partial != null) + "/" + (select != null) + "/" + (anim != null));
                return true;
            }
            catch (Exception e)
            {
                Done = true;
                PerfDoctorMod.Log("bay fix failed: " + e.Message);
                return true;
            }
        }

        static int Add(Harmony h, MethodInfo target, string name)
        {
            if (target == null) return 0;
            MethodInfo post = AccessTools.Method(typeof(BayFix), name);
            if (post == null) return 0;
            h.Patch(target, null, new HarmonyMethod(post));
            return 1;
        }

        static bool IsBay(GameItemElement e)
        {
            if (e == null) return false;
            string id = e.identifier;
            return id == "machine_bay" || id == "machine_bay_ext";
        }

        // MBE 合成图：Sprite.Create 出来的，Sprite.name 与 Texture2D.name 都是空。
        static bool LooksComposed(Sprite s)
        {
            if (s == null) return false;
            if (!string.IsNullOrEmpty(s.name)) return false;
            Texture2D t = s.texture;
            if (t == null) return false;
            return string.IsNullOrEmpty(t.name);
        }

        static void Remember(GameItemElement e, Sprite s)
        {
            _composed[RuntimeHelpers.GetHashCode(e)] = s;
            if (_composed.Count > 512) _composed.Clear();
        }

        static bool TryCached(GameItemElement e, out Sprite s)
        {
            s = null;
            return _composed.TryGetValue(RuntimeHelpers.GetHashCode(e), out s) && s != null;
        }

        static UnityEngine.UI.Image Image(GameItemElement e)
        {
            if (e == null) return null;
            TreeNodeRender bg = e.background;
            return bg == null ? null : bg.image;
        }

        static void Put(GameItemElement e, Sprite s)
        {
            if (e == null || s == null) return;
            UnityEngine.UI.Image img = Image(e);
            if (img != null && img.sprite != s) img.sprite = s;
            TreeNodeRender fake = e.fakeBackground;
            if (fake != null && fake.image != null && fake.image.sprite != s) fake.image.sprite = s;
        }

        static void Dump(GameItemElement e, Sprite s, string where)
        {
            if (_dumpDone) return;
            _dumpDone = true;
            try
            {
                UnityEngine.UI.Image img = Image(e);
                Rect tr = img != null ? img.sprite != null ? img.sprite.rect : new Rect() : new Rect();
                Vector2 size = img != null ? img.rectTransform.sizeDelta : Vector2.zero;
                PerfDoctorMod.Log("bay fix: dump bay '" + e.identifier + "' at " + where
                    + " spritePath=" + e.spritePath
                    + " atlas=" + e.spriteAtlasPath
                    + " fromMod=" + e.useSpriteFromMod
                    + " sprite='" + (img != null && img.sprite != null ? img.sprite.name : "<null>") + "'"
                    + " tex='" + (img != null && img.sprite != null && img.sprite.texture != null ? img.sprite.texture.name : "<null>") + "'"
                    + " rect=" + (int)tr.width + "x" + (int)tr.height
                    + " ppu=" + (img != null && img.sprite != null ? img.sprite.pixelsPerUnit : 0f)
                    + " sizeDelta=" + size.x + "x" + size.y);
            }
            catch { }
        }

        // 做完事后还原。返回 true 表示「本来就没合成图，交给原版」。
        static void Restore(GameItemElement e, string where)
        {
            if (!Config.BaySpriteFixOn || !IsBay(e)) return;
            UnityEngine.UI.Image img = Image(e);
            if (img == null) return;

            Sprite cur = img.sprite;
            if (cur == null) return;

            Sprite cached;
            if (TryCached(e, out cached))
            {
                if (cur == cached) return;
                // 合成图还在，但被别人换走了 → 贴回去。
                Put(e, cached);
                Restored++;
                if (Restored == 1)
                    PerfDoctorMod.Log("bay fix: composed sprite restored on '" + e.identifier + "' after " + where
                        + " (was '" + cur.name + "')");
                return;
            }
            if (LooksComposed(cur))
            {
                Remember(e, cur);
                Seen++;
                if (Seen == 1)
                {
                    Rect r = cur.rect;
                    PerfDoctorMod.Log("bay fix: composed sprite captured on '" + e.identifier + "' at " + where
                        + " size=" + (int)r.width + "x" + (int)r.height
                        + " ppu=" + cur.pixelsPerUnit);
                }
                return;
            }
            Dump(e, cur, where);
        }

        static void PostPartial(GameItemElement __instance)
        {
            try { Restore(__instance, "ValidatePartialSprite"); } catch { }
        }

        static void PostSelect(GameItemElement __instance)
        {
            try { Restore(__instance, "ValidateSelectLocked"); } catch { }
        }

        static void PostAnim(GameItemElement __instance, Sprite __0)
        {
            try { Restore(__instance, "ApplyAnimationFrame"); } catch { }
        }
    }
}
