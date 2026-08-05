using System;
using System.Collections.Generic;
using MetaLoop.Contracts.Core;
using UnityEngine;

namespace MetaLoop.Core
{
    /// <summary>
    /// Pushes services into a runtime-spawned hierarchy.
    ///
    /// This is the other half of the singleton-free design. Scene objects are injected once by the
    /// composition root; objects created later have to be injected by whoever created them, because
    /// there is deliberately no global for a new object to reach into. A spawner that forgets is a
    /// spawner whose components silently never receive their dependencies — the level constructor
    /// spawning an <c>AiAgentBehaviour</c> that then never registers with the tick scheduler is
    /// exactly that failure, and it produces no error, just an NPC that stands still.
    /// </summary>
    public static class ServiceInjection
    {
        private static readonly List<MonoBehaviour> SharedBuffer = new List<MonoBehaviour>(32);

        /// <summary>
        /// Injects every <see cref="IServiceConsumer"/> under <paramref name="root"/>, including
        /// inactive children. Returns how many were injected.
        ///
        /// Uses a shared buffer, so it allocates nothing per spawn — this runs on the streaming
        /// path, once per spawned archetype.
        /// </summary>
        public static int Inject(GameObject root, IServiceResolver services)
        {
            if (root == null) return 0;
            if (services == null) throw new ArgumentNullException(nameof(services));

            // Reentrancy guard: OnServicesReady may itself spawn and inject. Take a private buffer
            // in that case rather than corrupting the outer walk.
            List<MonoBehaviour> buffer = SharedBuffer.Count == 0 ? SharedBuffer : new List<MonoBehaviour>(8);

            root.GetComponentsInChildren(true, buffer);

            int injected = 0;
            for (int i = 0; i < buffer.Count; i++)
            {
                if (!(buffer[i] is IServiceConsumer consumer)) continue;

                try
                {
                    consumer.OnServicesReady(services);
                    injected++;
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[MetaLoop] Injection threw on '{buffer[i].GetType().Name}'.", buffer[i]);
                    Debug.LogException(ex, buffer[i]);
                }
            }

            buffer.Clear();
            return injected;
        }
    }
}
