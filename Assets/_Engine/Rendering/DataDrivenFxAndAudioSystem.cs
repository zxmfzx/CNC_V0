using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Cnc.Core;
using UnityEngine;
using UnityEngine.Networking;

namespace Cnc.Rendering
{
    /// <summary>
    /// Zero-Prefab runtime VFX particle burst driver and external .ogg/.wav AudioClip pool
    /// driven 100% by fx/*.fx.json and audio/*.audio.json in ContentPacks/.
    /// </summary>
    public sealed class DataDrivenFxAndAudioSystem
    {
        private ContentDatabase _db;
        private readonly PackFileSystem _fs;
        private readonly DisposableScope _scope;
        private readonly Transform _poolRoot;
        private readonly List<ParticleSystem> _particlePool = new List<ParticleSystem>(16);
        private readonly List<AudioSource> _audioPool = new List<AudioSource>(16);
        private readonly Dictionary<string, AudioClip> _clipCache = new Dictionary<string, AudioClip>(StringComparer.OrdinalIgnoreCase);
        private readonly Material _defaultParticleMat;

        private int _nextParticleIdx;
        private int _nextAudioIdx;

        public DataDrivenFxAndAudioSystem(ContentDatabase db, PackFileSystem fs, Transform parent, DisposableScope scope)
        {
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _fs = fs ?? throw new ArgumentNullException(nameof(fs));
            _scope = scope ?? throw new ArgumentNullException(nameof(scope));

            var rootGo = new GameObject("CNC_FxAndAudioPool");
            if (parent != null) rootGo.transform.SetParent(parent, false);
            _scope.Track(rootGo, UnityObjectReleaser.Release);
            _poolRoot = rootGo.transform;

            var shader = Shader.Find("Universal Render Pipeline/Particles/Unlit") ?? Shader.Find("Sprites/Default");
            _defaultParticleMat = new Material(shader) { name = "CNC_RuntimeParticleMat" };
            _scope.Track(_defaultParticleMat, UnityObjectReleaser.Release);

            for (int i = 0; i < 12; i++)
            {
                _particlePool.Add(CreatePooledParticle(i));
                _audioPool.Add(CreatePooledAudio(i));
            }
        }

        public void UpdateDatabase(ContentDatabase newDb)
        {
            if (newDb != null) _db = newDb;
        }

        public void TriggerFx(string fxId, Vector3 worldPos)
        {
            if (string.IsNullOrWhiteSpace(fxId) || !_db.Fx.TryGetById(fxId, out var spec))
            {
                return;
            }

            if (_particlePool.Count == 0) return;
            var ps = _particlePool[_nextParticleIdx++ % _particlePool.Count];
            ps.transform.position = worldPos;

            var main = ps.main;
            main.duration = Mathf.Max(0.15f, spec.DurationSec);
            main.startLifetime = Mathf.Max(0.2f, spec.DurationSec * 0.8f);
            float minSz = spec.StartSizeRange != null && spec.StartSizeRange.Length >= 2 ? spec.StartSizeRange[0] : 0.5f;
            float maxSz = spec.StartSizeRange != null && spec.StartSizeRange.Length >= 2 ? spec.StartSizeRange[1] : 1.5f;
            main.startSize = new ParticleSystem.MinMaxCurve(minSz, maxSz);
            main.startColor = new ParticleSystem.MinMaxGradient(
                CncShaderIds.ParseHex(spec.ColorStartHex, new Color(1f, 0.7f, 0.2f)),
                CncShaderIds.ParseHex(spec.ColorEndHex, new Color(0.2f, 0.2f, 0.2f)));

            int burst = spec.BurstCount > 0 ? spec.BurstCount : 12;
            ps.Emit(burst);
        }

        public async Task PlayAudioAsync(string audioId, Vector3 worldPos)
        {
            if (string.IsNullOrWhiteSpace(audioId) || !_db.Audio.TryGetById(audioId, out var spec))
            {
                return;
            }

            if (spec.Clips == null || spec.Clips.Count == 0 || _audioPool.Count == 0)
            {
                return;
            }

            // Enforce concurrency cap from audio.json.
            int activeCount = 0;
            for (int i = 0; i < _audioPool.Count; i++)
            {
                if (_audioPool[i].isPlaying) activeCount++;
            }
            if (activeCount >= Math.Max(1, spec.MaxConcurrent)) return;

            string uri = spec.Clips[UnityEngine.Random.Range(0, spec.Clips.Count)];
            var clip = await LoadClipAsync(uri);
            if (clip == null) return;

            var src = _audioPool[_nextAudioIdx++ % _audioPool.Count];
            src.transform.position = worldPos;
            src.minDistance = Mathf.Max(1f, spec.MinDistanceMeters);
            src.maxDistance = Mathf.Max(src.minDistance + 1f, spec.MaxDistanceMeters);
            float volMin = spec.VolumeRange != null && spec.VolumeRange.Length >= 2 ? spec.VolumeRange[0] : 0.9f;
            float volMax = spec.VolumeRange != null && spec.VolumeRange.Length >= 2 ? spec.VolumeRange[1] : 1.0f;
            float pMin = spec.PitchRange != null && spec.PitchRange.Length >= 2 ? spec.PitchRange[0] : 0.95f;
            float pMax = spec.PitchRange != null && spec.PitchRange.Length >= 2 ? spec.PitchRange[1] : 1.05f;
            src.volume = UnityEngine.Random.Range(volMin, volMax);
            src.pitch = UnityEngine.Random.Range(pMin, pMax);
            src.PlayOneShot(clip);
        }

        private async Task<AudioClip> LoadClipAsync(string packUri)
        {
            string norm = PackFileSystem.NormalizeRelativePath(packUri);
            if (_clipCache.TryGetValue(norm, out var cached) && cached != null)
            {
                return cached;
            }

            if (!_fs.TryResolvePhysicalPath(packUri, out string absPath))
            {
                return null;
            }

            AudioType audioType = absPath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)
                ? AudioType.WAV
                : AudioType.OGGVORBIS;

            using var req = UnityWebRequestMultimedia.GetAudioClip(new Uri(absPath).AbsoluteUri, audioType);
            var op = req.SendWebRequest();
            while (!op.isDone)
            {
                await Task.Yield();
            }

            if (req.result != UnityWebRequest.Result.Success)
            {
                return null;
            }

            var clip = DownloadHandlerAudioClip.GetContent(req);
            if (clip != null)
            {
                _scope.Track(clip, UnityObjectReleaser.Release);
                _clipCache[norm] = clip;
            }
            return clip;
        }

        private ParticleSystem CreatePooledParticle(int index)
        {
            var go = new GameObject($"VfxEmitter_{index}");
            go.transform.SetParent(_poolRoot, false);
            var ps = go.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.playOnAwake = false;
            main.loop = false;
            main.startSpeed = new ParticleSystem.MinMaxCurve(2f, 9f);
            main.simulationSpace = ParticleSystemSimulationSpace.World;

            var emission = ps.emission;
            emission.enabled = false;

            var shape = ps.shape;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = 0.6f;

            var rend = go.GetComponent<ParticleSystemRenderer>();
            rend.sharedMaterial = _defaultParticleMat;
            return ps;
        }

        private AudioSource CreatePooledAudio(int index)
        {
            var go = new GameObject($"AudioEmitter_{index}");
            go.transform.SetParent(_poolRoot, false);
            var src = go.AddComponent<AudioSource>();
            src.playOnAwake = false;
            src.spatialBlend = 1.0f;
            src.rolloffMode = AudioRolloffMode.Linear;
            return src;
        }
    }
}
