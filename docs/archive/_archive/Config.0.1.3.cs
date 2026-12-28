using System;
using System.Collections.Generic;
using HarmonyLib;

namespace PerfDoctor
{
    // 所有补丁的开关都注册到游戏原版的 ModConfig。
    // 游戏内「模组」界面里本补丁会有「设置」按钮，点开就是原生的配置面板
    // （ModConfigWindow），我们一行 UI 都不用自己画。
    //
    // 「小感叹号」也是原生的：ModConfigWindow.BuildEntry 里
    //     if (entry.Tooltip != null) → 在标签末尾拼上 <link="modcfg:..."><sprite name="info"></link>
    // 并把回调塞进 TMPIconHover.CustomLinks，鼠标浮上去就显示说明文字。
    // 所以我们只要给每个 Define 传 label + tooltip 两个回调即可。
    internal static class Config
    {
        const string Section = "性能修复";

        static ModConfig _cfg;
        static readonly Dictionary<string, ConfigEntry<bool>> _entries =
            new Dictionary<string, ConfigEntry<bool>>();

        // 运行期值。用 OnChanged 同步，热路径上只读一个 bool 字段，不做字典查找。
        internal static bool SupplyPoolOn;
        internal static bool AutoStockOn;
        internal static bool TagFastOn;
        internal static bool HeatThrottleOn;
        internal static bool LabelThrottleOn;
        internal static bool CacheNoticeOn;
        internal static bool BaySpriteFixOn;

        static bool _ready;

        internal static void Init()
        {
            if (_ready) return;
            try
            {
                _cfg = ModHelper.GetConfig(PerfDoctorMod.ModId);

                SupplyPoolOn = Add("supply_pool", true, "补给箱物品池",
                    "黑手套模组的补给箱，原本每次读档都要把所有物品逐个生成出来估一次价，" +
                    "实测单线程跑了 147.9 秒，而且中途每 24 件才让出一次主线程，导致每帧再卡 0.4~0.6 秒。" +
                    "打开后直接跳过这次重建，改用已经算好的物品清单，开箱拿到的货色基本一致。" +
                    "关掉会恢复原版行为，读档会明显变慢。");

                AutoStockOn = Add("autostock_cache", true, "自动进货缓存",
                    "Better Merchants 的自动进货目录，原本每次读档都要把四千多件模组物品逐个造出来再销毁一遍，" +
                    "实测要 40~137 秒。打开后第一次扫描结果会存到 Mods\\YuyuanPerfFix 下的缓存文件，" +
                    "以后读档直接读取，省掉这段等待。模组或物品有变化时会自动重建。");

                TagFastOn = Add("tag_fastpath", true, "标签查询加速",
                    "游戏查物品标签时，原版每查一次要塞两次哈希表。打开后命中的那一次直接返回，" +
                    "少做一次哈希，游戏逻辑完全不变，只在标签不存在时仍然走原版流程。");

                HeatThrottleOn = Add("heat_throttle", true, "热度显示节流",
                    "物品上的赃物热度标签，原本每秒最多刷新 10 次、每 0.25~2 秒还要全量重算一遍，" +
                    "是全场标签查询量最大的一处。打开后改成每秒 2 次刷新、每 1 秒全量重算。" +
                    "数字变化会慢半拍，但卡顿明显减少。");

                LabelThrottleOn = Add("label_throttle", true, "物品名徽章节流",
                    "物品名旁边的锁头、翻页等徽章，原本每一帧都在重扫全场的物品。" +
                    "打开后改成每 0.25 秒扫一次。徽章最多晚 0.25 秒出现，肉眼基本看不出来。");

                CacheNoticeOn = Add("cache_notice", true, "缓存重建提示",
                    "命中缓存不需要重建时不会有任何提示。当检测到模组或物品发生变化、需要重建缓存时，" +
                    "在进入游戏主菜单的那一刻弹一次窗口，告诉你这次进存档会慢一些，以及慢在哪里。");

                BaySpriteFixOn = Add("bay_sprite", true, "机器区贴图修复",
                    "机器区交互增强模组会把机器区的 4/9 个货位合成成一张新贴图，" +
                    "但游戏原版在某些情况下会把原图重新贴回去，而这个模组只在货位物品变化时才重新合成，" +
                    "于是合成图被覆盖后就再也不恢复了，机器区会显示成错误的贴图。" +
                    "打开后每次原版重贴图都会让它立刻重新合成一次。关掉就恢复原样。");

                _ready = true;
                PerfDoctorMod.Log("config ready: " + _entries.Count + " toggles registered");
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("config init failed, using defaults: " + e.Message);
                SupplyPoolOn = true;
                AutoStockOn = true;
                TagFastOn = true;
                HeatThrottleOn = true;
                LabelThrottleOn = true;
                CacheNoticeOn = true;
                BaySpriteFixOn = true;
            }
        }

        static bool Add(string key, bool def, string label, string tooltip)
        {
            ConfigEntry<bool> e = _cfg.Define("perf_" + key, def, Section,
                () => label, () => tooltip, false);
            _entries[key] = e;
            // 面板点「应用」时 ApplyValue 触发 OnChanged，这里同步到热路径只读的字段。
            e.OnChanged += v => { Set(key, v); };
            Set(key, e.Value);
            return e.Value;
        }

        static void Set(string key, bool v)
        {
            switch (key)
            {
                case "supply_pool": SupplyPoolOn = v; break;
                case "autostock_cache": AutoStockOn = v; break;
                case "tag_fastpath": TagFastOn = v; break;
                case "heat_throttle": HeatThrottleOn = v; break;
                case "label_throttle": LabelThrottleOn = v; break;
                case "cache_notice": CacheNoticeOn = v; break;
                case "bay_sprite": BaySpriteFixOn = v; break;
            }
        }
    }
}
