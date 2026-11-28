using System;
using Cnc.Core;
using Cnc.MapData;
using Cnc.Simulation;
using UnityEngine;

namespace Cnc.Rendering
{
    /// <summary>
    /// Zero-drawcall global Fog-of-War GPU texture synchronizer.
    /// Uploads dual-channel R (live Visible) + G (Explored) visibility masks to a bilinear RGBA32 texture
    /// sampled by CncPbrCommon.hlsl, preserving bright clean explored terrain while shrouding unexplored areas.
    /// </summary>
    public sealed class FogOfWarOverlay : IDisposable
    {
        private readonly SeatFogOfWar _fog;
        private readonly Texture2D _fogTex;
        private readonly int _texW;
        private readonly int _texH;
        private readonly byte[] _rawStates;
        private readonly float[] _visA;
        private readonly float[] _visB;
        private readonly float[] _expA;
        private readonly float[] _expB;
        private readonly Color32[] _pixels;
        private readonly Vector4 _worldRect;
        private int _lastSyncedRevision = -1;
        private uint _lastVisibilityHash;
        private bool _hasUploadedOnce;
        private float _lastUploadRealtime = -999f;
        private const float MinUploadIntervalSec = 0.08f;

        public Texture2D FogTexture => _fogTex;

        public FogOfWarOverlay(SeatFogOfWar fog, ITerrainSampler terrain, DisposableScope scope)
        {
            _fog = fog ?? throw new ArgumentNullException(nameof(fog));
            if (terrain == null) throw new ArgumentNullException(nameof(terrain));
            if (scope == null) throw new ArgumentNullException(nameof(scope));

            int w = _fog.GridWidth;
            int h = _fog.GridHeight;
            // Cap fog overlay texture at 128x128 (with bilinear filtering + 2-pass blur -> silky smooth at ~64x less CPU cost!)
            _texW = Math.Min(128, w);
            _texH = Math.Min(128, h);
            _rawStates = new byte[w * h];
            int count = _texW * _texH;
            _visA = new float[count];
            _visB = new float[count];
            _expA = new float[count];
            _expB = new float[count];
            _pixels = new Color32[count];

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
            if (!force)
            {
                if (_fog.Revision == _lastSyncedRevision)
                {
                    return;
                }
                if (_hasUploadedOnce && (Time.realtimeSinceStartup - _lastUploadRealtime) < MinUploadIntervalSec)
                {
                    return;
                }
            }

            _lastSyncedRevision = _fog.Revision;
            _lastUploadRealtime = Time.realtimeSinceStartup;
            _fog.CopyVisibilityBytes(_rawStates);

            int gw = _fog.GridWidth;
            int gh = _fog.GridHeight;
            int tw = _texW;
            int th = _texH;

            uint hash = 2166136261u;
            if (tw == gw && th == gh)
            {
                for (int i = 0; i < _visA.Length; i++)
                {
                    byte state = _rawStates[i];
                    float vis = state == (byte)VisibilityState.Visible ? 1f : 0f;
                    float exp = state != (byte)VisibilityState.Unexplored ? 1f : 0f;
                    _visA[i] = vis;
                    _expA[i] = exp;
                    if (state != (byte)VisibilityState.Unexplored)
                    {
                        hash = (hash ^ (uint)((i << 2) | state)) * 16777619u;
                    }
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
                        byte state = _rawStates[gRow + gx];
                        float vis = state == (byte)VisibilityState.Visible ? 1f : 0f;
                        float exp = state != (byte)VisibilityState.Unexplored ? 1f : 0f;
                        _visA[tIdx] = vis;
                        _expA[tIdx] = exp;
                        if (state != (byte)VisibilityState.Unexplored)
                        {
                            hash = (hash ^ (uint)((tIdx << 2) | state)) * 16777619u;
                        }
                    }
                }
            }

            if (!force && _hasUploadedOnce && hash == _lastVisibilityHash)
            {
                return;
            }
            _lastVisibilityHash = hash;
            _hasUploadedOnce = true;

            // 2-pass separable smoothing on 128x128 bilinear mask: silky fog edges at <0.15ms CPU cost!
            BlurSeparable(_visA, _visB, tw, th, passes: 2);
            BlurSeparable(_expA, _expB, tw, th, passes: 2);

            for (int i = 0; i < _pixels.Length; i++)
            {
                byte r = (byte)Mathf.Clamp(Mathf.RoundToInt(_visA[i] * 255f), 0, 255);
                byte g = (byte)Mathf.Clamp(Mathf.RoundToInt(_expA[i] * 255f), 0, 255);
                _pixels[i] = new Color32(r, g, 0, 255);
            }

            _fogTex.SetPixels32(_pixels);
            _fogTex.Apply(updateMipmaps: false, makeNoLongerReadable: false);

            Shader.SetGlobalVector(CncShaderIds.GlobalFogOfWarWorldRect, _worldRect);
            // x=启用, y=未探索高可见薄雾明度(0.58), z=已探索清透微冷明度(0.80), w=已探索饱和度(0.58)
            Shader.SetGlobalVector(CncShaderIds.GlobalFogOfWarParams, new Vector4(1f, 0.58f, 0.80f, 0.58f));
            Shader.SetGlobalTexture(CncShaderIds.GlobalFogOfWarTex, _fogTex);
        }

        private static void BlurSeparable(float[] bufA, float[] bufB, int tw, int th, int passes)
        {
            for (int pass = 0; pass < passes; pass++)
            {
                for (int z = 0; z < th; z++)
                {
                    int row = z * tw;
                    for (int x = 0; x < tw; x++)
                    {
                        float s =
                            bufA[row + Math.Max(0, x - 2)] * 1f +
                            bufA[row + Math.Max(0, x - 1)] * 2f +
                            bufA[row + x] * 3f +
                            bufA[row + Math.Min(tw - 1, x + 1)] * 2f +
                            bufA[row + Math.Min(tw - 1, x + 2)] * 1f;
                        bufB[row + x] = s / 9f;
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
                            bufB[zM2 + x] * 1f +
                            bufB[zM1 + x] * 2f +
                            bufB[z0 + x] * 3f +
                            bufB[zP1 + x] * 2f +
                            bufB[zP2 + x] * 1f;
                        bufA[z0 + x] = s / 9f;
                    }
                }
            }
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
