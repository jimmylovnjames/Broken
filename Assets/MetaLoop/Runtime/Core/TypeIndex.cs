using System.Threading;

namespace MetaLoop.Core
{
    internal static class TypeIndexAllocator
    {
        internal static int Next;

        internal static int Allocate() => Interlocked.Increment(ref Next) - 1;
    }

    /// <summary>
    /// Assigns each closed generic type a dense integer at first use, so service resolution and
    /// event dispatch become an array index instead of a hash lookup.
    ///
    /// The JIT/AOT resolves <c>TypeIndex&lt;T&gt;.Value</c> to a static field load, which means
    /// <c>Resolve&lt;T&gt;()</c> and <c>Publish&lt;T&gt;()</c> allocate nothing and never touch a
    /// <c>Type</c> object or an <c>EqualityComparer</c>. IL2CPP handles this fine — each closed
    /// generic gets its own static storage.
    /// </summary>
    internal static class TypeIndex<T>
    {
        internal static readonly int Value = TypeIndexAllocator.Allocate();
    }
}
