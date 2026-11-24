using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Cnc.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Cnc.AgentBridge
{
    public sealed class LlmEndpointConfig
    {
        public string ProviderName { get; init; } = "DeepSeek";
        public string EndpointUrl { get; init; } = "https://api.deepseek.com/v1/chat/completions";
        public string ModelName { get; init; } = "deepseek-chat";
        public string ApiKey { get; init; } = string.Empty;
        public string SystemPrompt { get; init; } =
            "You are an RTS tactical commander. Reply ONLY with a JSON object matching " +
            "{ \"thoughtSummary\": string, \"commands\": [ { \"commandId\": string, \"seatId\": int, \"kind\": string, \"entityIds\": int[], \"defId\": string, \"semanticZoneId\": string } ] }.";
    }

    /// <summary>
    /// Background async HTTP channel for OpenAI-compatible LLM endpoints (DeepSeek / Gemini / local vLLM).
    /// Never blocks or calls Unity APIs from worker tasks; delivers parsed intents via MainThreadChannel.
    /// </summary>
    public sealed class OpenAiCompatibleStreamChannel : ITacticalStreamChannel
    {
        private readonly LlmEndpointConfig _config;
        private readonly HttpClient _http;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly MainThreadChannel<TacticalStreamEnvelope> _inbox = new MainThreadChannel<TacticalStreamEnvelope>();
        private readonly List<object> _history = new List<object>();
        private int _inFlight;
        private long _intentSeq;
        private bool _disposed;

        public string ChannelName => $"{_config.ProviderName}:{_config.ModelName}";
        public bool IsConnected => !_disposed && !string.IsNullOrWhiteSpace(_config.ApiKey);

        public OpenAiCompatibleStreamChannel(LlmEndpointConfig config)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            if (!string.IsNullOrWhiteSpace(_config.ApiKey))
            {
                _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _config.ApiKey);
            }
            _history.Add(new { role = "system", content = _config.SystemPrompt });
        }

        public void SendPerception(TacticalStreamEnvelope envelope)
        {
            if (!IsConnected || envelope == null) return;
            string line = TacticalJsonlCodec.SerializeLine(envelope);

            if (envelope.Type == TacticalPacketType.MATCH_INIT)
            {
                lock (_history)
                {
                    _history.Add(new { role = "user", content = $"MATCH_INIT:\n{line}" });
                }
                return;
            }

            if (envelope.Type != TacticalPacketType.HEARTBEAT_DIGEST && envelope.Type != TacticalPacketType.URGENT_EVENT)
            {
                return;
            }

            // Avoid piling up overlapping LLM requests while one inference is still running.
            if (Interlocked.CompareExchange(ref _inFlight, 1, 0) != 0)
            {
                return;
            }

            _ = Task.Run(() => QueryLlmAsync(envelope, line, _cts.Token));
        }

        public bool TryDequeueIntent(out TacticalStreamEnvelope intentEnvelope)
        {
            return _inbox.TryDequeue(out intentEnvelope);
        }

        private async Task QueryLlmAsync(TacticalStreamEnvelope perception, string perceptionJsonl, CancellationToken ct)
        {
            try
            {
                object[] messagesSnapshot;
                lock (_history)
                {
                    _history.Add(new { role = "user", content = perceptionJsonl });
                    // Keep system + MATCH_INIT + recent 6 turns to bound token usage.
                    while (_history.Count > 10)
                    {
                        _history.RemoveAt(2);
                    }
                    messagesSnapshot = _history.ToArray();
                }

                var reqBody = new
                {
                    model = _config.ModelName,
                    temperature = 0.2,
                    response_format = new { type = "json_object" },
                    messages = messagesSnapshot
                };

                using var content = new StringContent(JsonConvert.SerializeObject(reqBody), Encoding.UTF8, "application/json");
                using var resp = await _http.PostAsync(_config.EndpointUrl, content, ct);
                if (!resp.IsSuccessStatusCode) return;

                string body = await resp.Content.ReadAsStringAsync();
                var root = JObject.Parse(body);
                string assistantText = root.SelectToken("choices[0].message.content")?.Value<string>();
                if (string.IsNullOrWhiteSpace(assistantText)) return;

                lock (_history)
                {
                    _history.Add(new { role = "assistant", content = assistantText });
                }

                var intentPayload = JsonConvert.DeserializeObject<TacticalIntentPayload>(assistantText);
                if (intentPayload != null)
                {
                    var env = TacticalStreamEnvelope.Create(
                        Interlocked.Increment(ref _intentSeq),
                        TacticalPacketType.TACTICAL_INTENT,
                        perception.SeatId,
                        perception.WorldTick,
                        perception.MatchTimeSec,
                        intentPayload);
                    _inbox.Post(env);
                }
            }
            catch
            {
                // Network timeouts or malformed LLM output never crash the match loop.
            }
            finally
            {
                Interlocked.Exchange(ref _inFlight, 0);
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _cts.Cancel();
            _cts.Dispose();
            _http.Dispose();
        }
    }
}
