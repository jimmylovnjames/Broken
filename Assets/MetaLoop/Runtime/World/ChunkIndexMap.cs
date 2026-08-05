using System;

namespace MetaLoop.World
{
    /// <summary>
    /// Open-addressed <c>long -&gt; int</c> map for the streamer's resident-chunk index.
    ///
    /// Why not Dictionary&lt;long,int&gt;: a Dictionary lookup is allocation-free but goes through
    /// <c>EqualityComparer&lt;long&gt;.Default</c>, which under IL2CPP is a virtual call per probe
    /// and defeats inlining. This map is two flat arrays with an inlined comparison — it is queried
    /// once per candidate chunk per frame, which at radius 6 is ~170 probes/frame before you count
    /// unload checks.
    ///
    /// Not thread-safe by design. The streamer touches it only from the main thread.
    /// </summary>
    internal sealed class ChunkIndexMap
    {
        private const int EmptySlot = -1;
        private const int TombstoneSlot = -2;

        private long[] _keys;
        private int[] _values;
        private int _count;
        private int _tombstones;
        private int _mask;

        internal ChunkIndexMap(int minimumCapacity = 256)
        {
            int capacity = NextPowerOfTwo(Math.Max(16, minimumCapacity));
            _keys = new long[capacity];
            _values = new int[capacity];
            _mask = capacity - 1;

            for (int i = 0; i < capacity; i++) _values[i] = EmptySlot;
        }

        internal int Count => _count;

        internal bool TryGetValue(long key, out int value)
        {
            int slot = (int)(Mix(key) & (uint)_mask);

            for (int probe = 0; probe <= _mask; probe++)
            {
                int state = _values[slot];

                if (state == EmptySlot)
                {
                    value = 0;
                    return false;
                }

                if (state != TombstoneSlot && _keys[slot] == key)
                {
                    value = state;
                    return true;
                }

                slot = (slot + 1) & _mask;
            }

            value = 0;
            return false;
        }

        internal bool ContainsKey(long key) => TryGetValue(key, out _);

        internal void Set(long key, int value)
        {
            if (value < 0) throw new ArgumentOutOfRangeException(nameof(value), "Values must be non-negative.");

            // Grow before insert, not after: a full table would spin forever in the probe loop.
            if ((_count + _tombstones + 1) * 10 >= _keys.Length * 7) Rehash();

            int slot = (int)(Mix(key) & (uint)_mask);
            int firstTombstone = -1;

            for (int probe = 0; probe <= _mask; probe++)
            {
                int state = _values[slot];

                if (state == EmptySlot)
                {
                    int target = firstTombstone >= 0 ? firstTombstone : slot;
                    if (firstTombstone >= 0) _tombstones--;

                    _keys[target] = key;
                    _values[target] = value;
                    _count++;
                    return;
                }

                if (state == TombstoneSlot)
                {
                    if (firstTombstone < 0) firstTombstone = slot;
                }
                else if (_keys[slot] == key)
                {
                    _values[slot] = value;   // overwrite, count unchanged
                    return;
                }

                slot = (slot + 1) & _mask;
            }

            throw new InvalidOperationException("[MetaLoop] ChunkIndexMap probe overflow — table invariant broken.");
        }

        internal bool Remove(long key)
        {
            int slot = (int)(Mix(key) & (uint)_mask);

            for (int probe = 0; probe <= _mask; probe++)
            {
                int state = _values[slot];
                if (state == EmptySlot) return false;

                if (state != TombstoneSlot && _keys[slot] == key)
                {
                    _values[slot] = TombstoneSlot;
                    _keys[slot] = 0;
                    _count--;
                    _tombstones++;
                    return true;
                }

                slot = (slot + 1) & _mask;
            }

            return false;
        }

        internal void Clear()
        {
            Array.Clear(_keys, 0, _keys.Length);
            for (int i = 0; i < _values.Length; i++) _values[i] = EmptySlot;
            _count = 0;
            _tombstones = 0;
        }

        private void Rehash()
        {
            // Only grow when live entries actually justify it; otherwise just sweep tombstones.
            int capacity = _count * 10 >= _keys.Length * 4 ? _keys.Length * 2 : _keys.Length;

            long[] oldKeys = _keys;
            int[] oldValues = _values;

            _keys = new long[capacity];
            _values = new int[capacity];
            _mask = capacity - 1;
            for (int i = 0; i < capacity; i++) _values[i] = EmptySlot;

            _count = 0;
            _tombstones = 0;

            for (int i = 0; i < oldValues.Length; i++)
            {
                int state = oldValues[i];
                if (state >= 0) Set(oldKeys[i], state);
            }
        }

        /// <summary>
        /// Chunk keys are two small signed ints packed together, so the low bits are highly
        /// correlated. A finalizer mix is required or the table degenerates into linear scans.
        /// </summary>
        private static uint Mix(long key)
        {
            unchecked
            {
                ulong x = (ulong)key;
                x ^= x >> 33;
                x *= 0xff51afd7ed558ccdUL;
                x ^= x >> 33;
                x *= 0xc4ceb9fe1a85ec53UL;
                x ^= x >> 33;
                return (uint)x;
            }
        }

        private static int NextPowerOfTwo(int value)
        {
            int result = 1;
            while (result < value) result <<= 1;
            return result;
        }
    }
}
