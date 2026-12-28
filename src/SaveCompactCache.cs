using System;

namespace PerfDoctor
{
    // 写档压缩的逐段结果缓存（纯内存，不读文件、不用 System.IO）。
    //
    // 目的：同一段库存文本在连续存档间没有变化时，省掉 SaveCodec.Encode 的整段
    // 解析 + 自校验（Decode(Encode(json)) == json），直接复用上一次的压缩串。
    //
    // 键：段下标 + 内容哈希 + 编解码版本。哈希只负责初筛，命中后还必须按 Ordinal
    // 全文比对；任何不一致（哈希碰撞、段序变化、缓存损坏）一律按未命中处理，
    // 调用方退回 SaveCodec.Encode 原路径，绝不拿错内容。
    //
    // 每段只保留 1 个槽位，数量等于 SaveCompact 实际装配的库存段数（当前 12 段），
    // 内存上限固定；段数/形状变化时 Ensure 直接清空重建。
    internal static class SaveCompactCache
    {
        // 与 SaveCodec.Encode 的语义绑定；编码格式或算法变化时必须递增，旧缓存自然失效。
        internal const int CodecVersion = 1;

        internal struct Entry
        {
            internal int Version;
            internal ulong Hash;
            internal string Plain;
            internal string Encoded;
        }

        static Entry[] _slots;

        // 段数（或字段形状）变化时重建，不沿用旧槽位。
        internal static void Ensure(int count)
        {
            if (count < 0)
            {
                count = 0;
            }
            if (_slots == null || _slots.Length != count)
            {
                _slots = new Entry[count];
            }
        }

        internal static void Clear()
        {
            _slots = null;
        }

        // 确定性内容哈希（FNV-1a 64 位），不依赖 string.GetHashCode（跨进程不稳定）。
        internal static ulong HashText(string text)
        {
            ulong hash = 14695981039346656037UL;
            for (int i = 0; i < text.Length; i++)
            {
                hash ^= text[i];
                hash *= 1099511628211UL;
            }
            return hash;
        }

        internal static bool TryGet(int index, string plain, ulong hash, out string encoded)
        {
            encoded = null;
            if (plain == null || _slots == null || index < 0 || index >= _slots.Length)
            {
                return false;
            }
            Entry entry = _slots[index];
            if (entry.Encoded == null || entry.Version != CodecVersion || entry.Hash != hash)
            {
                return false;
            }
            // 哈希碰撞或内容已变：按未命中处理，交给调用方重新编码。
            if (!string.Equals(entry.Plain, plain, StringComparison.Ordinal))
            {
                return false;
            }
            encoded = entry.Encoded;
            return true;
        }

        internal static void Put(int index, string plain, ulong hash, string encoded)
        {
            if (plain == null || encoded == null || _slots == null || index < 0 || index >= _slots.Length)
            {
                return;
            }
            _slots[index].Version = CodecVersion;
            _slots[index].Hash = hash;
            _slots[index].Plain = plain;
            _slots[index].Encoded = encoded;
        }

        internal static void Remove(int index)
        {
            if (_slots == null || index < 0 || index >= _slots.Length)
            {
                return;
            }
            _slots[index] = new Entry();
        }
    }
}
