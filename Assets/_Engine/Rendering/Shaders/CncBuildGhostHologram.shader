Shader "CNC/BuildGhostHologram"
{
    Properties
    {
        _GhostColor ("Interior Hologram Color", Color) = (0.14, 0.88, 0.62, 0.42)
        _RimColor ("Fresnel Rim Color", Color) = (0.38, 1.0, 0.84, 0.95)
        _ScanDensity ("Scanline Density", Float) = 14.0
        _ScanSpeed ("Scanline Speed", Float) = 4.5
    }

    SubShader
    {
        Tags
        {
            "RenderType" = "Transparent"
            "RenderPipeline" = "UniversalPipeline"
            "Queue" = "Transparent+20"
            "IgnoreProjector" = "True"
        }

        Pass
        {
            Name "HologramForward"
            Tags { "LightMode" = "UniversalForward" }
            Blend SrcAlpha OneMinusSrcAlpha
            ZWrite Off
            ZTest LEqual
            Cull Back

            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                half4 _GhostColor;
                half4 _RimColor;
                float _ScanDensity;
                float _ScanSpeed;
            CBUFFER_END

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS   : NORMAL;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS   : TEXCOORD1;
            };

            Varyings Vert(Attributes input)
            {
                Varyings o;
                VertexPositionInputs pos = GetVertexPositionInputs(input.positionOS.xyz);
                o.positionCS = pos.positionCS;
                o.positionWS = pos.positionWS;
                o.normalWS = TransformObjectToWorldNormal(input.normalOS);
                return o;
            }

            half4 Frag(Varyings input) : SV_Target
            {
                half3 n = normalize(input.normalWS);
                half3 v = normalize(GetWorldSpaceViewDir(input.positionWS));
                half ndotv = saturate(abs(dot(n, v)));
                half fresnel = pow(1.0h - ndotv, 2.2h);

                // Crisp RA3 / Tempest Rising holographic blueprint scanline shimmer
                half scan = (half)(0.84 + 0.16 * sin(input.positionWS.y * _ScanDensity - _Time.y * _ScanSpeed));
                half topLight = saturate(n.y * 0.35h + 0.65h);

                half3 rgb = lerp(_GhostColor.rgb * topLight, _RimColor.rgb * 1.25h, saturate(fresnel * 0.85h)) * scan;
                half alpha = saturate(_GhostColor.a * (0.72h + 0.28h * scan) + fresnel * _RimColor.a * 0.58h);
                return half4(rgb, alpha);
            }
            ENDHLSL
        }
    }
}
