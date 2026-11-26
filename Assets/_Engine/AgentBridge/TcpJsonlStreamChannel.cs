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
    /// to any IPlayerSeat.
    /// </summary>
    public sealed class TcpJsonlStreamChannel : ITacticalStreamChannel
    {
        private readonly int _port;
        private readonly ICncLogger _logger;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly MainThreadChannel<TacticalStreamEnvelope> _inbox = new MainThreadChannel<TacticalStreamEnvelope>();
        private readonly object _writeGate = new object();

        private TcpListener _listener;
        private TcpClient _client;
        private StreamWriter _writer;
        private bool _disposed;

        public string ChannelName => $"TcpJsonl:127.0.0.1:{_port}";
        public bool IsConnected => !_disposed && _client != null && _client.Connected;
        public string LastError { get; private set; } = string.Empty;

        public TcpJsonlStreamChannel(int port = 19790, ICncLogger logger = null)
        {
            _port = port;
            _logger = logger;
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
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    _logger?.Log(new DiagnosticEntry(DiagnosticSeverity.Warning, "CNC-TCP-SEND", ChannelName, $"Send failed (client disconnected): {ex.Message}"));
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
                        try
                        {
                            var env = TacticalJsonlCodec.DeserializeLine(line);
                            if (env != null)
                            {
                                _inbox.Post(env);
                            }
                        }
                        catch (Exception parseEx)
                        {
                            LastError = parseEx.Message;
                            _logger?.Log(new DiagnosticEntry(DiagnosticSeverity.Warning, "CNC-TCP-PARSE", ChannelName, $"Malformed JSONL ignored: {parseEx.Message}"));
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) break;
                    LastError = ex.Message;
                    _logger?.Log(new DiagnosticEntry(DiagnosticSeverity.Warning, "CNC-TCP-IO", ChannelName, $"Accept/read error: {ex.Message}"));
                    try { await Task.Delay(250, ct); } catch (OperationCanceledException) { break; }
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
