using System.Runtime.CompilerServices;

// ChunkIndexMap is an implementation detail of the streamer and stays internal — but it is also the
// data structure most worth testing directly, since a probe/rehash bug corrupts the resident-chunk
// index silently rather than throwing.
[assembly: InternalsVisibleTo("MetaLoop.Tests.EditMode")]
