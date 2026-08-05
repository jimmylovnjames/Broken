namespace MetaLoop.Contracts.Core
{
    /// <summary>
    /// Implemented by components that carry state across a pool round trip.
    ///
    /// Pooling is invisible to gameplay code right up until it is not: a recycled instance keeps
    /// every field it had in its previous life. A patrol origin, an opened-loot flag, a
    /// triggered-once volume, a cooldown timer — each of those silently reappears in a different
    /// chunk, hundreds of metres away, and reads as a physics or AI bug rather than a pooling one.
    ///
    /// Both pools call this on the way OUT of the pool rather than on the way in, so an instance is
    /// reset against the state it is about to be reused in, not the state it just left.
    /// </summary>
    public interface IPoolResettable
    {
        void ResetForReuse();
    }
}
