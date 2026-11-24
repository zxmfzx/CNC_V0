using System;
using Cnc.Core;
using Cnc.MapData;
using Cnc.Simulation;
using UnityEngine;

namespace Cnc.Rendering
{
    /// <summary>
    /// Zero-drawcall global Fog-of-War GPU texture synchronizer.
    /// Uploads the local player's SeatFogOfWar grid to a bilinear R8 texture sampled by CncPbrCommon.hlsl,
    /// smoothly rendering black unexplored shroud and dimmed explored shadow across terrain, water, props, and structures.
    /// </summary>
    public sealed class FogOfWarOverlay : IDisposable
    {
        private readonly SeatFogOfWar _fog;
        private readonly Texture2D _fogTex;
        private readonly byte[] _rawStates;
        private readonly Color32[] _pixels;
        private readonly Vector4 _worldRect;
        private int _lastSyncedRevision = -1;

        public Texture2D FogTexture => _fogTex;

        public FogOfWarOverlay(SeatFogOfWar fog, ITerrainSampler terrain, DisposableScope scope)
        {
            _fog = fog ?? throw new ArgumentNullException(nameof(fog));
            if (terrain == null) throw new ArgumentNullException(nameof(terrain));
            if (scope == null) throw new ArgumentNullException(nameof(scope));

            int w = _fog.GridWidth;
            int h = _fog.GridHeight;
            _rawStates = new byte[w * h];
            _pixels = new Color32[w * h];

            _fogTex = new Texture2D(w, h, TextureFormat.RGBA32, mipChain: false, linear: true)
            {
                name = $"CNC_FogOfWar_Seat{_fog.SeatId}",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };
            scope.Track(_fogTex, UnityObjectReleaser.Release);
            scope.Track(this);

            float halfW = terrain.WorldWidthMeters * 0.5f;
            float halfH = terrain.WorldHeightMeters * 0.5f;
            _worldRect = new Vector4(
                -halfW,
                -halfH,
                1f / Mathf.Max(1f, terrain.WorldWidthMeters),
                1f / Mathf.Max(1f, terrain.WorldHeightMeters));

            SyncIfDirty(force: true);
        }

        public void SyncIfDirty(bool force = false)
        {
            if (!force && _fog.Revision == _lastSyncedRevision)
            {
                return;
            }

            _lastSyncedRevision = _fog.Revision;
            _fog.CopyVisibilityBytes(_rawStates);

            for (int i = 0; i < _rawStates.Length; i++)
            {
                byte v = _rawStates[i] switch
                {
                    (byte)VisibilityState.Visible => (byte)255,
                    (byte)VisibilityState.Explored => (byte)128,
                    _ => (byte)0
                };
                _pixels[i] = new Color32(v, v, v, 255);
            }

            _fogTex.SetPixels32(_pixels);
            _fogTex.Apply(updateMipmaps: false, makeNoLongerReadable: false);

            Shader.SetGlobalVector(CncShaderIds.GlobalFogOfWarWorldRect, _worldRect);
            Shader.SetGlobalVector(CncShaderIds.GlobalFogOfWarParams, new Vector4(1f, 0.04f, 0.44f, 0f));
            Shader.SetGlobalTexture(CncShaderIds.GlobalFogOfWarTex, _fogTex);
        }

        public static void DisableGlobalFogOfWar()
        {
            Shader.SetGlobalVector(CncShaderIds.GlobalFogOfWarParams, Vector4.zero);
        }

        public void Dispose()
        {
            DisableGlobalFogOfWar();
        }
    }
}
