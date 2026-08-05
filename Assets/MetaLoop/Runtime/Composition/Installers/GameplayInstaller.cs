using System.Collections.Generic;
using MetaLoop.Contracts.Level;
using MetaLoop.Contracts.Narrative;
using MetaLoop.Core;
using MetaLoop.Gameplay.Level;
using MetaLoop.Gameplay.Narrative;
using MetaLoop.World;
using UnityEngine;

namespace MetaLoop.Composition.Installers
{
    /// <summary>
    /// Installs AI-driven level construction and the procedural→narrative bridge.
    ///
    /// The directive source chain is built here, and its order is the whole risk posture of the
    /// feature: ione first (richest), deterministic last (infallible). Removing the deterministic
    /// tail is how you ship a game with holes in it on a bad connection.
    ///
    /// The manifest is referenced directly rather than resolved, because installers construct
    /// objects before the registry is populated. Point it at the same asset the WorldInstaller uses.
    /// </summary>
    [CreateAssetMenu(menuName = "MetaLoop/Installers/Gameplay", fileName = "GameplayInstaller")]
    public sealed class GameplayInstaller : ServiceInstaller
    {
        [Header("Shared world data")]
        [Tooltip("Must be the same asset assigned to the WorldInstaller.")]
        [SerializeField] private BakedWorldManifest _manifest;

        [Header("Level construction")]
        [SerializeField] private BiomeArchetypeTable _archetypeTable;
        [SerializeField] private ArchetypeCatalog _archetypeCatalog;

        [Tooltip("Optional. Leave unassigned (or disabled on the asset) to run purely on baked + " +
                 "deterministic content.")]
        [SerializeField] private IoneEndpointConfig _ioneConfig;

        [Header("Narrative")]
        [Tooltip("Push narrative context into Baseline. Bind the real SDK in " +
                 "IBaselineContextWriter; the logging writer below is the development stand-in.")]
        [SerializeField] private bool _installBaselineSink = true;

        [SerializeField] private bool _logDialogueContext;

        public override int InstallOrder => 100;

        public override void Install(CentralDispatcher dispatcher, MetaLoopSceneContext scene)
        {
            if (_manifest == null || _archetypeTable == null || _archetypeCatalog == null)
            {
                Debug.LogError($"[MetaLoop] '{name}' is missing a manifest, archetype table or " +
                               "catalog; level construction will not be installed.", this);
                return;
            }

            Transform parkedRoot = scene.CreateChild("~Pooled.Archetypes", active: false);

            var factory = new PooledArchetypeFactory(_archetypeCatalog, parkedRoot);
            dispatcher.Services.Register<IArchetypeFactory>(factory);

            // One buffer pool shared by every source: a chunk that falls through from ione to the
            // deterministic generator recycles the same arrays instead of doubling the churn.
            var directiveBuffers = new DirectiveBufferPool();
            var sources = new List<ILevelDirectiveSource>(2);

            if (_ioneConfig != null && _ioneConfig.Enabled)
            {
                sources.Add(new IoneLevelDirectiveSource(_ioneConfig, _manifest, _archetypeTable, directiveBuffers));
            }

            // Always last, always present. This is the guarantee that every chunk populates.
            sources.Add(new DeterministicLevelDirectiveSource(_manifest, _archetypeTable, directiveBuffers));

            dispatcher.AddSystem(new LevelConstructor(sources.ToArray(), parkedRoot, directiveBuffers));

            var sinks = new List<IDialogueContextSink>(1);
            if (_installBaselineSink)
            {
                sinks.Add(new BaselineDialogueContextSink(
                    new LoggingBaselineContextWriter(_logDialogueContext)));
            }

            dispatcher.AddSystemAs<INarrativeContextSource>(new NarrativeContextAssembler(sinks));
        }
    }
}
