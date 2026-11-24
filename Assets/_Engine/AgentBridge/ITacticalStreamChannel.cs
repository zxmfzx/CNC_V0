using System;
using System.Collections.Generic;
using Cnc.Core;

namespace Cnc.AgentBridge
{
    /// <summary>
    /// Pluggable bidirectional tactical stream transport for DeepSeek / Gemini direct streaming,
    /// local WebSocket/Stdio external multi-agent bridges, or deterministic loopback testing.
    /// Background receives are marshaled via MainThreadChannel for lock-free main-thread consumption.
    /// </summary>
    public interface ITacticalStreamChannel : IDisposable
    {
        string ChannelName { get; }
        bool IsConnected { get; }

        void SendPerception(TacticalStreamEnvelope envelope);
        bool TryDequeueIntent(out TacticalStreamEnvelope intentEnvelope);
    }

    public sealed class LoopbackTacticalChannel : ITacticalStreamChannel
    {
        private readonly List<string> _sentLines = new List<string>();
        private readonly MainThreadChannel<TacticalStreamEnvelope> _incomingIntents =
            new MainThreadChannel<TacticalStreamEnvelope>();

        public string ChannelName { get; }
        public bool IsConnected { get; private set; } = true;
        public IReadOnlyList<string> SentJsonlHistory => _sentLines;

        public event Action<TacticalStreamEnvelope> OnPerceptionSent;

        public LoopbackTacticalChannel(string channelName = "LoopbackAI")
        {
            ChannelName = channelName;
        }

        public void SendPerception(TacticalStreamEnvelope envelope)
        {
            if (!IsConnected || envelope == null) return;
            _sentLines.Add(TacticalJsonlCodec.SerializeLine(envelope));
            OnPerceptionSent?.Invoke(envelope);
        }

        public void EnqueueIncomingIntent(TacticalStreamEnvelope intentEnvelope)
        {
            if (IsConnected && intentEnvelope != null)
            {
                _incomingIntents.Post(intentEnvelope);
            }
        }

        public bool TryDequeueIntent(out TacticalStreamEnvelope intentEnvelope)
        {
            return _incomingIntents.TryDequeue(out intentEnvelope);
        }

        public void Dispose()
        {
            IsConnected = false;
        }
    }
}
