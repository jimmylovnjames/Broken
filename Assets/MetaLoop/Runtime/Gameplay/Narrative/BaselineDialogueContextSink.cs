using System;
using MetaLoop.Contracts.Core;
using MetaLoop.Contracts.Narrative;
using UnityEngine;

namespace MetaLoop.Gameplay.Narrative
{
    /// <summary>
    /// Minimal write surface MetaLoop needs from a dialogue engine.
    ///
    /// ASSUMPTION, STATED PLAINLY: Baseline Engine's SDK is not vendored in this repository and its
    /// API surface is not reproduced here, because inventing method names that do not exist is worse
    /// than leaving an explicit seam. This interface is the contract MetaLoop guarantees; binding it
    /// to the real SDK is a single class (see <see cref="LoggingBaselineContextWriter"/> for the
    /// shape) and touches no other file in the project.
    ///
    /// Every dialogue engine worth integrating exposes some form of "set a variable in the NPC's
    /// evaluation context, then commit", which is all this needs.
    /// </summary>
    public interface IBaselineContextWriter
    {
        bool IsReady { get; }

        void SetContext(string key, float value);
        void SetContext(string key, int value);
        void SetContext(string key, bool value);

        /// <summary>Key is an interned id; use <c>ToString()</c> only in editor/debug writers.</summary>
        void SetContextId(string key, StringId value);

        /// <summary>Applies the batch. Called once per context change, never per key.</summary>
        void Commit();
    }

    /// <summary>
    /// Translates <see cref="NarrativeContext"/> into dialogue-engine variables.
    ///
    /// The key names below are the published contract between world generation and dialogue
    /// authoring. Writers reference them in conditions ("world.hostility &gt; 0.6"), so they are
    /// treated as an API: additive changes only, never a rename.
    /// </summary>
    public sealed class BaselineDialogueContextSink : IDialogueContextSink
    {
        // Interned once; a push must not allocate strings.
        private const string KeyBiome = "world.biome";
        private const string KeyClimate = "world.climate";
        private const string KeyFaction = "world.faction";
        private const string KeyTone = "world.tone";
        private const string KeyWeather = "world.weather";

        private const string KeyHostility = "world.hostility";
        private const string KeyCivilization = "world.civilization";
        private const string KeyCorruption = "world.corruption";
        private const string KeyAridity = "world.aridity";
        private const string KeyElevation = "world.elevation";
        private const string KeyLocalDanger = "world.danger";
        private const string KeyTimeOfDay = "world.time_of_day";

        private const string KeyThreatBucket = "world.threat_bucket";
        private const string KeyLandmarkTier = "world.landmark_tier";
        private const string KeyInCombat = "player.in_combat";
        private const string KeyContextVersion = "world.context_version";

        private readonly IBaselineContextWriter _writer;
        private int _lastVersion = -1;

        public BaselineDialogueContextSink(IBaselineContextWriter writer)
        {
            _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        }

        public string Name => "Baseline";

        public bool IsReady => _writer.IsReady;

        public void PushContext(in NarrativeContext context)
        {
            // Out-of-order or duplicate pushes are cheap to reject and expensive to let through —
            // a dialogue engine re-evaluating every NPC's conditions is not a free operation.
            if (context.Version <= _lastVersion) return;
            _lastVersion = context.Version;

            _writer.SetContextId(KeyBiome, context.BiomeId);
            _writer.SetContextId(KeyClimate, context.ClimateId);
            _writer.SetContextId(KeyFaction, context.DominantFactionId);
            _writer.SetContextId(KeyTone, context.NarrativeToneId);
            _writer.SetContextId(KeyWeather, context.WeatherId);

            _writer.SetContext(KeyHostility, context.Hostility);
            _writer.SetContext(KeyCivilization, context.Civilization);
            _writer.SetContext(KeyCorruption, context.Corruption);
            _writer.SetContext(KeyAridity, context.Aridity);
            _writer.SetContext(KeyElevation, context.Elevation);
            _writer.SetContext(KeyLocalDanger, context.LocalDanger);
            _writer.SetContext(KeyTimeOfDay, context.TimeOfDay01);

            _writer.SetContext(KeyThreatBucket, context.ThreatBucket);
            _writer.SetContext(KeyLandmarkTier, (int)context.LandmarkTier);
            _writer.SetContext(KeyInCombat, context.PlayerInCombat);
            _writer.SetContext(KeyContextVersion, context.Version);

            _writer.Commit();
        }
    }

    /// <summary>
    /// Development writer: logs what would be pushed. Also the reference implementation to copy when
    /// binding the real Baseline SDK — replace each body with the equivalent SDK call and delete the
    /// logging.
    /// </summary>
    public sealed class LoggingBaselineContextWriter : IBaselineContextWriter
    {
        private readonly System.Text.StringBuilder _builder = new System.Text.StringBuilder(512);
        private readonly bool _verbose;

        public LoggingBaselineContextWriter(bool verbose = false)
        {
            _verbose = verbose;
        }

        public bool IsReady => true;

        public void SetContext(string key, float value) => Append(key, value.ToString("0.00"));
        public void SetContext(string key, int value) => Append(key, value.ToString());
        public void SetContext(string key, bool value) => Append(key, value ? "true" : "false");
        public void SetContextId(string key, StringId value) => Append(key, value.ToString());

        public void Commit()
        {
            if (_verbose && _builder.Length > 0)
            {
                Debug.Log("[MetaLoop] Dialogue context -> " + _builder);
            }

            _builder.Clear();
        }

        private void Append(string key, string value)
        {
            if (!_verbose) return;
            if (_builder.Length > 0) _builder.Append(", ");
            _builder.Append(key).Append('=').Append(value);
        }
    }
}
