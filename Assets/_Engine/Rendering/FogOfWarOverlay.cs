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
        private readonly int _texW;
        private readonly int _texH;
        private readonly byte[] _rawStates;
        private readonly float[] _blurA;
        private readonly float[] _blurB;
        private readonly Color32[] _pixels;
        private readonly Vector4 _worldRect;
        private int _lastSyncedRevision = -1;
        private uint _lastVisibilityHash;
        private bool _hasUploadedOnce;

        public Texture2D FogTexture => _fogTex;

        public FogOfWarOverlay(SeatFogOfWar fog, ITerrainSampler terrain, DisposableScope scope)
        {
            _fog = fog ?? throw new ArgumentNullException(nameof(fog));
            if (terrain == null) throw new ArgumentNullException(nameof(terrain));
            if (scope == null) throw new ArgumentNullException(nameof(scope));

            int w = _fog.GridWidth;
            int h = _fog.GridHeight;
            _texW = Math.Min(512, w);
            _texH = Math.Min(512, h);
            _rawStates = new byte[w * h];
            _blurA = new float[_texW * _texH];
            _blurB = new float[_texW * _texH];
            _pixels = new Color32[_texW * _texH];

            _fogTex = new Texture2D(_texW, _texH, TextureFormat.RGBA32, mipChain: false, linear: true)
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

            int gw = _fog.GridWidth;
            int gh = _fog.GridHeight;
            int tw = _texW;
            int th = _texH;

            uint hash = 2166136261u;
            if (tw == gw && th == gh)
            {
                for (int i = 0; i < _blurA.Length; i++)
                {
                    float vis = _rawStates[i] == (byte)VisibilityState.Visible ? 1f : 0f;
                    _blurA[i] = vis;
                    if (vis > 0.5f) hash = (hash ^ (uint)i) * 16777619u;
                }
            }
            else
            {
                for (int tz = 0; tz < th; tz++)
                {
                    int gz = Math.Min(gh - 1, (int)((tz + 0.5f) * gh / th));
                    int gRow = gz * gw;
                    int tRow = tz * tw;
                    for (int tx = 0; tx < tw; tx++)
                    {
                        int gx = Math.Min(gw - 1, (int)((tx + 0.5f) * gw / tw));
                        int tIdx = tRow + tx;
                        float vis = _rawStates[gRow + gx] == (byte)VisibilityState.Visible ? 1f : 0f;
                        _blurA[tIdx] = vis;
                        if (vis > 0.5f) hash = (hash ^ (uint)tIdx) * 16777619u;
                    }
                }
            }

            if (!force && _hasUploadedOnce && hash == _lastVisibilityHash)
            {
                return;
            }
            _lastVisibilityHash = hash;
            _hasUploadedOnce = true;

            // 2-pass separable 5-tap blur removes grid cell staircase artifacts along circular vision perimeters (zero GC).
            for (int pass = 0; pass < 2; pass++)
            {
                for (int z = 0; z < th; z++)
                {
                    int row = z * tw;
                    for (int x = 0; x < tw; x++)
                    {
                        float s =
                            _blurA[row + Math.Max(0, x - 2)] * 1f +
                            _blurA[row + Math.Max(0, x - 1)] * 2f +
                            _blurA[row + x] * 3f +
                            _blurA[row + Math.Min(tw - 1, x + 1)] * 2f +
                            _blurA[row + Math.Min(tw - 1, x + 2)] * 1f;
                        _blurB[row + x] = s / 9f;
                    }
                }
                for (int z = 0; z < th; z++)
                {
                    int zM2 = Math.Max(0, z - 2) * tw;
                    int zM1 = Math.Max(0, z - 1) * tw;
                    int z0 = z * tw;
                    int zP1 = Math.Min(th - 1, z + 1) * tw;
                    int zP2 = Math.Min(th - 1, z + 2) * tw;
                    for (int x = 0; x < tw; x++)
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
            Shader.SetGlobalVector(CncShaderIds.GlobalFogOfWarParams, new Vector4(1f, 0.28f, 0.40f, 0f));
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
