using MetaLoop.Contracts.Performance;
using UnityEngine;

namespace MetaLoop.Performance
{
    /// <summary>
    /// Applies a <see cref="PerformanceProfile"/> to Unity's global quality state.
    ///
    /// Every setter here is guarded by an equality check. That is not micro-optimization:
    /// assigning <c>QualitySettings.masterTextureLimit</c> or <c>shadowCascades</c> forces engine
    /// work (mip re-evaluation, shadow map reallocation) even when the value is unchanged, and the
    /// governor re-applies the profile whenever a subsystem registers.
    /// </summary>
    public sealed class QualitySettingsScalable : IPerformanceScalable
    {
        private readonly IRenderScaleSink _renderScaleSink;

        private int _appliedFrameRate = -1;
        private float _appliedLodBias = -1f;
        private int _appliedMaxLod = -1;
        private ShadowQuality _appliedShadowQuality = (ShadowQuality)(-1);
        private float _appliedShadowDistance = -1f;
        private ShadowResolution _appliedShadowResolution = (ShadowResolution)(-1);
        private int _appliedCascades = -1;
        private int _appliedMipLimit = -1;
        private int _appliedUploadSlice = -1;
        private int _appliedUploadBuffer = -1;
        private float _appliedRenderScale = -1f;

        /// <param name="renderScaleSink">
        /// Optional. Null means render scale is left to the project's render pipeline — the profile
        /// value is simply not applied, rather than silently doing something unexpected.
        /// </param>
        public QualitySettingsScalable(IRenderScaleSink renderScaleSink = null)
        {
            _renderScaleSink = renderScaleSink;
        }

        public void ApplyProfile(in PerformanceProfile profile)
        {
            if (_appliedFrameRate != profile.TargetFrameRate)
            {
                _appliedFrameRate = profile.TargetFrameRate;
                Application.targetFrameRate = profile.TargetFrameRate;

                // vSyncCount must be 0 or targetFrameRate is ignored entirely on most platforms.
                QualitySettings.vSyncCount = 0;
            }

            if (!Mathf.Approximately(_appliedLodBias, profile.LodBias))
            {
                _appliedLodBias = profile.LodBias;
                QualitySettings.lodBias = profile.LodBias;
            }

            if (_appliedMaxLod != profile.MaximumLodLevel)
            {
                _appliedMaxLod = profile.MaximumLodLevel;
                QualitySettings.maximumLODLevel = profile.MaximumLodLevel;
            }

            ShadowQuality desiredShadowQuality = profile.ShadowsEnabled ? ShadowQuality.All : ShadowQuality.Disable;
            if (_appliedShadowQuality != desiredShadowQuality)
            {
                _appliedShadowQuality = desiredShadowQuality;
                QualitySettings.shadows = desiredShadowQuality;
            }

            if (profile.ShadowsEnabled)
            {
                if (!Mathf.Approximately(_appliedShadowDistance, profile.ShadowDistance))
                {
                    _appliedShadowDistance = profile.ShadowDistance;
                    QualitySettings.shadowDistance = profile.ShadowDistance;
                }

                if (_appliedShadowResolution != profile.ShadowResolution)
                {
                    _appliedShadowResolution = profile.ShadowResolution;
                    QualitySettings.shadowResolution = profile.ShadowResolution;
                }

                int cascades = Mathf.Clamp(profile.ShadowCascades, 1, 4);
                // Unity only accepts 1, 2 or 4 cascades; 3 is silently coerced, so coerce explicitly.
                if (cascades == 3) cascades = 2;

                if (_appliedCascades != cascades)
                {
                    _appliedCascades = cascades;
                    QualitySettings.shadowCascades = cascades;
                }
            }

            int mipLimit = Mathf.Clamp(profile.TextureMipmapLimit, 0, 3);
            if (_appliedMipLimit != mipLimit)
            {
                _appliedMipLimit = mipLimit;
#if UNITY_2023_1_OR_NEWER
                QualitySettings.globalTextureMipmapLimit = mipLimit;
#else
                QualitySettings.masterTextureLimit = mipLimit;
#endif
            }

            // Texture upload budget. This is the knob that decides whether a streamed-in 2K texture
            // arrives over four invisible frames or one visible hitch, and it is almost always left
            // at the engine default in shipped mobile titles.
            int uploadSlice = Mathf.Clamp(profile.AsyncUploadTimeSliceMs, 1, 33);
            if (_appliedUploadSlice != uploadSlice)
            {
                _appliedUploadSlice = uploadSlice;
                QualitySettings.asyncUploadTimeSlice = uploadSlice;
            }

            int uploadBuffer = Mathf.Clamp(profile.AsyncUploadBufferSizeMb, 2, 512);
            if (_appliedUploadBuffer != uploadBuffer)
            {
                _appliedUploadBuffer = uploadBuffer;
                QualitySettings.asyncUploadBufferSize = uploadBuffer;
            }

            if (_renderScaleSink != null && !Mathf.Approximately(_appliedRenderScale, profile.RenderScale))
            {
                _appliedRenderScale = profile.RenderScale;
                _renderScaleSink.SetRenderScale(Mathf.Clamp(profile.RenderScale, 0.5f, 1f));
            }
        }
    }

    /// <summary>
    /// Render-scale sink built on <c>Screen.SetResolution</c>. Works on any pipeline with no package
    /// dependency, which makes it the right default for a scaffold.
    ///
    /// Trade-off worth knowing before shipping it: this resizes the actual backbuffer, so it also
    /// scales UI and it costs a swapchain recreation on the frame it changes. A URP project should
    /// register a sink over <c>UniversalRenderPipelineAsset.renderScale</c> instead — same interface,
    /// no swapchain churn, UI unaffected.
    /// </summary>
    public sealed class ScreenResolutionRenderScaleSink : IRenderScaleSink
    {
        private readonly int _nativeWidth;
        private readonly int _nativeHeight;
        private readonly int _minimumHeight;

        private float _applied = -1f;

        public ScreenResolutionRenderScaleSink(int minimumHeight = 540)
        {
            _nativeWidth = Screen.currentResolution.width;
            _nativeHeight = Screen.currentResolution.height;
            _minimumHeight = Mathf.Max(360, minimumHeight);
        }

        public void SetRenderScale(float scale01)
        {
            float scale = Mathf.Clamp(scale01, 0.5f, 1f);
            if (Mathf.Approximately(_applied, scale)) return;

            int height = Mathf.Max(_minimumHeight, Mathf.RoundToInt(_nativeHeight * scale));
            int width = Mathf.RoundToInt(_nativeWidth * ((float)height / _nativeHeight));

            // Even dimensions: odd backbuffer sizes break some mobile post-processing passes that
            // assume a clean half-resolution downsample.
            width -= width & 1;
            height -= height & 1;

            _applied = scale;
            Screen.SetResolution(width, height, Screen.fullScreenMode);
        }
    }
}
