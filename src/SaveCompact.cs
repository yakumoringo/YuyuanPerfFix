using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace PerfDoctor
{
    // 票 01：存档压缩的最小闭环（默认关）。
    //
    // 只做两件事，都在原版存档链上挂一次：
    //   写档 PlayerStore.WriteSlotFile（反编译 Assembly-CSharp.decompiled.cs:98412）
    //     前缀：把每段库存文本（mainInvJSON 等）换成 LOC2 压缩文本；
    //     后缀/终结器：写完把字段还原成原文，ES3 写出的内容不再依赖内存里的字段。
    //     逐段降级：某段编码失败只让该段留明文，其余段照常压缩（与 SaveOptimizer v3.4.0 的 Swap 一致）。
    //   读档 PlayerStore.DecodeSaveItem(string, GameInventory)（:98576）
    //     前缀：文本带 LOC2/LOC1 前缀才解包，其余原样放行；
    //     这段兜住原版自己的逐段调用（:98495-:98508）。
    //
    // 编码结果由 SaveCodec 自校验（Decode(Encode(json)) == json 才采用），
    // 所以压缩前后逐段解码完全一致；压缩档与原版档只差这些字符串的写法。
    // 段位表与 SaveOptimizer v3.4.0 的 WriteInventory.Names 对齐（12 段），
    // 运行时按 PlayerStore 实际拥有的字段装配：旧版游戏没有 dumpingGroundStashInvJSON 时
    // 只跳过该段，不再整项让位。
    internal static class SaveCompact
    {
        internal static bool Installed;
        internal static bool Absent;

        // 与 SaveOptimizer v3.4.0 的 WriteInventory.Names 逐项对齐（12 段，顺序一致）。
        static readonly string[] FieldNames =
        {
            "mainInvJSON",
            "backInvJSON",
            "hiddenInvJSON",
            "showcaseInvJSON",
            "soldInvJSON",
            "hirelingInvJSON",
            "vendingMachineInvJSON",
            "vendingFountainInvJSON",
            "trashcanInvJSON",
            "docInvJSON",
            "cassettePlayerInvJSON",
            "dumpingGroundStashInvJSON"
        };

        // 版本文案与判定用的段名：PlayerStore 没有该字段时（0.46D 及更早）只跳过这一段。
        const string StashField = "dumpingGroundStashInvJSON";

        static FieldInfo[] _fields;

        // 与实际装上的字段一一对应；缺失的段不占位，所以下标只能通过 _names 取名。
        static string[] _names;

        // 票 03：与社区存档压缩模组（SaveOptimizer）共存。判据是「同时激活」——对方补丁真的挂到写档方法上才算；
        // 只在模组目录里装着、未启用都照常压缩。每次写档重探，避免对方在本次游戏内后启用时漏判。
        static MethodInfo _writeMethod;
        static bool _yieldLogged;
        static bool _yielded;

        static bool ShouldYield()
        {
            if ((object)_writeMethod == null)
            {
                return false;
            }
            try
            {
                Patches info = Harmony.GetPatchInfo(_writeMethod);
                if (IsCommunityActive(info))
                {
                    _yielded = true;
                    if (!_yieldLogged)
                    {
                        _yieldLogged = true;
                        PerfDoctorMod.Log("save compact: 检测到社区存档压缩模组已激活（补丁已挂到写档方法），本能力让位");
                    }
                    return true;
                }
            }
            catch (Exception e)
            {
                Warn("共存探测异常，按未激活处理: " + e.GetType().Name + ": " + e.Message);
                return _yielded;
            }
            if (_yielded)
            {
                _yielded = false;
                PerfDoctorMod.Log("save compact: 社区存档压缩模组已不再挂写档方法，本能力恢复接管");
            }
            return false;
        }

        static bool IsCommunityActive(Patches info)
        {
            if (info == null)
            {
                return false;
            }
            return HasCommunity(info.Prefixes) || HasCommunity(info.Postfixes)
                || HasCommunity(info.Transpilers) || HasCommunity(info.Finalizers);
        }

        static bool HasCommunity(IEnumerable<Patch> patches)
        {
            if (patches == null)
            {
                return false;
            }
            foreach (Patch patch in patches)
            {
                if ((object)patch == null)
                {
                    continue;
                }
                if (patch.owner != null && patch.owner.StartsWith("SaveOptimizer.", StringComparison.Ordinal))
                {
                    return true;
                }
                MethodInfo m = patch.PatchMethod;
                if ((object)m != null && (object)m.DeclaringType != null
                    && string.Equals(m.DeclaringType.Assembly.GetName().Name, "SaveOptimizer", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        // 写档期暂存：只在这一个方法调用期间有效，Postfix 与 Finalizer 谁先到都能还原。
        static PlayerStore _store;
        static string[] _plain;
        static string[] _packed;

        // P0-1：只有读档解包确实装上之后，才允许写档压缩。
        // 否则一旦写档前缀把字段换成 LOC2、解包却没挂上，本机就打不开这份档。
        static bool _decoderInstalled;

        // P0-2/P0-3：本次会话解包出过结构不合法的文本（不是合法库存 JSON）。
        // 置位后本次会话不再往存档里写压缩文本，避免「解不开的档越写越多」。
        static bool _loadBroken;

        // 失败只报一次，避免每次存盘都刷同一行。
        static string _lastWarn;

        // 写档调用的所有权标记：只有真正接管字段的那次调用才能收尾。
        // Harmony 会把 Prefix 的 out 参数原样传给同一次调用的 Postfix/Finalizer；
        // 重入的那次拿到 Owned=false，收尾全部跳过，不会碰外层调用的 _store/_plain/_packed。
        internal sealed class WriteOwner
        {
            internal bool Owned;
        }

        internal static void Install(Harmony h)
        {
            try
            {
                MethodInfo write = AccessTools.Method(typeof(PlayerStore), "WriteSlotFile", Type.EmptyTypes);
                MethodInfo decode = AccessTools.Method(typeof(PlayerStore), "DecodeSaveItem",
                    new Type[] { typeof(string), typeof(GameInventory) });
                if ((object)write == null || (object)decode == null)
                {
                    Absent = true;
                    PerfDoctorMod.Log("save compact: 存档读写方法缺席，本项跳过");
                    return;
                }

                // 逐字段装配：只压 PlayerStore 真的有的段，缺段留明文，不再因一个字段缺席整项让位。
                List<FieldInfo> found = new List<FieldInfo>(FieldNames.Length);
                List<string> foundNames = new List<string>(FieldNames.Length);
                for (int i = 0; i < FieldNames.Length; i++)
                {
                    FieldInfo field = AccessTools.Field(typeof(PlayerStore), FieldNames[i]);
                    if ((object)field == null || field.FieldType != typeof(string))
                    {
                        if (string.Equals(FieldNames[i], StashField, StringComparison.Ordinal))
                        {
                            PerfDoctorMod.Log("save compact: 本版游戏没有 " + StashField + "（旧版正常），该段留明文");
                        }
                        else
                        {
                            PerfDoctorMod.Log("save compact: 库存字段缺席 " + FieldNames[i] + "（该段留明文，其余照压）");
                        }
                        continue;
                    }
                    found.Add(field);
                    foundNames.Add(FieldNames[i]);
                }
                if (found.Count == 0)
                {
                    Absent = true;
                    PerfDoctorMod.Log("save compact: 没有可压缩的库存字段，本项跳过");
                    return;
                }
                FieldInfo[] fields = found.ToArray();

                // H7：补丁方法只按名字查找（本类这几个方法名唯一，无重载）。
                MethodInfo pre = AccessTools.Method(typeof(SaveCompact), "WritePrefix");
                MethodInfo post = AccessTools.Method(typeof(SaveCompact), "WritePostfix");
                MethodInfo fin = AccessTools.Method(typeof(SaveCompact), "WriteFinalizer");
                MethodInfo decodePre = AccessTools.Method(typeof(SaveCompact), "DecodePrefix");
                MethodInfo preEarly = AccessTools.Method(typeof(SaveCompact), "EarlyRestorePrefix");
                if ((object)pre == null || (object)post == null || (object)fin == null
                    || (object)decodePre == null || (object)preEarly == null)
                {
                    Absent = true;
                    PerfDoctorMod.Log("save compact: 补丁方法缺席，本项跳过");
                    return;
                }

                _fields = fields;
                _names = foundNames.ToArray();
                _writeMethod = write;

                // P0-1：先挂读档解包，确认装上之后才挂写档压缩。
                // 反过来的安装顺序会让「只装上写、没装上解」的档在本机永久解不回来。
                h.Patch(decode, prefix: new HarmonyMethod(decodePre));
                _decoderInstalled = true;

                // 票 02：读档早期整体还原，赶在第三方读档期处理器之前。
                // ModHook 是 public 类、方法 internal，只能按名字取；签名一变这里拿到 null，
                // 必须显性告警而不是静默跳过。
                MethodInfo early = AccessTools.Method(typeof(ModHook), "FireOnGameLoadedEarly", Type.EmptyTypes);
                if ((object)early == null)
                {
                    PerfDoctorMod.Log("save compact: 读档早期钩子 ModHook.FireOnGameLoadedEarly 缺席（签名可能已变），早还原跳过；按段解码仍生效");
                }
                else
                {
                    HarmonyMethod earlyPre = new HarmonyMethod(preEarly);
                    earlyPre.priority = Priority.High;
                    h.Patch(early, prefix: earlyPre);
                }

                // P0-1：解包与早还原都挂好之后，最后才挂写档压缩。
                // 排序：WriteSlotFile 上还有第三方模组的 Prefix（DSB 的保存隔离、势力声望的
                // 官方物品存档），它们在写档前用 JsonUtility.FromJson 读库存字段。我们若按默认
                // Normal 先跑，字段已被换成 LOC2 文本，第三方解析失败就会把整次写档带崩
                // （2026-12-10 Player.log：JSON parse error: Invalid value.）。
                // Harmony 语义（v3 文档）：所有 patch 类型都是 priority 高者先执行。
                // 第三方（DSB 保存隔离、FactionRep 官方物品存档）用显式 [HarmonyPriority(0)]，
                // 比 Priority.Low(300) 还低；本补丁 Prefix 必须用负数才能排到它们之后，
                // 让它们先读到明文。Postfix/Finalizer 用 High，最先还原明文。
                // 注意不能用 -1：Harmony 把 -1 当「未设置」哨兵，Patch 构造器会改写成 400
                // （0Harmony.dll Patch..ctor：priority == -1 ? 400 : priority），照样排到 0 前面。
                // 这里用 -100，PriorityComparer 按降序排，-100 在 0 之后。
                HarmonyMethod writePre = new HarmonyMethod(pre);
                writePre.priority = -100;
                HarmonyMethod writePost = new HarmonyMethod(post);
                writePost.priority = Priority.High;
                HarmonyMethod writeFin = new HarmonyMethod(fin);
                writeFin.priority = Priority.High;
                h.Patch(write,
                    prefix: writePre,
                    postfix: writePost,
                    finalizer: writeFin);
                Installed = true;
                PerfDoctorMod.Log("save compact: 已挂 WriteSlotFile（写档打包/还原）与 DecodeSaveItem（读档解包），段数 " + fields.Length);
            }
            catch (Exception e)
            {
                Absent = true;
                PerfDoctorMod.Log("save compact: 安装失败 " + e.GetType().Name + ": " + e.Message);
            }
        }

        // 读档早期（ModHook.FireOnGameLoadedEarly，原版 :98479）：把已压缩的段逐段还原成明文，
        // 供第三方读档期处理器使用。与 DecodeSaveItem 前缀共用 SaveCodec.Decode，两层幂等。
        // 未压缩档逐段只做一次前缀判断；正常路径零日志。
        static void EarlyRestorePrefix()
        {
            if (_fields == null || !PlayerStore.HasInstance)
            {
                return;
            }
            PlayerStore store = PlayerStore.Instance;
            try
            {
                for (int i = 0; i < _fields.Length; i++)
                {
                    string text = (string)_fields[i].GetValue(store);
                    if (!SaveCodec.IsCompact(text))
                    {
                        continue;
                    }
                    try
                    {
                        string decoded = SaveCodec.Decode(text);
                        // P0-3：解出来的必须仍是合法库存 JSON，否则保留压缩原文本。
                        // 结构不自洽的文本一旦写回字段，读档整体就崩在这段。
                        if (!SaveCodec.IsValidInventoryJson(decoded))
                        {
                            _loadBroken = true;
                            PerfDoctorMod.Log("save compact: 读档早期解包结果不是合法库存 JSON，字段 "
                                + NameAt(i) + " 保留压缩文本");
                            continue;
                        }
                        _fields[i].SetValue(store, decoded);
                    }
                    catch (Exception e)
                    {
                        PerfDoctorMod.Log("save compact: 读档早期还原失败，字段 " + NameAt(i)
                            + " " + e.GetType().Name + ": " + e.Message);
                    }
                }
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("save compact: 读档早期还原出错 " + e.GetType().Name + ": " + e.Message);
            }
        }

        // 写档前：逐段编码，成功的段整批换字段、失败的段留明文；
        // 一段都没成功就完全不碰字段（等于原版行为）。
        static bool WritePrefix(PlayerStore __instance, out WriteOwner __state)
        {
            // 每次调用先给一个「不接管」的默认标记：下面任何提前 return 的分支，
            // 其 Postfix/Finalizer 都会看到 Owned=false 而跳过收尾。
            __state = new WriteOwner();
            // P1-6：上一次写档的字段还没还原就又被调进来（重入），跳过本次压缩，
            // 否则 _plain/_packed 会被覆盖，真正写出去的文本再也还原不回来。
            // 必须放在清零之前判断，否则 _store 永远是 null。
            if (_store != null)
            {
                Warn("写档重入，本次跳过压缩");
                return true;
            }
            _store = null;
            _plain = null;
            _packed = null;
            if ((object)__instance == null || _fields == null || _names == null)
            {
                return true;
            }
            // P0-1：解包没装上就不写压缩文本。P0-2/3：本次会话解包出过坏文本，
            // 说明盘上这份格式本机读不回来，停止继续往档里写压缩文本。
            if (!_decoderInstalled || _loadBroken)
            {
                return true;
            }
            if (!Config.SaveCompressOn)
            {
                return true;
            }
            if (ShouldYield())
            {
                return true;
            }
            try
            {
                // 段数/形状变化时缓存自动重建；每段一个槽位，内存上限固定。
                SaveCompactCache.Ensure(_fields.Length);
                string[] plain = new string[_fields.Length];
                string[] packed = new string[_fields.Length];
                int packedCount = 0;
                int cacheHits = 0;
                long rawChars = 0;
                long packedChars = 0;
                for (int i = 0; i < _fields.Length; i++)
                {
                    string text = (string)_fields[i].GetValue(__instance);
                    plain[i] = text;
                    if (string.IsNullOrEmpty(text))
                    {
                        continue;
                    }
                    if (SaveCodec.IsCompact(text))
                    {
                        // 字段里已经是本补丁的压缩串：上一次写档的回滚没成功。
                        // 混合写出的档虽然逐段可解，但没有必要冒这个险，整次放弃压缩。
                        Warn("字段 " + NameAt(i) + " 残留压缩串，本次放弃压缩");
                        return true;
                    }
                    // 写侧也用读侧同一套结构校验：这保证「写出去的每一段，重载时都过得了
                    // DecodePrefix 的 IsValidInventoryJson」，堵住写档成功但重载失败的路径。
                    if (!SaveCodec.IsValidInventoryJson(text))
                    {
                        Warn("字段 " + NameAt(i) + " 明文未通过库存 JSON 结构校验，该段留明文");
                        continue;
                    }
                    string encoded;
                    ulong hash = SaveCompactCache.HashText(text);
                    // 只有「段下标 + 内容哈希 + 编解码版本」都对上且全文 Ordinal 相等才复用；
                    // 任何疑点（哈希碰撞、缓存异常、内容变化）都退回原始 Encode 路径。
                    if (SaveCompactCache.TryGet(i, text, hash, out encoded)
                        && SaveCodec.IsCompact(encoded))
                    {
                        cacheHits++;
                    }
                    else
                    {
                        if (encoded != null)
                        {
                            SaveCompactCache.Remove(i);
                        }
                        try
                        {
                            encoded = SaveCodec.Encode(text);
                        }
                        catch (Exception e)
                        {
                            Warn("字段 " + NameAt(i) + " 编码异常，该段留明文: " + e.GetType().Name + ": " + e.Message);
                            continue;
                        }
                        if (!SaveCodec.IsCompact(encoded))
                        {
                            Warn("字段 " + NameAt(i) + " 无法压缩，该段留明文");
                            continue;
                        }
                        SaveCompactCache.Put(i, text, hash, encoded);
                    }
                    packed[i] = encoded;
                    packedCount++;
                    rawChars += text.Length;
                    packedChars += encoded.Length;
                }
                if (packedCount == 0)
                {
                    return true;
                }
                _store = __instance;
                _plain = plain;
                _packed = packed;
                // 从这里开始本次调用才算「接管了字段」，Postfix/Finalizer 才允许收尾。
                __state.Owned = true;
                for (int i = 0; i < packed.Length; i++)
                {
                    if (packed[i] == null)
                    {
                        continue;
                    }
                    _fields[i].SetValue(__instance, packed[i]);
                }
                PerfDoctorMod.Log("save compact: 写档压缩 " + packedCount + "/" + _fields.Length
                    + " 段（缓存命中 " + cacheHits + "） " + rawChars + " -> " + packedChars + " 字符");
                return true;
            }
            catch (Exception e)
            {
                Restore(true);
                Warn("写档压缩异常，已回滚明文: " + e.GetType().Name + ": " + e.Message);
                return true;
            }
        }

        static void WritePostfix(WriteOwner __state)
        {
            // 只有接管了字段的那次调用才收尾；重入调用的 Postfix 不许还原外层的字段。
            if (__state == null || !__state.Owned)
            {
                return;
            }
            // 先恢复一次，保持写档后的字段语义；状态不丢，交给低优先级终结器复查残留。
            Restore(false);
        }

        // Priority.High：最先收尾，赶在第三方 Postfix 之前把字段还原成明文。
        // 若对方把我们写下的压缩值当成自己的 originals 写回字段，这里还能再纠正成明文。
        [HarmonyPriority(Priority.High)]
        static Exception WriteFinalizer(Exception __exception, WriteOwner __state)
        {
            if (__state != null && __state.Owned)
            {
                Restore(true);
            }
            return __exception;
        }

        // 把字段写回原文；Postfix 与 Finalizer 都会调，所以必须幂等。
        // 只还原「当前值仍是本次写入的压缩文本」的段：若第三方补丁（读档投影等）已经改过该字段，
        // 交给它自己的 Finalizer 还原，避免把投影文本或别人的值覆盖掉。
        // final=false 时保留状态给后续终结器，final=true 时清空。
        static void Restore(bool final)
        {
            PlayerStore store = _store;
            string[] plain = _plain;
            string[] packed = _packed;
            if ((object)store == null || plain == null || packed == null || _fields == null)
            {
                if (final)
                {
                    _store = null;
                    _plain = null;
                    _packed = null;
                }
                return;
            }
            try
            {
                int count = plain.Length < _fields.Length ? plain.Length : _fields.Length;
                int skipped = 0;
                for (int i = 0; i < count; i++)
                {
                    if (packed[i] == null)
                    {
                        continue;
                    }
                    string current = (string)_fields[i].GetValue(store);
                    // P1-5：按引用比较。只有字段仍指向我们写进去的那个压缩串对象时才还原；
                    // 游戏或别的补丁只要重新赋过值（哪怕内容恰好相等），就说明已有人接管，别再覆盖。
                    if (!ReferenceEquals(current, packed[i]))
                    {
                        // Postfix 已经还原过一次时 current 就是 plain[i]，不算「被别的补丁改写」。
                        if (!ReferenceEquals(current, plain[i]))
                        {
                            skipped++;
                        }
                        continue;
                    }
                    _fields[i].SetValue(store, plain[i]);
                }
                if (skipped > 0 && final)
                {
                    PerfDoctorMod.Log("save compact: 有 " + skipped + " 段在写档期被其它补丁改写，交给它自行还原");
                }
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("save compact: 字段还原失败 " + e.GetType().Name + ": " + e.Message);
            }
            // final=true 是最后一次收尾：成功、跳过、异常都必须清状态，
            // 否则下一次写档会命中 _store != null 的重入分支，压缩功能静默失效。
            if (final)
            {
                _store = null;
                _plain = null;
                _packed = null;
            }
        }

        // 读档：只有带压缩前缀的文本才解包，明文原样放行（开关关着也照样解，兼容旧压缩档）。
        static bool DecodePrefix(ref string JSON, GameInventory gameInventory, PlayerStore __instance)
        {
            try
            {
                if (string.IsNullOrEmpty(JSON) || !SaveCodec.IsCompact(JSON))
                {
                    return true;
                }
                string decoded = SaveCodec.Decode(JSON);
                // P0-3：解包结果必须是结构合法的库存 JSON。不是的话保留原文本并停止本会话写压缩，
                // 让问题停在「读不出来」而不是被写回字段、连带其他段一起坏掉。
                if (!SaveCodec.IsValidInventoryJson(decoded))
                {
                    _loadBroken = true;
                    PerfDoctorMod.Log("save compact: 解包结果不是合法库存 JSON，保留原文本并停止本次会话写压缩 字段="
                        + FieldNameOf(__instance, JSON));
                    return true;
                }
                JSON = decoded;
            }
                catch (Exception e)
            {
                // P0：解包抛异常同样视为「这份压缩格式本机读不回来」，必须停写压缩，
                // 否则下一次存档会把已经解不开的文本原样写回，读档直接卡死。
                _loadBroken = true;
                PerfDoctorMod.Log("save compact: 解包失败 字段=" + FieldNameOf(__instance, JSON)
                    + " " + e.GetType().Name + ": " + e.Message);
            }
            return true;
        }

        static string NameAt(int i)
        {
            if (_names == null || i < 0 || i >= _names.Length)
            {
                return "(unknown)";
            }
            return _names[i];
        }

        static string FieldNameOf(PlayerStore store, string json)
        {
            if ((object)store == null || _fields == null)
            {
                return "(unknown)";
            }
            try
            {
                for (int i = 0; i < _fields.Length; i++)
                {
                    if ((string)_fields[i].GetValue(store) == json)
                    {
                        return NameAt(i);
                    }
                }
            }
            catch (Exception e)
            {
                PerfDoctorMod.Log("save compact: 字段名定位失败 " + e.GetType().Name + ": " + e.Message);
            }
            return "(unknown)";
        }

        static void Warn(string msg)
        {
            if (string.Equals(msg, _lastWarn, StringComparison.Ordinal))
            {
                return;
            }
            _lastWarn = msg;
            PerfDoctorMod.Log("save compact: " + msg);
        }
    }
}
