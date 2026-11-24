using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Cnc.Core;

namespace Cnc.AgentBridge
{
    /// <summary>
    /// Localhost TCP JSON-Lines server channel for connecting external Python multi-agent commanders
    /// (e.g. dual fast/slow Flash + Pro/R1 orchestrators) to any IPlayerSeat.
    /// </summary>
    public sealed class TcpJsonlStreamChannel : ITacticalStreamChannel
    {
        private readonly int _port;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly MainThreadChannel<TacticalStreamEnvelope> _inbox = new MainThreadChannel<TacticalStreamEnvelope>();
        private readonly object _writeGate = new object();

        private TcpListener _listener;
        private TcpClient _client;
        private StreamWriter _writer;
        private bool _disposed;

        public string ChannelName => $"TcpJsonl:127.0.0.1:{_port}";
        public bool IsConnected => !_disposed && _client != null && _client.Connected;

        public TcpJsonlStreamChannel(int port = 19790)
        {
            _port = port;
        }

        public void StartListening()
        {
            if (_disposed || _listener != null) return;
            _listener = new TcpListener(IPAddress.Loopback, _port);
            _listener.Start();
            _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        public void SendPerception(TacticalStreamEnvelope envelope)
        {
            if (!IsConnected || envelope == null) return;
            string line = TacticalJsonlCodec.SerializeLine(envelope);
            lock (_writeGate)
            {
                try
                {
                    _writer?.WriteLine(line);
                    _writer?.Flush();
                }
                catch
                {
                    // Client disconnected; accept loop awaits reconnect.
                }
            }
        }

        public bool TryDequeueIntent(out TacticalStreamEnvelope intentEnvelope)
        {
            return _inbox.TryDequeue(out intentEnvelope);
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var tcp = await _listener.AcceptTcpClientAsync();
                    lock (_writeGate)
                    {
                        _client?.Dispose();
                        _client = tcp;
                        var ns = tcp.GetStream();
                        _writer = new StreamWriter(ns, new UTF8Encoding(false)) { AutoFlush = true };
                    }

                    using var reader = new StreamReader(tcp.GetStream(), Encoding.UTF8);
                    while (!ct.IsCancellationRequested && tcp.Connected)
                    {
                        string line = await reader.ReadLineAsync();
                        if (line == null) break;
                        var env = TacticalJsonlCodec.DeserializeLine(line);
                        if (env != null)
                        {
                            _inbox.Post(env);
                        }
                    }
                }
                catch
                {
                    if (ct.IsCancellationRequested) break;
                    await Task.Delay(250, ct);
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _cts.Cancel();
            lock (_writeGate)
            {
                _writer?.Dispose();
                _writer = null;
                _client?.Dispose();
                _client = null;
            }
            _listener?.Stop();
            _cts.Dispose();
        }
    }
}
