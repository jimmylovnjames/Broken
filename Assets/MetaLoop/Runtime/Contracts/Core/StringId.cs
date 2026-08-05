using System;
using System.Runtime.CompilerServices;

namespace MetaLoop.Contracts.Core
{
    /// <summary>
    /// Interned 32-bit identifier used everywhere a string key would otherwise appear
    /// (biome names, archetype keys, faction ids, dialogue context keys).
    ///
    /// Why not just use string: every string comparison on the streaming/narrative path is a
    /// potential managed allocation and a cache miss. StringId is blittable, so it survives inside
    /// NativeArray/Job payloads and inside event structs without dragging the GC in.
    ///
    /// Debug names are retained ONLY in the editor and development builds.
    /// </summary>
    [Serializable]
    public readonly struct StringId : IEquatable<StringId>, IComparable<StringId>
    {
        public static readonly StringId None = default;

        public readonly int Value;

        public StringId(int value) => Value = value;

        public bool IsValid => Value != 0;

        /// <summary>FNV-1a 32-bit. Stable across runs, platforms and Unity versions.</summary>
        public static StringId FromString(string source)
        {
            if (string.IsNullOrEmpty(source)) return None;

            unchecked
            {
                const uint offsetBasis = 2166136261;
                const uint prime = 16777619;

                uint hash = offsetBasis;
                for (int i = 0; i < source.Length; i++)
                {
                    hash ^= source[i];
                    hash *= prime;
                }

                // 0 is reserved for None; nudge the (astronomically rare) collision.
                int value = (int)hash;
                if (value == 0) value = 1;

                StringIdNames.Record(value, source);
                return new StringId(value);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(StringId other) => Value == other.Value;

        public override bool Equals(object obj) => obj is StringId other && Equals(other);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int GetHashCode() => Value;

        public int CompareTo(StringId other) => Value.CompareTo(other.Value);

        public static bool operator ==(StringId a, StringId b) => a.Value == b.Value;
        public static bool operator !=(StringId a, StringId b) => a.Value != b.Value;

        public override string ToString() => StringIdNames.Describe(Value);
    }

    /// <summary>
    /// Reverse lookup for logs and inspectors. Compiled out of release builds entirely, so shipping
    /// code carries no string table and no dictionary.
    /// </summary>
    public static class StringIdNames
    {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
        private static readonly System.Collections.Generic.Dictionary<int, string> Names = new(512);
#endif

        [System.Diagnostics.Conditional("UNITY_EDITOR")]
        [System.Diagnostics.Conditional("DEVELOPMENT_BUILD")]
        public static void Record(int value, string name)
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            lock (Names)
            {
                if (Names.TryGetValue(value, out string existing))
                {
                    if (!string.Equals(existing, name, StringComparison.Ordinal))
                    {
                        UnityEngine.Debug.LogError(
                            $"[MetaLoop] StringId hash collision: '{existing}' and '{name}' both hash to {value}. " +
                            "Rename one of them.");
                    }
                    return;
                }

                Names[value] = name;
            }
#endif
        }

        public static string Describe(int value)
        {
            if (value == 0) return "StringId.None";
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            lock (Names)
            {
                if (Names.TryGetValue(value, out string name)) return name;
            }
#endif
            return "StringId(0x" + value.ToString("X8") + ")";
        }
    }
}
