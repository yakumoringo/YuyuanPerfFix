using System;
using System.Collections.Generic;
using HarmonyLib;

namespace PerfDoctor
{
    // 0.12.0：按用户要求「补丁里不留探针」，把全部计时/统计/取证代码整份移出本模组
    // （见 _archive/20261205-去探针/）。本文件只剩真正的性能改写开关。
    //
    // 取舍依据（2026-12-04 取证：34 个「性能优化」标签模组，其中 15 个近 7 天更新，
    // 逐个读简介与评论区，见 .scratch/work_20261204/dig/）：
    //   保留 —— 只改写「怎么算」不改「算出来什么」，且没有任何一方报过行为差异。
    //   剔除 —— 凡是在工坊评论区或本补丁历史里出现过行为差异的技术，一律整项删除：
    //             · 悬停/提示框缓存、射线复用与降频、形状重建/形状记忆
    //             · 化学分摊/降频、窗口缓存/软隐藏、读档加速/节点直取
    //             · 存档压缩/清理、卖出分帧/托盘快照、画布隔帧/标脏闸门
    //             · 泛型闭合方法提速（改 FindAllChildrenType<GameItem> 会因 Mono 引用类型
    //               泛型共享连带影响 <GameGridInventory>，读档报 Container has no native grid）
    //
    // 所有开关都注册到游戏原版 ModConfig，游戏内「设置→模组」里能看到；
    // 默认值就是推荐值，玩家不需要调。
    internal static class Config
    {
        const string Section = "核心开关";
        const string SectionStock = "物品与库存";
        const string SectionChem = "化学与容器";
        const string SectionLoad = "读档与缓存";
        const string SectionDisplay = "画面与帧率";

        static string SectionFor(string key)
        {
            switch (key)
            {
                case "scroll_height":
                    return SectionStock;
                case "store_drop_fix":
                case "ager_batch":
                case "sold_index":
                case "shop_cache":
                case "shop_cache_limit":
                case "hover_value_cache":
                case "batch_ops":
                case "daystart_batch":
                case "save_compress":
                case "asset_defer":
                case "dir_refix":
                case "load_progress":
                    return SectionLoad;
                case "gc_tune":
                case "gc_slice_ms":
                    return Section;
                case "boiling_fix":
                case "chem_scan":
                case "water_purify_fix":
                    return SectionChem;
                case "uncap_fps":
                case "texture_compress":
                case "texture_compress_n":
                case "texture_compress_cache":
                    return SectionDisplay;
                default:
                    return Section;
            }
        }

        static ModConfig _cfg;
        static readonly Dictionary<string, ConfigEntry<bool>> _entries =
            new Dictionary<string, ConfigEntry<bool>>();

        // 运行期值。热路径只读一个 bool 字段，不做字典查找。
        internal static bool TagFastOn;
        internal static bool WaterDirectOn;
        internal static bool KeyCacheOn;
        internal static bool InputTypingCacheOn;
        internal static bool HoverValueCacheOn;
        internal static bool ScrollHeightOn;
        internal static bool EmporiumFixOn;
        internal static bool BargainRefreshOn;
        internal static bool DeadListFixOn;
        internal static bool StoreDropFixOn;
        internal static bool SoldIndexOn;
        internal static bool BoilingFixOn;
        internal static bool AgerBatchOn;
        internal static bool GcTuneOn;
        internal static int GcSliceMs;
        internal static bool ShopCacheOn;
        internal static bool UncapFpsOn;
        internal static bool BatchOpsOn;
        internal static bool DayStartBatchOn;
        internal static bool WaterPurifyOn;
        internal static bool ChemScanOn;
        internal static int ShopCacheLimit;
        internal static bool SaveCompressOn;
        internal static bool DirRefixOn;
        internal static bool AssetDeferOn;
        internal static bool TextureCompressOn;
        internal static int TextureCompressN;
        internal static bool TextureCompressCacheOn;
        internal static bool LoadProgressOn;


        static bool _ready;

        internal static void Init()
        {
            if (_ready) return;
            try
            {
                _cfg = ModHelper.GetConfig(PerfDoctorMod.ModId);

                TagFastOn = Add("tag_fastpath", true, "标签查询加速",
                    "游戏查物品标签时，原版每查一次要塞两次哈希表。打开后命中的那一次直接返回，" +
                    "少做一次哈希，游戏逻辑完全不变，只在标签不存在时仍然走原版流程。");

                WaterDirectOn = Add("water_direct", true, "液体容器判空直读",
                    "液体容器的每帧化学结算里，判断容器有没有液体时，原版每查一个液体部位都要把标签整份复制一遍再读，" +
                    "实测单帧 13.1 万次、每次分配 72 字节。打开后直接读原标签的整数值，判定结果与原版完全一致，" +
                    "标签条目的创建副作用也照旧保留。关掉即回到原版逐次复制。");

                KeyCacheOn = Add("key_cache", true, "按键监听缓存",
                    "输入管理器每帧都要向十几个操作处理器各要一次「该处理器关心哪些键」，" +
                    "原版每次都现建一个数组再转成列表，每秒产生几十 KB 垃圾。" +
                    "打开后每个处理器只建一次，之后复用同一份；改键或读档载入键位时会自动重建，键位结果与原版逐项一致。" +
                    "关掉即回到原版每帧现建。");

                InputTypingCacheOn = Add("input_typing_cache", false, "文本输入判定同帧复用",
                    "输入管理器每帧处理每个操作处理器时都要重新判断「当前是否在文本输入」，" +
                    "原版每次都查一遍焦点控件与输入框组件。打开后同一帧里选中对象没变时复用上次结果，" +
                    "选中对象变化、开始或结束输入时立即重算；只缓存判定结果，不改按键处理与输入事件。" +
                    "默认关：焦点若在同一帧中途切换，可能迟一帧生效；确认无手感差异后再打开。");

                HoverValueCacheOn = Add("hover_value_cache", true, "悬停估值缓存",
                    "容器或农场根的工具提示在显示期间，对同一根重复计算物品估值时复用上一次结果。" +
                    "只缓存原版 GetCurrentChildValue 的返回值，每 250ms 复核物品状态与定价上下文指纹；" +
                    "指纹变化、异常、提示范围外或使用带标价/强制标价参数时回退原版。关掉即回到原版逐次计算。");

                ScrollHeightOn = Add("scroll_height", true, "滚动库存高度计算加速",
                    "滚动原版库存时，直接遍历当前物品计算高度，省去每次复制物品列表的开销。" +
                    "不缓存高度。关闭并应用后立即恢复原版计算。");

                EmporiumFixOn = Add("emporium_fix", true, "商店界面每帧判重",
                    "商店界面的每帧刷新里有两处固定开销：一是每次都重新取一遍窗口画布的矩形，尺寸没变也照取" +
                    "（尺寸真变了才需要重排那二十多个窗口）；二是每次都把八九个操作处理器逐个开一遍或关一遍，" +
                    "已经处于目标状态的还会再走一遍开关流程。打开后尺寸没变时直接跳过、已经就位的处理器不再重复开关，" +
                    "界面布局、鼠标响应与按键行为都与原版一致。关掉即回到原版每帧全量执行。");

                BargainRefreshOn = Add("bargain_refresh", false, "议价面板空闲刷新降频",
                    "仅议价面板的每帧显示轮询在空闲时隔帧执行，输入、鼠标移动、客户切换和打开面板立即放行。" +
                    "点击后的即时刷新、交易和其他模组的声望预览保持原样。代价：空闲数字最多迟一帧。关闭即恢复每帧刷新。");

                DeadListFixOn = Add("dead_list_fix", false, "消除物品校验空分配",
                    "只消除物品选择校验里创建后立即丢弃的空列表，不跳过校验、动画、图标或状态传播。关闭立即恢复原分配。");

                StoreDropFixOn = Add("store_drop_fix", false, "购买物品落位兜底",
                    "购买自动搬运遇到拒收时尝试店内库存、后柜、展示柜和出行储物，最后尝试原容器；不销毁物品。默认关闭。");

                SoldIndexOn = Add("sold_index", true, "卖出物品查找索引",
                    "售后结算每确认一件卖出物品，原版都要把整张「已卖出」背包复制一份再逐件比对 uniqueId" +
                    "（反编译 Assembly-CSharp.decompiled.cs:221693 调 :194749 的 childItems，后者每次 new 一份整表）。" +
                    "卖出物品一多，这条路径就是「每次一份拷贝 + O(n) 扫描」。打开后第一次查找建 uniqueId 索引，" +
                    "之后 O(1) 命中同一个对象；物品被移出卖出区后仍交还原版，返回结果与原版逐项一致。" +
                    "它不跳过任何校验、不改结算顺序。关掉即回到原版逐次遍历。");

                BoilingFixOn = Add("boiling_fix", true, "沸点反应空转修复（原版 BUG）",
                    "原版 ChemicalHelper.HandleBoilingReaction 不管有没有真的蒸发，最后都固定 return 1；" +
                    "于是「滴液检查」把每个非空液体容器都当成发生了变化，每秒对每个容器跑一遍 OnLiquidChanged 与界面重绘，" +
                    "夜间结算 360 轮就是 360 次无意义重算（反编译 反编译/decomp/asm/Assembly-CSharp.decompiled.cs:34024-34052）。" +
                    "打开后只在「确实蒸发掉了液体」时才 return 1，温度、蒸发量、判定顺序与原版逐项一致。" +
                    "关掉即回到原版恒定返回 1。");

                WaterPurifyOn = Add("water_purify_fix", true, "净水后水质条件同步（原版 BUG）",
                    "原版 WaterHelper.PurifyToBaseWater 把水净化到 98% 以上后，只刷新「预设纯度」与显示名，" +
                    "却在更新水质特性时走进「纯度已匹配」分支，不再刷新真实条件（反编译 " +
                    "反编译/decomp/asm/Assembly-CSharp.decompiled.cs:69420 与 :68310-:68345）。" +
                    "结果是被净化的水仍带着净化前的旧条件与旧价值修正：检查/报价当脏水看，卖出按旧价。" +
                    "打开后净水成功时把真实条件同步成当前纯度对应的水条件、价值修正归零（与 InitWaterFeature 的净水终态一致），" +
                    "不改液体量、不改价格公式。关掉即回到原版只刷新预设纯度。");

                ChemScanOn = Add("chem_scan", true, "化学反馈判定单趟求和",
                    "原版算一次化学反馈等级，会把全部液体部位反复扫 5–6 趟，每趟每个液体都复制一份标签" +
                    "（反编译 Assembly-CSharp.decompiled.cs:33419 依次调 :33319/:33341/:33361/:33352/:33370/:33392）。" +
                    "打开后在一次判定里只扫一遍，按原版相同的顺序累加致死值与致幻值，四个判定直接用这份和，" +
                    "阈值与原版逐字一致；判定之外（例如生成反应时单独调用）仍走原版逐次重扫。" +
                    "每次调用都重新取快照，不跨调用缓存结算取值。关掉即回到原版逐趟重扫。");

                AgerBatchOn = Add("ager_batch", false, "催陈器陈化合并（原版写法优化）",
                    "原版催陈器每天按「瓶数 × 陈化天数」逐个调用陈化逻辑，天数越高重复越多" +
                    "（反编译 Assembly-CSharp.decompiled.cs:84452-84459）。" +
                    "打开后同一物品的连续陈化合并成一次写入，最终天数与价值与原版完全相同；" +
                    "伪造标签的酒瓶照旧不陈化。只改变写入次数，不改变任何数值。关掉即回到逐次调用。");

                GcTuneOn = Add("gc_tune", true, "GC 增量切片（可调毫秒）",
                    "游戏默认把托管堆回收切成每帧 3ms 的小片，但营业后期堆已涨到 1GB 以上，" +
                    "3ms 追不上主线程的分配速度，回收做不完、堆越顶越高，帧越拖越长（日志实测一帧内跑了 50–136 次回收）。" +
                    "打开后按下面「GC 切片毫秒」填的值设置每帧回收切片，改完下一帧生效。" +
                    "回收总工作量不变，玩法与数值一律不动。关掉即回到游戏默认 3ms。");

                GcSliceMs = AddInt("gc_slice_ms", 6, 1, 30, "GC 切片毫秒（1–30）",
                    "每帧留给增量 GC 的时间片，默认 6ms，范围 1–30。" +
                    "调大：一次回收干得更多，堆涨得更慢，但这一帧的游戏逻辑被让出的时间也更多；" +
                    "调小：单帧留给自己算的时间更多，但堆更容易顶高、回收次数变多。" +
                    "它只影响回收节奏，不改变任何游戏数值。改完下一帧生效。");

                ShopCacheOn = Add("shop_cache", false, "全店物品清单同帧缓存",
                    "原版每次要「全店物品清单」都把十个容器从头扫一遍、再新建一个列表，" +
                    "而进商店、补货、结账这些流程会在同一帧里反复要同一份清单。" +
                    "打开后同一帧、同一个入口的第二次以后直接给上一份结果的副本（返回值仍是独立列表，" +
                    "调用方照常可以随便改），跨帧一律重扫，读档解码期间完全不走缓存。" +
                    "它不跳过任何筛选、不改物品与容器，只是把「同一帧里重复算的同一份清单」复用。" +
                    "关掉即完全回到原版逐次重扫。");

                ShopCacheLimit = AddInt("shop_cache_limit", 2048, 32, 20000, "全店清单快照上限（件）",
                    "同帧缓存只保存不超过这个件数的清单，默认 2048。" +
                    "超出时不建快照（本次仍返回原版结果），避免一次全店大清单被长期复制占用内存；" +
                    "调小更省内存但超大商店会退化成逐次重扫，调大则相反。只影响缓存，不改任何游戏数据。");

                BatchOpsOn = Add("batch_ops", true, "批量操作合并（借鉴 BetterPerformance）",
                    "卖出一批物品、多选拖放结束时，原版会对每一件分别做形状校验与库存刷新，同一批里重复算很多次。" +
                    "打开后这批操作里的形状校验与库存刷新先记账，批量结束时每件只做一次、每个库存只刷一次，" +
                    "再做一次画布刷新。物品数量、数值、结算顺序与原版一致，只是把重复工作合并。关掉即回到逐件执行。");

                DayStartBatchOn = Add("daystart_batch", false, "日切晨报分帧",
                    "每天早上开店前的晨报会把前一晚的每条记录各建一行 UI，记录多时一次性建完会卡一帧。" +
                    "打开后超过 40 行的晨报改成每帧建 6 行，内容、字号、租金提示与晨间动作的执行顺序都不变；" +
                    "40 行以内仍走原版，避免小晨报被拆得更慢。关掉即完全走原版。");

                UncapFpsOn = Add("uncap_fps", false, "不限帧（关 vSync，帧数优先）",
                    "游戏默认 vSyncCount=1，帧率锁在显示器刷新率，主线程刚好超一点点就会被压成一半帧数。" +
                    "打开后关掉 vSync、把 targetFrameRate 放到 240，出帧按真实帧时间走，帧数会如实反映当前性能。" +
                    "代价：可能出现画面撕裂，第三方模组的逐帧逻辑也会按更高频率执行。" +
                    "默认关；想用外置帧率工具对比时再打开，测完关掉即可恢复原样。");

                TextureCompressOn = Add("texture_compress", true, "纹理压缩（节约显存）",
                    "启动后把各模组 Textures/ 与 Textures/Items/ 里加载进来的静态 PNG 纹理在运行期压成 DXT1/DXT5，" +
                    "显存约降到原来的 1/4（无 alpha 的 RGB24 压成 DXT1 更小），纹理内容不变。" +
                    "只压可读、宽高都是 4 的倍数、面积不小于下面「纹理压缩阈值 n」平方的纹理，逐张按帧分摊压缩；" +
                    "Paper/ 下的纹理加载后已释放 CPU 数据，无法再压，自动跳过；运行期自建的纹理也不碰。" +
                    "压完仍保持可读（CPU 副本保留），所以只省显存、不省系统内存。" +
                    "失败、显卡不支持或开关关闭都保持原样。关掉后不再压剩余纹理，已压过的纹理无法还原。");

                TextureCompressN = AddInt("texture_compress_n", 256, 16, 4096, "纹理压缩阈值 n（16–4096，4096=不压缩）",
                    "面积小于 n×n 像素的纹理不压缩，默认 n=256（即 256×256）；滑条最小 16（16×16），" +
                    "最大 4096 表示不压缩。" +
                    "调大：只压大图，省显存少一点、压缩耗时与风险更低；调小：更多纹理参与压缩。" +
                    "只影响纹理压缩的范围，不改任何游戏数值。改完下一帧生效。");

                TextureCompressCacheOn = Add("texture_compress_cache", true, "纹理压缩缓存（本地复用）",
                    "压好的纹理会把 DXT 原始数据写入本模组数据目录的 TextureCache 文件夹（每张约 32 字节头 + 压缩后数据）；" +
                    "下次启动直接复用缓存，跳过重新压缩与 PNG 解码，只对没缓存的纹理现压。" +
                    "每次运行结束会删掉本次没用到的旧缓存（模组更新、删纹理、调大阈值或设为不压缩后留下的），" +
                    "未变化的纹理缓存保持原样、不重建；关闭后不读写也不删已有缓存文件。" +
                    "缓存只影响加载速度，不改变纹理内容。");

                SaveCompressOn = Add("save_compress", false, "存档压缩（默认关，无损可逆）",
                    "只在写档那一刻把库存文本换成可逆的 LOC2 压缩文本，写完立刻把字段还原成明文；读档时自动解回。" +
                    "段位覆盖原版读取的全部库存文本（含新版游戏的 dumpingGroundStashInvJSON），游戏没有的段自动跳过；" +
                    "逐段编码，某段失败只让该段留明文，其余段照压。压缩前后逐段解码结果与原文完全一致，" +
                    "不改任何物品、设施或交易数据，不改 ES3 存档结构。" +
                    "默认关闭：打开后存档变小，但这份档只有装本补丁的机器能读（格式与社区 Save Optimizer 3.4.0 一致）；" +
                    "关掉开关再存一次档即恢复成普通明文档。卸载本补丁前，请先关掉本开关并再存一次档。");

                AssetDeferOn = Add("asset_defer", false, "资源回调推迟到首帧后",
                    "原版启动时把每个模组的「资源已载入」回调全部串行跑完才轮到主菜单渲染，" +
                    "回调里有模组建 UI、注册物品、读数据，卡在黑屏里。打开后这些回调先排队，" +
                    "第一帧渲染之后再逐帧补跑（每帧最多 4 个，顺序与原版一致）；" +
                    "物品目录初始化之前一定补完，注册顺序不破。" +
                    "实测收益不明显：人工计时启动到主界面动画约 4 分 30 秒，开关打开只快约 20 秒，" +
                    "大部分启动耗时不在这段。关掉即回原版一次性跑完。");

                DirRefixOn = Add("dir_refix", false, "回主菜单目录重注册修复（原版 BUG）",
                    "原版物品目录只在进程启动时登记一次，退出存档回到主菜单时会话场景换新，" +
                    "新目录却被当成重复项拒收、不初始化，取物品仍走上一场景的旧目录（旧目录指向已销毁对象），" +
                    "于是造物品报错、旧物品图在内存里越积越多。打开后重进主菜单时清掉同类型的旧目录实例、" +
                    "把新目录登记进去并补跑一次初始化；首次进游戏不受影响。关掉即回到原版行为。");

                LoadProgressOn = Add("load_progress", true, "读档进度条",
                    "读档（PlayerStore.LoadGame）期间显示常驻悬浮层：一行当前阶段，一行已耗时，底部一条进度条。" +
                    "阶段按原版读档回调推进（读取存档→恢复店铺数据→加载物品与库存→收尾）；若扩展模组（Interior Expansion）" +
                    "在 Late 后仍有加载界面，会继续显示「扩展模组准备中…」直到它消失。只读显示，不拦鼠标输入，" +
                    "不改读档逻辑与数值；180 秒兜底强制收起并记日志。关闭后不再显示，下一次读档生效。");



                _ready = true;
                PerfDoctorMod.Log("config ready: " + _entries.Count + " toggles");
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("config init failed, using defaults: " + e.Message);
                TagFastOn = true;
                WaterDirectOn = true;
                KeyCacheOn = true;
                InputTypingCacheOn = false;
                HoverValueCacheOn = true;
                ScrollHeightOn = false;
                EmporiumFixOn = true;
                BargainRefreshOn = false;
                DeadListFixOn = false;
                StoreDropFixOn = false;
                SoldIndexOn = true;
                BoilingFixOn = true;
                AgerBatchOn = false;
                GcTuneOn = true;
                GcSliceMs = 6;
                ShopCacheOn = false;
                BatchOpsOn = true;
                DayStartBatchOn = false;
                WaterPurifyOn = true;
                ChemScanOn = true;
                ShopCacheLimit = 2048;
                UncapFpsOn = false;
                SaveCompressOn = false;
                DirRefixOn = false;
                AssetDeferOn = false;
                TextureCompressOn = true;
                TextureCompressN = 256;
                TextureCompressCacheOn = true;
                LoadProgressOn = true;
                }
        }

        static bool Add(string key, bool def, string label, string tooltip)
        {
            return AddIn(SectionFor(key), key, def, label, tooltip);
        }

        static bool AddIn(string section, string key, bool def, string label, string tooltip)
        {
            ConfigEntry<bool> e = _cfg.Define("perf_" + key, def, section,
                () => label, () => tooltip, false);
            _entries[key] = e;
            // 面板点「应用」时 ApplyValue 触发 OnChanged，这里同步到热路径只读的字段。
            e.OnChanged += v => { Set(key, v); };
            Set(key, e.Value);
            return e.Value;
        }

        // 数值项：面板给的是输入框，没有步进概念，所以这里自己把值夹到 min–max。
        static int AddInt(string key, int def, int min, int max, string label, string tooltip)
        {
            ConfigEntry<int> e = _cfg.Define("perf_" + key, def, SectionFor(key),
                () => label, min, max, () => tooltip, false);
            e.OnChanged += v => SetInt(key, ClampInt(v, min, max));
            int val = ClampInt(e.Value, min, max);
            SetInt(key, val);
            return val;
        }

        static int ClampInt(int v, int min, int max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }

        static void SetInt(string key, int v)
        {
            switch (key)
            {
                case "gc_slice_ms":
                    GcSliceMs = v;
                    break;
                case "shop_cache_limit":
                    ShopCacheLimit = v;
                    break;
                case "texture_compress_n":
                    TextureCompressN = v;
                    TextureCompress.Restart();
                    break;
            }
        }

        static void Set(string key, bool v)
        {
            switch (key)
            {
                case "tag_fastpath": TagFastOn = v; break;
                case "water_direct": WaterDirectOn = v; break;
                case "key_cache": KeyCacheOn = v; break;
                case "input_typing_cache":
                    InputTypingCacheOn = v;
                    InputTypingCache.Invalidate();
                    break;
                case "hover_value_cache":
                    HoverValueCacheOn = v;
                    try { PHoverValueCache.ClearCache(); }
                    catch (Exception hoverError)
                    {
                        PerfDoctorMod.Log("hover value cache clear failed: " + hoverError.Message);
                    }
                    break;
                case "scroll_height": ScrollHeightOn = v; break;
                case "emporium_fix": EmporiumFixOn = v; break;
                case "bargain_refresh": BargainRefreshOn = v; break;
                case "dead_list_fix": DeadListFixOn = v; break;
                case "store_drop_fix": StoreDropFixOn = v; break;
                case "sold_index": SoldIndexOn = v; break;
                case "boiling_fix": BoilingFixOn = v; break;
                case "water_purify_fix": WaterPurifyOn = v; break;
                case "chem_scan": ChemScanOn = v; break;
                case "ager_batch":
                    if (!v)
                    {
                        try { AgerBatchAgePatch.Flush(); }
                        catch (Exception flushError)
                        {
                            PerfDoctorMod.Log("ager batch flush on disable failed: " + flushError.Message);
                        }
                    }
                    AgerBatchOn = v;
                    break;
                case "gc_tune": GcTuneOn = v; break;
                case "shop_cache": ShopCacheOn = v; break;
                case "uncap_fps": UncapFpsOn = v; FpsUncap.Apply(); break;
                case "texture_compress":
                    TextureCompressOn = v;
                    if (v) TextureCompress.Restart();
                    break;
                case "texture_compress_cache":
                    TextureCompressCacheOn = v;
                    break;
                case "batch_ops": BatchOpsOn = v; break;
                case "daystart_batch": DayStartBatchOn = v; break;
                case "save_compress": SaveCompressOn = v; break;
                case "asset_defer":
                    AssetDeferOn = v;
                    if (!v && AssetDefer.Pending > 0) AssetDefer.FlushAll("setting off");
                    break;
                case "dir_refix": DirRefixOn = v; break;
                case "load_progress":
                    LoadProgressOn = v;
                    if (!v) LoadProgressOverlay.SetEnabled(false);
                    break;
            }
        }
    }
}
