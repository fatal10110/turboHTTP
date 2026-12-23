using System;
using TurboHTTP.Transport.Internal;

namespace TurboHTTP.Transport.Http2
{
    /// <summary>
    /// HPACK dynamic header table. RFC 7541 Sections 2.3.2, 2.3.3, 4.1–4.4.
    /// FIFO cache bounded by byte size. Index 62 is the newest entry.
    /// NOT thread-safe — each encoder/decoder owns its own instance.
    /// </summary>
    internal class HpackDynamicTable
    {
        private readonly struct Entry
        {
            public readonly string Name;
            public readonly string Value;
            public readonly int Size;

            public Entry(string name, string value, int size)
            {
                Name = name;
                Value = value;
                Size = size;
            }
        }

        private const int InitialCapacity = 16;

        // Ring buffer: _head is the newest entry, older ones follow it, wrapping at the end. The length is a
        // power of two and doubles only when full, so _maxSize bounds it (an entry takes 32 octets or more).
        // Slots outside the live range are cleared, so an evicted header is not kept alive.
        private Entry[] _entries = Array.Empty<Entry>();
        private int _head;
        private int _count;
        private int _maxSize;
        private int _currentSize;

        public int MaxSize => _maxSize;
        public int CurrentSize => _currentSize;
        public int Count => _count;

        public HpackDynamicTable(int maxSize = 4096)
        {
            _maxSize = maxSize;
        }

        /// <summary>
        /// RFC 7541 Section 4.1: entry size = octet length of name + octet length of value + 32.
        /// Uses Latin-1 byte count (not string char count) to handle any multi-byte edge cases.
        /// </summary>
        private static int EntrySize(string name, string value)
        {
            return EncodingHelper.Latin1.GetByteCount(name)
                 + EncodingHelper.Latin1.GetByteCount(value)
                 + 32;
        }

        /// <summary>
        /// Add a header to the dynamic table. Evicts oldest entries if needed.
        /// If the entry is larger than maxSize, the table is cleared and the entry is NOT added.
        /// RFC 7541 Section 4.4.
        /// </summary>
        public void Add(string name, string value)
        {
            int entrySize = EntrySize(name, value);

            if (entrySize > _maxSize)
            {
                EvictTo(0);
                return;
            }

            EvictTo(_maxSize - entrySize);

            if (_count == _entries.Length)
                Grow();

            _head = (_head - 1) & (_entries.Length - 1);
            _entries[_head] = new Entry(name, value, entrySize);
            _count++;
            _currentSize += entrySize;
        }

        /// <summary>
        /// Get a header by HPACK index (1-based). Indices 1–61 are static table,
        /// 62+ are dynamic table (62 = newest).
        /// </summary>
        public (string Name, string Value) Get(int index)
        {
            if (index < 1)
                throw new HpackDecodingException("Invalid HPACK index 0");

            if (index <= HpackStaticTable.Length)
                return HpackStaticTable.Get(index);

            int dynamicIndex = index - HpackStaticTable.Length - 1;
            if (dynamicIndex >= _count)
                throw new HpackDecodingException(
                    $"HPACK index {index} out of range (dynamic table has {_count} entries)");

            ref readonly var entry = ref EntryAt(dynamicIndex);
            return (entry.Name, entry.Value);
        }

        /// <summary>
        /// Search static + dynamic tables for a matching header.
        /// Returns FullMatch if both name and value match, NameMatch if only name matches.
        /// Prefers static table FullMatch over dynamic table NameMatch.
        /// The dynamic scan is linear; the encoder's table is capped (HpackEncoder.DefaultLocalTableSizeCap,
        /// 4096 octets, at most 128 entries of 32+ octets), which bounds it whatever the peer advertises.
        /// </summary>
        public (int Index, HpackMatchType Match) FindMatch(string name, string value)
        {
            var (staticIndex, staticMatch) = HpackStaticTable.FindMatch(name, value);
            if (staticMatch == HpackMatchType.FullMatch)
                return (staticIndex, HpackMatchType.FullMatch);

            int nameMatchIndex = staticIndex;
            HpackMatchType bestMatch = staticMatch;

            for (int i = 0; i < _count; i++)
            {
                ref readonly var entry = ref EntryAt(i);
                if (string.Equals(entry.Name, name, StringComparison.Ordinal))
                {
                    if (string.Equals(entry.Value, value, StringComparison.Ordinal))
                        return (i + HpackStaticTable.Length + 1, HpackMatchType.FullMatch);

                    if (bestMatch == HpackMatchType.None)
                    {
                        nameMatchIndex = i + HpackStaticTable.Length + 1;
                        bestMatch = HpackMatchType.NameMatch;
                    }
                }
            }

            return (nameMatchIndex, bestMatch);
        }

        /// <summary>
        /// Update the maximum table size. Evicts entries that no longer fit.
        /// Setting to 0 clears the table entirely.
        /// </summary>
        public void SetMaxSize(int newMaxSize)
        {
            _maxSize = newMaxSize;
            EvictTo(newMaxSize);
        }

        // Evicts the oldest entries until the table holds at most size octets. RFC 7541 Sections 4.3, 4.4.
        private void EvictTo(int size)
        {
            while (_currentSize > size && _count > 0)
            {
                _count--;
                ref var oldest = ref EntryAt(_count);
                _currentSize -= oldest.Size;
                oldest = default;
            }
        }

        // 0 = newest.
        private ref Entry EntryAt(int index) => ref _entries[(_head + index) & (_entries.Length - 1)];

        private void Grow()
        {
            var grown = new Entry[Math.Max(InitialCapacity, _entries.Length * 2)];
            for (int i = 0; i < _count; i++)
                grown[i] = EntryAt(i);

            _entries = grown;
            _head = 0;
        }
    }
}
