using System;
using Cnc.AgentBridge;
using Cnc.Core;
using Cnc.Rendering;
using Cnc.Simulation;
using UnityEngine;

namespace Cnc.LookDev
{
    public enum AiTransportMode
    {
        Loopback = 0,
        TcpJsonlServer = 1,
        OpenAiCompatibleLlm = 2
    }

    /// <summary>
    /// Attaches an AI Commander (AgentCommanderSession + MatchBlackboxRecorder) to BattlefieldBootstrap's
    /// AI seat while preserving the strict compile boundary between Cnc.Rendering and Cnc.AgentBridge.
    /// </summary>
    [RequireComponent(typeof(BattlefieldBootstrap))]
    public sealed class BattlefieldAgentBinder : MonoBehaviour
    {
        [SerializeField] private AiTransportMode transportMode = AiTransportMode.Loopback;
        [SerializeField] private int tcpPort = 19790;
        [SerializeField] private string llmEndpointUrl = "https://api.deepseek.com/v1/chat/completions";
        [SerializeField] private string llmModelName = "deepseek-chat";
        [SerializeField] private string apiKeyEnvVar = "DEEPSEEK_API_KEY";

        private BattlefieldBootstrap _bootstrap;
        private DisposableScope _agentScope;
        private AgentCommanderSession _session;

        public AgentCommanderSession ActiveSession => _session;

        private void OnEnable()
        {
            _bootstrap = GetComponent<BattlefieldBootstrap>();
            if (_bootstrap != null)
            {
                _bootstrap.OnMatchBooted += HandleMatchBooted;
                _bootstrap.OnAfterSimTick += HandleAfterSimTick;
            }
        }

        private void OnDisable()
        {
            if (_bootstrap != null)
            {
                _bootstrap.OnMatchBooted -= HandleMatchBooted;
                _bootstrap.OnAfterSimTick -= HandleAfterSimTick;
            }
            _agentScope?.Dispose();
            _agentScope = null;
            _session = null;
        }

        private void HandleMatchBooted(SimulationWorld world, IPlayerSeat aiSeat)
        {
            _agentScope?.Dispose();
            _agentScope = new DisposableScope("BattlefieldAgentSession");

            ITacticalStreamChannel channel = CreateChannel();
            _agentScope.Track(channel);

            string matchId = $"match_{DateTime.UtcNow:yyyyMMdd_HHmmss}";
            var blackbox = new MatchBlackboxRecorder(ContentPacksPathResolver.ResolveMatchLogsDirectory(), matchId);
            _agentScope.Track(blackbox);

            _session = new AgentCommanderSession(world, aiSeat, channel, blackbox, heartbeatIntervalSec: 4.0f);
            _agentScope.Track(_session);
            _session.SendMatchInit(matchId);
        }

        private void HandleAfterSimTick()
        {
            _session?.StepAfterSimTick();
        }

        private ITacticalStreamChannel CreateChannel()
        {
            var logger = new UnityCncLogger();
            switch (transportMode)
            {
                case AiTransportMode.TcpJsonlServer:
                    var tcp = new TcpJsonlStreamChannel(tcpPort, logger);
                    tcp.StartListening();
                    return tcp;

                case AiTransportMode.OpenAiCompatibleLlm:
                    string key = Environment.GetEnvironmentVariable(apiKeyEnvVar) ?? string.Empty;
                    return new OpenAiCompatibleStreamChannel(new LlmEndpointConfig
                    {
                        ProviderName = "LLM",
                        EndpointUrl = llmEndpointUrl,
                        ModelName = llmModelName,
                        ApiKey = key
                    }, logger);

                default:
                    return new LoopbackTacticalChannel("Loopback_SkirmishAI");
            }
        }
    }
}
