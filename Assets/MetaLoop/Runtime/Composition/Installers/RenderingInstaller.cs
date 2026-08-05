using MetaLoop.Contracts.Rendering;
using MetaLoop.Core;
using MetaLoop.Rendering;
using UnityEngine;

namespace MetaLoop.Composition.Installers
{
    /// <summary>
    /// Installs GPU-tier detection and material-variant selection. Runs before the world installer
    /// so the streamer can rewrite materials on the very first chunk it builds.
    /// </summary>
    [CreateAssetMenu(menuName = "MetaLoop/Installers/Rendering", fileName = "RenderingInstaller")]
    public sealed class RenderingInstaller : ServiceInstaller
    {
        [SerializeField] private ShaderVariantSet _variantSet;

        [Tooltip("Optional per-device corrections for phones that misreport their capabilities.")]
        [SerializeField] private GpuTierOverride _tierOverrides;

        [Tooltip("Warm the variant collection at boot. Turn off ONLY if warm-up is driven from your " +
                 "own loading screen — never because it makes the editor start faster.")]
        [SerializeField] private bool _warmUpShadersAtBoot = true;

        public override int InstallOrder => -50;

        public override void Install(CentralDispatcher dispatcher, MetaLoopSceneContext scene)
        {
            if (_variantSet == null)
            {
                Debug.LogError($"[MetaLoop] '{name}' has no ShaderVariantSet assigned; material " +
                               "variant selection will not be installed.", this);
                return;
            }

            var detector = new GpuTierDetector(_tierOverrides);
            var controller = new MobileShaderController(detector, _variantSet, _warmUpShadersAtBoot);

            dispatcher.AddSystemAs<IShaderVariantController>(controller);
        }
    }
}
