using System;
using System.Collections.Generic;
using UnityEngine;

namespace PerfDoctor
{
    // 0.13.38：模组纹理压缩（默认开，节约显存）+ 本地压缩纹理缓存。
    // 只处理 ModLoader.Mods 里「已启用模组」的 Textures / Sprites 字典中的静态 PNG 纹理：
    //   · 可读（isReadable）且宽高都是 4 的倍数，面积不小于 纹理压缩阈值 n 的平方（默认 n=256 → 256×256）；
    //     阈值滑条最小 16，最大 4096 视为「不压缩」；
    //   · 格式为 RGB24/RGBA32/ARGB32，Compress 后校验格式确实变成 DXT1/DXT5 才算成功；
    //   · 每张只压一次、按帧分摊（每帧最多 16 张且最多占 4ms）；失败或跑空一律放过原纹理，只打日志不抛错。
    //   · 开启缓存时，压好的 DXT 原始数据（GetRawTextureData，含全部 mip）写入 ModData/<本模组>/TextureCache/<hash>.dxt；
    //     下次启动命中缓存直接 Reinitialize 成 DXT + LoadRawTextureData + Apply，跳过 LoadImage 解码与 Compress；
    //     每次运行结束删除本次没用到的旧缓存（换版本、删纹理、调大阈值后残留的），只做增量删减、不重建未变项。
    // 不处理 Paper（加载时已 Apply(false,true) 变为非可读、CPU 数据已释放，运行期无法再压），
    // 也不做全量 Resources 扫描，避免碰到运行期自建并会被 SetPixels 改写的纹理。
    // 关掉压缩开关即停止后续压缩；已经压过的纹理保持压缩格式（压缩本身不可逆，无法原样还原）。
    internal static class TextureCompress
    {
        const int MaxPerFrame = 16;
        const double FrameBudgetMs = 4.0;
        const int NoCompressN = 4096;
        const int CacheVersion = 2;
        const int HeaderSize = 32;
        const string CacheDir = "TextureCache/";
        const string CacheExt = ".dxt";
        // 单张纹理 CPU 原始数据安全上限：4096×4096 RGBA32 带 mip 约 85.3 MiB，仍允许；
        // 8K/16K 约 341 MiB / 1.37 GiB，在备份、缓存与 Compress 分配前直接跳过。
        // ModHelper 没有文件大小 API，也没有可靠的可用显存查询，硬上限是唯一确定性的保护。
        const long MaxCpuBytes = 96L * 1024 * 1024;
        // DXT 缓存载荷上限：合法 4K DXT5 带 mip 约 21.3 MiB，32 MiB 足够覆盖；
        // 更大或损坏的缓存头在拷贝载荷前按无效处理，避免分配超大数组。
        const int MaxCacheDataLen = 32 * 1024 * 1024;

        static readonly HashSet<int> _seen = new HashSet<int>();
        static readonly HashSet<string> _touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static List<Item> _queue;
        static int _index;
        static bool _built;
        static bool _finished;
        static bool _scanOk;
        static bool _pruned;
        static int _compressed;
        static int _cacheHits;
        static int _cacheWrites;
        static int _cachePruned;
        static int _skipped;
        static int _failed;
        static int _loggedErrors;
        static long _bytesBefore;
        static long _bytesAfter;

        sealed class Item
        {
            public Texture2D Texture;
            public string SourceModId;
            public string SourceRel;
        }

        // 模组停用时整体清空（缓存文件保留，下次启用后按需删减）。
        internal static void Reset()
        {
            ClearScan();
            _touched.Clear();
            _pruned = false;
            _cachePruned = 0;
        }

        // 配置变化（阈值改写、开关重新打开）时从头再扫一次；
        // 已经压成 DXT 的纹理会按格式被自动跳过，不会重复压；_touched 保留，
        // 让下一次 Finish 仍按「本次运行累计用到」来删旧缓存。
        internal static void Restart()
        {
            ClearScan();
            _pruned = false;
        }

        static void ClearScan()
        {
            _queue = null;
            _index = 0;
            _built = false;
            _finished = false;
            _scanOk = false;
            _seen.Clear();
            _compressed = 0;
            _cacheHits = 0;
            _cacheWrites = 0;
            _skipped = 0;
            _failed = 0;
            _loggedErrors = 0;
            _bytesBefore = 0;
            _bytesAfter = 0;
        }

        internal static void Tick()
        {
            if (!Config.TextureCompressOn || _finished) return;

            if (!_built)
            {
                Build();
                if (_finished) return;
            }

            if (_queue == null || _index >= _queue.Count)
            {
                Finish();
                return;
            }

            int done = 0;
            System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
            while (_index < _queue.Count)
            {
                Item item = _queue[_index];
                _index++;
                done++;
                try
                {
                    Process(item);
                }
                catch (Exception e)
                {
                    // 单张纹理处理异常不能中断本帧乃至整个队列，计入失败后继续下一张。
                    _failed++;
                    LogError("texture compress: 处理异常，已放过: " + e.Message);
                }
                if (done >= MaxPerFrame) break;
                if (sw.Elapsed.TotalMilliseconds >= FrameBudgetMs) break;
            }
            if (_index >= _queue.Count) Finish();
        }

        static void Build()
        {
            _built = true;
            _queue = new List<Item>();
            _index = 0;
            _scanOk = false;
            _seen.Clear();

            try
            {
                int n = Config.TextureCompressN;
                if (n >= NoCompressN)
                {
                    PerfDoctorMod.Log("texture compress: 阈值 n=" + n + " 设为不压缩，本次跳过");
                    _scanOk = true;
                    return;
                }
                if (!SystemInfo.SupportsTextureFormat(TextureFormat.DXT1) && !SystemInfo.SupportsTextureFormat(TextureFormat.DXT5))
                {
                    PerfDoctorMod.Log("texture compress: 当前显卡不支持 DXT 压缩，跳过");
                    _finished = true;
                    return;
                }

                List<LoadedMod> mods = ModLoader.Mods;
                if (mods == null)
                {
                    PerfDoctorMod.Log("texture compress: ModLoader.Mods 为空，跳过");
                    _finished = true;
                    return;
                }
                for (int i = 0; i < mods.Count; i++)
                {
                    LoadedMod m = mods[i];
                    if (m == null || !m.IsEnabled) continue;
                    AddTextures(m, m.Textures);
                    AddSprites(m, m.Sprites);
                }
                _scanOk = true;
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("texture compress: 枚举模组纹理失败，回退原样: " + e.Message);
                _queue = null;
                _index = 0;
                _finished = true;
            }
        }

        static void AddTextures(LoadedMod mod, Dictionary<string, Texture2D> dict)
        {
            if (dict == null) return;
            string sourceModId = mod.Manifest == null ? null : mod.Manifest.ID;
            foreach (KeyValuePair<string, Texture2D> kv in dict)
            {
                string rel = null;
                string key = kv.Key;
                if (IsPlainName(key))
                {
                    rel = FindSource(mod, "Textures", key);
                }
                AddTexture(kv.Value, sourceModId, rel);
            }
        }

        static void AddSprites(LoadedMod mod, Dictionary<string, Sprite> dict)
        {
            if (dict == null) return;
            string sourceModId = mod.Manifest == null ? null : mod.Manifest.ID;
            foreach (KeyValuePair<string, Sprite> kv in dict)
            {
                Sprite s = kv.Value;
                // Texture2D / Sprite 是 UnityEngine.Object：必须用 Unity 的 == 判空，
                // (object) 强转判空会漏掉已销毁对象留下的托管壳。
                if (s == null) continue;
                string rel = null;
                string key = kv.Key;
                if (IsPlainName(key))
                {
                    rel = FindSource(mod, "Textures/Items", key);
                }
                AddTexture(s.texture, sourceModId, rel);
            }
        }

        static bool IsPlainName(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            if (key == "." || key == "..") return false;
            if (key.IndexOf('/') >= 0 || key.IndexOf('\\') >= 0) return false;
            return true;
        }

        // 按原版加载顺序反推实际生效的源文件：build 文件夹（后加载）覆盖源目录（先加载），
        // 同一目录内 .jpg 后加载覆盖 .png。
        static string FindSource(LoadedMod mod, string subDir, string baseName)
        {
            if (mod == null || mod.Manifest == null) return null;
            string id = mod.Manifest.ID;
            if (string.IsNullOrEmpty(id)) return null;

            string buildFolder = null;
            if (mod.Manifest.ActiveBuild != null && !string.IsNullOrEmpty(mod.Manifest.ActiveBuild.Folder))
            {
                buildFolder = mod.Manifest.ActiveBuild.Folder.Replace('\\', '/').Trim();
                while (buildFolder.EndsWith("/", StringComparison.Ordinal))
                {
                    buildFolder = buildFolder.Substring(0, buildFolder.Length - 1);
                }
                if (buildFolder.Length == 0) buildFolder = null;
            }
            try
            {
                if (buildFolder != null)
                {
                    string buildJpg = buildFolder + "/" + subDir + "/" + baseName + ".jpg";
                    if (ModHelper.ModFileExists(id, buildJpg)) return buildJpg;
                    string buildPng = buildFolder + "/" + subDir + "/" + baseName + ".png";
                    if (ModHelper.ModFileExists(id, buildPng)) return buildPng;
                }
                string srcJpg = subDir + "/" + baseName + ".jpg";
                if (ModHelper.ModFileExists(id, srcJpg)) return srcJpg;
                string srcPng = subDir + "/" + baseName + ".png";
                if (ModHelper.ModFileExists(id, srcPng)) return srcPng;
            }
            catch (Exception e)
            {
                LogError("texture compress: 解析源文件失败 " + baseName + ": " + e.Message);
            }
            return null;
        }

        static void AddTexture(Texture2D t, string sourceModId, string sourceRel)
        {
            if (t == null) return;
            if (!_seen.Add(t.GetInstanceID())) return;
            // 已经是 DXT 的（本次运行先前扫描压过、或模组自己压过）不再进队列。
            TextureFormat f = t.format;
            if (f == TextureFormat.DXT1 || f == TextureFormat.DXT5) return;
            Item item = new Item();
            item.Texture = t;
            item.SourceModId = sourceModId;
            item.SourceRel = sourceRel;
            _queue.Add(item);
        }

        static void Process(Item item)
        {
            Texture2D t = item.Texture;
            if (t == null) { _skipped++; return; }
            if (!t.isReadable) { _skipped++; return; }

            int w = t.width;
            int h = t.height;
            if (w < 4 || h < 4 || (w & 3) != 0 || (h & 3) != 0) { _skipped++; return; }
            long threshold = (long)Config.TextureCompressN * Config.TextureCompressN;
            if ((long)w * h < threshold) { _skipped++; return; }

            TextureFormat before = t.format;
            if (before == TextureFormat.DXT1 || before == TextureFormat.DXT5) { _skipped++; return; }
            int bpp;
            if (before == TextureFormat.RGB24) bpp = 3;
            else if (before == TextureFormat.RGBA32 || before == TextureFormat.ARGB32) bpp = 4;
            else { _skipped++; return; }

            int origMip = t.mipmapCount;
            int mipFactor = origMip > 1 ? 4 : 3; // 带 mip 的显存约为 4/3 倍
            long raw = (long)w * h;

            // 先按 CountCompressed 的同一估算公式核对 CPU 数据量；
            // 必须在读源文件/缓存字节与 GetRawTextureData 之前拦截，避免大纹理在备份或压缩时把内存撑爆。
            long cpuBytes = raw * bpp * mipFactor / 3;
            if (cpuBytes > MaxCpuBytes)
            {
                LogError("texture compress: " + t.name + " " + w + "x" + h + " 原始数据约 " + (cpuBytes / 1048576) + " MB，超过保护上限，已跳过");
                _skipped++;
                return;
            }

            if (Config.TextureCompressCacheOn && !string.IsNullOrEmpty(item.SourceModId)
                && !string.IsNullOrEmpty(item.SourceRel))
            {
                byte[] src = null;
                try { src = ModHelper.ReadModFileBytes(item.SourceModId, item.SourceRel); }
                catch (Exception e) { LogError("texture compress: 读取源文件失败 " + item.SourceModId + "/" + item.SourceRel + ": " + e.Message); }

                if (src != null)
                {
                    // Vanilla 的 ModHook 按 LoadedMod 各自填充 Textures/Sprites（Assembly-CSharp.decompiled.cs:263792-263840），
                    // 同一路径可在不同模组中指向不同图片；缓存键因此隔离模组、路径与纹理导入特征。
                    string cacheRel = CacheDir + Hash64(src, item.SourceModId, item.SourceRel, w, h, before, origMip).ToString("x16") + CacheExt;
                    // 缓存键已算出，源 PNG 字节后面不再使用；提前释放引用，别让它在读缓存/备份/压缩/写盘期间一直占内存。
                    src = null;
                    byte[] cache = null;
                    try
                    {
                        if (ModHelper.ModDataFileExists(PerfDoctorMod.ModId, cacheRel))
                        {
                            cache = ModHelper.ReadModDataFileBytes(PerfDoctorMod.ModId, cacheRel);
                        }
                    }
                    catch (Exception e) { LogError("texture compress: 读取缓存失败 " + cacheRel + ": " + e.Message); }

                    if (cache != null)
                    {
                        int cacheResult = TryApplyCache(t, cache, w, h, before, origMip);
                        // TryApplyCache 已消费完缓存字节；在实时压缩/写缓存前释放引用，缩短大数组存活期。
                        cache = null;
                        if (cacheResult > 0)
                        {
                            _touched.Add(cacheRel);
                            _cacheHits++;
                            CountCompressed(t, raw, bpp, mipFactor);
                            return;
                        }
                        if (cacheResult < 0)
                        {
                            // 缓存看起来合法但应用失败：纹理已尝试按备份恢复，本次不再压、也不写缓存；
                            // 缓存文件仍记入 _touched，留到下次重试，避免每次运行反复「重写又删」。
                            _touched.Add(cacheRel);
                            _failed++;
                            return;
                        }
                        // cacheResult == 0：缓存头/尺寸/格式/版本不匹配，纹理未被改动，走实时压缩并覆盖缓存。
                    }
                    if (CompressNow(t))
                    {
                        CountCompressed(t, raw, bpp, mipFactor);
                        if (TryWriteCache(t, cacheRel))
                        {
                            _touched.Add(cacheRel);
                            _cacheWrites++;
                        }
                        return;
                    }
                    _failed++;
                    return;
                }
            }

            if (CompressNow(t))
            {
                CountCompressed(t, raw, bpp, mipFactor);
            }
            else
            {
                _failed++;
            }
        }

        static bool CompressNow(Texture2D t)
        {
            try
            {
                t.Compress(false);
            }
            catch (Exception e)
            {
                LogError("texture compress: " + t.name + " 压缩异常，已放过: " + e.Message);
                return false;
            }
            TextureFormat after = t.format;
            if (after == TextureFormat.DXT1 || after == TextureFormat.DXT5) return true;
            // 显卡不支持或纹理被判定不可压时 Compress 会什么都不做，保持原样即可。
            LogError("texture compress: " + t.name + " 没有变成 DXT（格式仍为 " + after + "），已放过");
            return false;
        }

        static void CountCompressed(Texture2D t, long raw, int bpp, int mipFactor)
        {
            _compressed++;
            _bytesBefore += raw * bpp * mipFactor / 3;
            _bytesAfter += raw * (t.format == TextureFormat.DXT1 ? 1 : 2) * mipFactor / 6;
        }

        // 缓存文件 = 32 字节小端头（magic "YTC1"、版本、宽、高、格式、mip 数、数据长度、Unity 版本哈希）+ DXT 原始数据。
        // 返回 1=缓存已应用；0=缓存无效（纹理未动，可安全走实时压缩）；-1=缓存有效但应用失败（纹理已尝试恢复，本次别再压）。
        static int TryApplyCache(Texture2D t, byte[] cache, int w, int h, TextureFormat origFormat, int origMip)
        {
            if (cache == null || cache.Length <= HeaderSize) return 0;
            if (cache[0] != (byte)'Y' || cache[1] != (byte)'T' || cache[2] != (byte)'C' || cache[3] != (byte)'1') return 0;
            int version = ReadInt(cache, 4);
            if (version != CacheVersion) return 0;
            int cw = ReadInt(cache, 8);
            int ch = ReadInt(cache, 12);
            int cf = ReadInt(cache, 16);
            int cmip = ReadInt(cache, 20);
            int dataLen = ReadInt(cache, 24);
            int unityHash = ReadInt(cache, 28);
            if (cw != w || ch != h || cmip != origMip) return 0;
            if (cf != (int)TextureFormat.DXT1 && cf != (int)TextureFormat.DXT5) return 0;
            if (unityHash != UnityVersionHash()) return 0;
            if (dataLen <= 0 || dataLen != cache.Length - HeaderSize) return 0;
            // 超过保护上限的缓存按无效处理（纹理未改动，调用方可回退实时压缩），避免为它分配超大载荷。
            if (dataLen > MaxCacheDataLen) return 0;
            TextureFormat fmt = (TextureFormat)cf;
            if (!SystemInfo.SupportsTextureFormat(fmt)) return 0;

            // Reinitialize 会清掉 CPU/GPU 像素数据，先留一份原始未压缩数据作为失败回退。
            byte[] backup = null;
            try { backup = t.GetRawTextureData(); }
            catch (Exception e)
            {
                LogError("texture compress: 读取原始纹理数据失败 " + t.name + ": " + e.Message);
                return -1;
            }
            if (backup == null || backup.Length <= 0) return -1;
            // 备份数据异常偏大时直接放过：此时纹理尚未 Reinitialize，调用方按失败处理，本次既不压缩也不写缓存。
            if (backup.Length > MaxCpuBytes)
            {
                LogError("texture compress: " + t.name + " 备份数据超过保护上限，已放过");
                return -1;
            }

            FilterMode fm = t.filterMode;
            TextureWrapMode wm = t.wrapMode;
            int aniso = t.anisoLevel;
            bool applied = false;
            try
            {
                if (t.Reinitialize(w, h, fmt, cmip > 1))
                {
                    t.filterMode = fm;
                    t.wrapMode = wm;
                    t.anisoLevel = aniso;
                    byte[] payload = new byte[dataLen];
                    Buffer.BlockCopy(cache, HeaderSize, payload, 0, dataLen);
                    // 载荷已拷贝进 payload，后面的原生调用期间不再需要 cache，提前断开引用缩短大数组存活期。
                    cache = null;
                    t.LoadRawTextureData(payload);
                    t.Apply(false, false);
                    applied = t.format == fmt && t.width == w && t.height == h;
                }
            }
            catch (Exception e)
            {
                LogError("texture compress: 应用缓存失败 " + t.name + ": " + e.Message);
            }
            if (applied) return 1;
            RecoverTextures(t, backup, w, h, origFormat, origMip, fm, wm, aniso);
            return -1;
        }

        // 应用缓存的任何一步失败时，Reinitialize 可能已经清掉了像素数据；用事先留好的原始数据把纹理恢复原样。
        // 恢复失败只记日志（调用方见 -1 会跳过这张纹理，既不能压也不能写缓存）。
        static bool RecoverTextures(Texture2D t, byte[] backup, int w, int h, TextureFormat origFormat, int origMip,
            FilterMode fm, TextureWrapMode wm, int aniso)
        {
            if (backup == null) return false;
            try
            {
                if (t.format != origFormat || t.width != w || t.height != h)
                {
                    if (!t.Reinitialize(w, h, origFormat, origMip > 1))
                    {
                        LogError("texture compress: " + t.name + " 恢复原格式失败（Reinitialize 返回 false）");
                        return false;
                    }
                }
                t.filterMode = fm;
                t.wrapMode = wm;
                t.anisoLevel = aniso;
                t.LoadRawTextureData(backup);
                t.Apply(false, false);
                return t.format == origFormat && t.width == w && t.height == h;
            }
            catch (Exception e)
            {
                LogError("texture compress: " + t.name + " 缓存失败后恢复异常: " + e.Message);
                return false;
            }
        }

        static bool TryWriteCache(Texture2D t, string cacheRel)
        {
            try
            {
                if (!t.isReadable) return false;
                byte[] payload = t.GetRawTextureData();
                if (payload == null || payload.Length <= 0)
                {
                    LogError("texture compress: " + t.name + " 取不到压缩原始数据，不写缓存");
                    return false;
                }
                // 压缩后载荷同样受缓存上限约束：超过时放弃写缓存，避免为它再分配一份 HeaderSize+载荷 的大数组。
                if (payload.Length > MaxCacheDataLen)
                {
                    LogError("texture compress: " + t.name + " 压缩数据 " + payload.Length + " B 超过缓存上限，不写缓存");
                    return false;
                }
                byte[] file = new byte[HeaderSize + payload.Length];
                file[0] = (byte)'Y';
                file[1] = (byte)'T';
                file[2] = (byte)'C';
                file[3] = (byte)'1';
                WriteInt(file, 4, CacheVersion);
                WriteInt(file, 8, t.width);
                WriteInt(file, 12, t.height);
                WriteInt(file, 16, (int)t.format);
                WriteInt(file, 20, t.mipmapCount);
                WriteInt(file, 24, payload.Length);
                WriteInt(file, 28, UnityVersionHash());
                Buffer.BlockCopy(payload, 0, file, HeaderSize, payload.Length);
                ModHelper.WriteModDataFileBytes(PerfDoctorMod.ModId, cacheRel, file);
                return true;
            }
            catch (Exception e)
            {
                LogError("texture compress: 写入缓存失败 " + cacheRel + ": " + e.Message);
                return false;
            }
        }

        // 只删「本次运行没用到」的旧缓存：本次压缩成功的纹理都已记入 _touched，
        // 因此换版本、删纹理、调大阈值（或不压缩）留下的孤儿文件会被清掉，未变项保持原样不重建。
        static void PruneCache()
        {
            if (_pruned) return;
            _pruned = true;
            try
            {
                List<string> files = ModHelper.ListModDataFiles(PerfDoctorMod.ModId);
                if (files == null) return;
                for (int i = 0; i < files.Count; i++)
                {
                    string rel = files[i];
                    if (rel == null) continue;
                    if (!rel.StartsWith(CacheDir, StringComparison.OrdinalIgnoreCase)) continue;
                    if (_touched.Contains(rel)) continue;
                    try
                    {
                        if (ModHelper.DeleteModDataFile(PerfDoctorMod.ModId, rel)) _cachePruned++;
                    }
                    catch (Exception e)
                    {
                        // 单个文件删不掉（被占用/权限）不拖累其余旧缓存清理。
                        LogError("texture compress: 删除旧缓存失败 " + rel + ": " + e.Message);
                    }
                }
            }
            catch (Exception e)
            {
                LogError("texture compress: 清理旧缓存失败: " + e.Message);
            }
        }

        static void Finish()
        {
            if (_finished) return;
            _finished = true;
            _queue = null;
            if (_scanOk && Config.TextureCompressCacheOn) PruneCache();
            string cacheInfo = "";
            if (Config.TextureCompressCacheOn)
            {
                cacheInfo = "；缓存命中 " + _cacheHits + " 张，写入 " + _cacheWrites + " 个，清理旧缓存 " + _cachePruned + " 个";
            }
            PerfDoctorMod.Log("texture compress: 已压 " + _compressed + " 张，这些纹理显存约 "
                + (_bytesBefore / 1048576) + " → " + (_bytesAfter / 1048576) + " MB（估算）；跳过 "
                + _skipped + " 张，失败 " + _failed + " 张" + cacheInfo);
        }

        // FNV-1a 64：源 PNG 字节与资源身份共同决定缓存文件名，防止不同模组同路径图片共用纹理数据。
        static ulong Hash64(byte[] data, string modId, string sourceRel, int width, int height, TextureFormat sourceFormat, int mipCount)
        {
            ulong h = 14695981039346656037UL;
            MixKeyString(ref h, modId);
            MixKeyString(ref h, sourceRel);
            MixKeyInt(ref h, width);
            MixKeyInt(ref h, height);
            MixKeyInt(ref h, (int)sourceFormat);
            MixKeyInt(ref h, mipCount);
            for (int i = 0; i < data.Length; i++)
            {
                h ^= data[i];
                h *= 1099511628211UL;
            }
            MixKeyInt(ref h, data.Length);
            return h;
        }

        static void MixKeyString(ref ulong h, string value)
        {
            string text = value ?? "";
            MixKeyInt(ref h, text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                h ^= unchecked((byte)text[i]);
                h *= 1099511628211UL;
                h ^= (byte)(text[i] >> 8);
                h *= 1099511628211UL;
            }
        }

        static void MixKeyInt(ref ulong h, int value)
        {
            h ^= unchecked((byte)value);
            h *= 1099511628211UL;
            h ^= unchecked((byte)(value >> 8));
            h *= 1099511628211UL;
            h ^= unchecked((byte)(value >> 16));
            h *= 1099511628211UL;
            h ^= unchecked((byte)(value >> 24));
            h *= 1099511628211UL;
        }

        // FNV-1a 32：Unity 版本号 → 缓存头里的兼容标记。
        static int UnityVersionHash()
        {
            string v = Application.unityVersion;
            if (v == null) v = "";
            uint h = 2166136261u;
            for (int i = 0; i < v.Length; i++)
            {
                h ^= (uint)v[i];
                h *= 16777619u;
            }
            return unchecked((int)h);
        }

        static void WriteInt(byte[] b, int offset, int v)
        {
            b[offset] = (byte)(v & 0xFF);
            b[offset + 1] = (byte)((v >> 8) & 0xFF);
            b[offset + 2] = (byte)((v >> 16) & 0xFF);
            b[offset + 3] = (byte)((v >> 24) & 0xFF);
        }

        static int ReadInt(byte[] b, int offset)
        {
            return b[offset] | (b[offset + 1] << 8) | (b[offset + 2] << 16) | (b[offset + 3] << 24);
        }

        static void LogError(string msg)
        {
            if (_loggedErrors >= 3) return;
            _loggedErrors++;
            PerfDoctorMod.Log(msg);
        }
    }
}
