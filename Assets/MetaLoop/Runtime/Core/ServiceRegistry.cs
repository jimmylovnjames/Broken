using System;
using System.Collections.Generic;
using MetaLoop.Contracts.Core;
using UnityEngine;

namespace MetaLoop.Core
{
    /// <summary>
    /// Singleton-free service locator.
    ///
    /// There is no static instance and no <c>Current</c> property anywhere in MetaLoop. A registry
    /// is created by the composition root, handed to systems at Initialize time, and pushed into
    /// scene components via <see cref="IServiceConsumer"/>. Consequences that were the point:
    ///   * two registries can coexist (play mode + a test fixture, or a split-screen server harness),
    ///   * nothing survives a scene unload by accident,
    ///   * every dependency of every system is visible at the single call site that builds it.
    ///
    /// Resolution is an array index (see <see cref="TypeIndex{T}"/>), so it is allocation-free and
    /// safe to call per-frame — though systems are still expected to cache in Initialize.
    /// </summary>
    public sealed class ServiceRegistry : IServiceRegistry, IDisposable
    {
        private object[] _byIndex = new object[64];

        /// <summary>Registration order, so shutdown can run in exact reverse.</summary>
        private readonly List<object> _ordered = new List<object>(32);
        private readonly List<Type> _orderedContracts = new List<Type>(32);

        private bool _disposed;

        public int Count => _ordered.Count;

        public void Register<T>(T service) where T : class
        {
            if (service == null) throw new ArgumentNullException(nameof(service));
            ThrowIfDisposed();

            int index = TypeIndex<T>.Value;
            EnsureCapacity(index);

            if (_byIndex[index] != null)
            {
                // Silent replacement is the classic source of "two live copies of a system, one of
                // which nobody ticks". Make it loud instead.
                throw new InvalidOperationException(
                    $"[MetaLoop] Contract '{typeof(T).FullName}' is already registered to " +
                    $"'{_byIndex[index].GetType().Name}'. Unregister first if replacement is intended.");
            }

            _byIndex[index] = service;
            _ordered.Add(service);
            _orderedContracts.Add(typeof(T));
        }

        public bool Unregister<T>() where T : class
        {
            int index = TypeIndex<T>.Value;
            if (index >= _byIndex.Length || _byIndex[index] == null) return false;

            object service = _byIndex[index];
            _byIndex[index] = null;

            int slot = _ordered.LastIndexOf(service);
            if (slot >= 0)
            {
                _ordered.RemoveAt(slot);
                _orderedContracts.RemoveAt(slot);
            }

            return true;
        }

        public T TryResolve<T>() where T : class
        {
            int index = TypeIndex<T>.Value;
            if (index >= _byIndex.Length) return null;
            return _byIndex[index] as T;
        }

        public T Resolve<T>() where T : class
        {
            T service = TryResolve<T>();
            if (service == null) throw new ServiceNotFoundException(typeof(T));
            return service;
        }

        public bool Has<T>() where T : class
        {
            int index = TypeIndex<T>.Value;
            return index < _byIndex.Length && _byIndex[index] != null;
        }

        private void EnsureCapacity(int index)
        {
            if (index < _byIndex.Length) return;

            int capacity = _byIndex.Length;
            while (capacity <= index) capacity *= 2;
            Array.Resize(ref _byIndex, capacity);
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(ServiceRegistry));
        }

        /// <summary>
        /// Disposes every registered <see cref="IDisposable"/> service in reverse registration order
        /// and clears all bindings, so no service outlives the registry that produced it.
        /// </summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            for (int i = _ordered.Count - 1; i >= 0; i--)
            {
                if (_ordered[i] is IDisposable disposable)
                {
                    try
                    {
                        disposable.Dispose();
                    }
                    catch (Exception ex)
                    {
                        Debug.LogError($"[MetaLoop] Service '{_orderedContracts[i].Name}' threw on dispose.");
                        Debug.LogException(ex);
                    }
                }
            }

            _ordered.Clear();
            _orderedContracts.Clear();
            Array.Clear(_byIndex, 0, _byIndex.Length);
        }
    }
}
