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
    /// Enforces strict alternating user/assistant turn discipline and atomic history commits on success.
    /// </summary>
    public sealed class OpenAiCompatibleStreamChannel : ITacticalStreamChannel
    {
        private readonly LlmEndpointConfig _config;
        private readonly ICncLogger _logger;
        private readonly HttpClient _http;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly MainThreadChannel<TacticalStreamEnvelope> _inbox = new MainThreadChannel<TacticalStreamEnvelope>();
        private readonly List<(string Role, string Content)> _turns = new List<(string, string)>();

        private string _matchInitSummary = string.Empty;
        private int _inFlight;
        private long _intentSeq;
        private bool _disposed;

        public string ChannelName => $"{_config.ProviderName}:{_config.ModelName}";
        public bool IsConnected => !_disposed && !string.IsNullOrWhiteSpace(_config.ApiKey);
        public string LastError { get; private set; } = string.Empty;

        public OpenAiCompatibleStreamChannel(LlmEndpointConfig config, ICncLogger logger = null)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _logger = logger;
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            if (!string.IsNullOrWhiteSpace(_config.ApiKey))
            {
                _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _config.ApiKey);
            }
        }

        public void SendPerception(TacticalStreamEnvelope envelope)
        {
            if (!IsConnected || envelope == null) return;
            string line = TacticalJsonlCodec.SerializeLine(envelope);

            if (envelope.Type == TacticalPacketType.MATCH_INIT)
            {
                // Fold MATCH_INIT into system context so we NEVER emit consecutive "user" messages (HTTP 400 on DeepSeek).
                lock (_turns)
                {
                    _matchInitSummary = line;
                }
                return;
            }

            if (envelope.Type != TacticalPacketType.HEARTBEAT_DIGEST && envelope.Type != TacticalPacketType.URGENT_EVENT)
            {
                return;
            }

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
                lock (_turns)
                {
                    string sysPrompt = string.IsNullOrEmpty(_matchInitSummary)
                        ? _config.SystemPrompt
                        : $"{_config.SystemPrompt}\n\nMATCH_INIT:\n{_matchInitSummary}";

                    var msgList = new List<object>(_turns.Count + 2)
                    {
                        new { role = "system", content = sysPrompt }
                    };
                    for (int i = 0; i < _turns.Count; i++)
                    {
                        msgList.Add(new { role = _turns[i].Role, content = _turns[i].Content });
                    }
                    msgList.Add(new { role = "user", content = perceptionJsonl });
                    messagesSnapshot = msgList.ToArray();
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
                string body = await resp.Content.ReadAsStringAsync();

                if (!resp.IsSuccessStatusCode)
                {
                    LastError = $"HTTP {(int)resp.StatusCode}: {Truncate(body, 200)}";
                    _logger?.Log(new DiagnosticEntry(DiagnosticSeverity.Warning, "CNC-LLM-HTTP", ChannelName, $"Request failed: {LastError}"));
                    return;
                }

                var root = PackFileSystem.ParseJObjectBounded(body);
                string assistantText = root.SelectToken("choices[0].message.content")?.Value<string>();
                if (string.IsNullOrWhiteSpace(assistantText))
                {
                    LastError = "Empty assistant content in LLM response.";
                    _logger?.Log(new DiagnosticEntry(DiagnosticSeverity.Warning, "CNC-LLM-EMPTY", ChannelName, LastError));
                    return;
                }

                string cleanedJson = StripMarkdownCodeFence(assistantText);
                var intentPayload = JsonConvert.DeserializeObject<TacticalIntentPayload>(
                    cleanedJson,
                    new JsonSerializerSettings { MaxDepth = PackFileSystem.MaxJsonDepth });

                if (intentPayload == null)
                {
                    LastError = "Deserialized TacticalIntentPayload was null.";
                    _logger?.Log(new DiagnosticEntry(DiagnosticSeverity.Warning, "CNC-LLM-PARSE", ChannelName, LastError));
                    return;
                }

                // Atomic commit of (user, assistant) pair ONLY after HTTP + parse succeeded!
                lock (_turns)
                {
                    _turns.Add(("user", perceptionJsonl));
                    _turns.Add(("assistant", cleanedJson));
                    while (_turns.Count > 12)
                    {
                        _turns.RemoveRange(0, 2);
                    }
                }

                LastError = string.Empty;
                var env = TacticalStreamEnvelope.Create(
                    Interlocked.Increment(ref _intentSeq),
                    TacticalPacketType.TACTICAL_INTENT,
                    perception.SeatId,
                    perception.WorldTick,
                    perception.MatchTimeSec,
                    intentPayload);
                _inbox.Post(env);
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown cancellation
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                _logger?.Log(new DiagnosticEntry(DiagnosticSeverity.Warning, "CNC-LLM-ERR", ChannelName, $"Inference error: {ex.Message}"));
            }
            finally
            {
                Interlocked.Exchange(ref _inFlight, 0);
            }
        }

        private static string StripMarkdownCodeFence(string raw)
        {
            string s = raw.Trim();
            if (!s.StartsWith("```", StringComparison.Ordinal)) return s;
            int firstNewline = s.IndexOf('\n');
            if (firstNewline < 0) return s;
            int lastFence = s.LastIndexOf("```", StringComparison.Ordinal);
            if (lastFence > firstNewline)
            {
                return s.Substring(firstNewline + 1, lastFence - firstNewline - 1).Trim();
            }
            return s.Substring(firstNewline + 1).Trim();
        }

        private static string Truncate(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s) || s.Length <= maxLen) return s ?? string.Empty;
            return s.Substring(0, maxLen) + "...";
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
