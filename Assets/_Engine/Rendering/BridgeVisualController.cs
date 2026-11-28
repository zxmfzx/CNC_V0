using System.Collections.Generic;
using UnityEngine;

namespace Cnc.Rendering
{
    /// <summary>
    /// Tracks modular destructible/repairable bridge span GameObjects keyed by deterministic BridgeId
    /// so blown bridges instantaneously swap to broken abutment ruins and repair cleanly back to intact spans.
    /// </summary>
    public sealed class BridgeVisualController
    {
        private readonly Dictionary<int, (GameObject IntactGo, GameObject DestroyedGo)> _bridges =
            new Dictionary<int, (GameObject, GameObject)>(64);

        public int RegisteredSegmentCount => _bridges.Count;

        public void RegisterSegment(int bridgeId, GameObject intactGo, GameObject destroyedGo)
        {
            _bridges[bridgeId] = (intactGo, destroyedGo);
            if (intactGo != null) intactGo.SetActive(true);
            if (destroyedGo != null) destroyedGo.SetActive(false);
        }

        public bool SetBridgeDestroyed(int bridgeId, bool destroyed)
        {
            if (!_bridges.TryGetValue(bridgeId, out var pair)) return false;
            if (pair.IntactGo != null) pair.IntactGo.SetActive(!destroyed);
            if (pair.DestroyedGo != null) pair.DestroyedGo.SetActive(destroyed);
            return true;
        }
    }
}
