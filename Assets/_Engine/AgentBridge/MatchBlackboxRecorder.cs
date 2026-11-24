using System;
using System.IO;
using System.Text;

namespace Cnc.AgentBridge
{
    /// <summary>
    /// Writes every bidirectional perception frame and AI intent/thought into Logs/Matches/*.jsonl
    /// as an auditable match blackbox replay log.
    /// </summary>
    public sealed class MatchBlackboxRecorder : IDisposable
    {
        private readonly object _gate = new object();
        private StreamWriter _writer;
        private bool _disposed;

        public string FilePath { get; }
        public long RecordedCount { get; private set; }

        public MatchBlackboxRecorder(string matchesLogDirectory, string matchId)
        {
            Directory.CreateDirectory(matchesLogDirectory);
            string safeId = string.IsNullOrWhiteSpace(matchId) ? $"match_{DateTime.UtcNow:yyyyMMdd_HHmmss}" : matchId;
            FilePath = Path.Combine(matchesLogDirectory, $"{safeId}.jsonl");
            var stream = new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.Read);
            _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = true
            };
        }

        public void Record(TacticalStreamEnvelope envelope)
        {
            if (envelope == null) return;
            string line = TacticalJsonlCodec.SerializeLine(envelope);
            lock (_gate)
            {
                if (_disposed || _writer == null) return;
                _writer.WriteLine(line);
                RecordedCount++;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _writer?.Flush();
                _writer?.Dispose();
                _writer = null;
            }
        }
    }
}
