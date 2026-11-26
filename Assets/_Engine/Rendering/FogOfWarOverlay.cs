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
        private readonly float[] _blurA;
        private readonly float[] _blurB;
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
            _blurA = new float[w * h];
            _blurB = new float[w * h];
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

            int w = _fog.GridWidth;
            int h = _fog.GridHeight;
            for (int i = 0; i < _rawStates.Length; i++)
            {
                _blurA[i] = _rawStates[i] == (byte)VisibilityState.Visible ? 1f : 0f;
            }

            // 2-pass separable 5-tap blur removes 2m cell staircase artifacts along circular vision perimeters (zero GC).
            for (int pass = 0; pass < 2; pass++)
            {
                for (int z = 0; z < h; z++)
                {
                    int row = z * w;
                    for (int x = 0; x < w; x++)
                    {
                        float s =
                            _blurA[row + Math.Max(0, x - 2)] * 1f +
                            _blurA[row + Math.Max(0, x - 1)] * 2f +
                            _blurA[row + x] * 3f +
                            _blurA[row + Math.Min(w - 1, x + 1)] * 2f +
                            _blurA[row + Math.Min(w - 1, x + 2)] * 1f;
                        _blurB[row + x] = s / 9f;
                    }
                }
                for (int z = 0; z < h; z++)
                {
                    int zM2 = Math.Max(0, z - 2) * w;
                    int zM1 = Math.Max(0, z - 1) * w;
                    int z0 = z * w;
                    int zP1 = Math.Min(h - 1, z + 1) * w;
                    int zP2 = Math.Min(h - 1, z + 2) * w;
                    for (int x = 0; x < w; x++)
                    {
                        float s =
                            _blurB[zM2 + x] * 1f +
                            _blurB[zM1 + x] * 2f +
                            _blurB[z0 + x] * 3f +
                            _blurB[zP1 + x] * 2f +
                            _blurB[zP2 + x] * 1f;
                        _blurA[z0 + x] = s / 9f;
                    }
                }
            }

            for (int i = 0; i < _pixels.Length; i++)
            {
                byte v = (byte)Mathf.Clamp(Mathf.RoundToInt(_blurA[i] * 255f), 0, 255);
                _pixels[i] = new Color32(v, v, v, 255);
            }

            _fogTex.SetPixels32(_pixels);
            _fogTex.Apply(updateMipmaps: false, makeNoLongerReadable: false);

            Shader.SetGlobalVector(CncShaderIds.GlobalFogOfWarWorldRect, _worldRect);
            Shader.SetGlobalVector(CncShaderIds.GlobalFogOfWarParams, new Vector4(1f, 0.52f, 0.62f, 0f));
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
