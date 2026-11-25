Shader "CNC/UiCardVeil"
{
    Properties
    {
        _MainTex ("Frosted Veil Texture", 2D) = "white" {}
        _VeilColor ("Veil Color", Color) = (0.05, 0.06, 0.08, 0.62)
        _EdgeColor ("Edge Glow Color", Color) = (1.0, 0.89, 0.50, 0.75)
        _Progress ("Progress (0..1)", Range(0, 1)) = 0.0
        _Mode ("Mode (0=CW, 1=CCW, 2=TopDown, 3=BottomUp)", Float) = 1.0
    }
    SubShader
    {
        Tags { "Queue"="Transparent" "RenderType"="Transparent" "IgnoreProjector"="True" }
        Cull Off
        Lighting Off
        ZWrite Off
        ZTest Always
        Blend SrcAlpha OneMinusSrcAlpha

        Pass
        {
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            fixed4 _VeilColor;
            fixed4 _EdgeColor;
            float _Progress;
            float _Mode;

            struct appdata
            {
                float4 vertex : POSITION;
                float2 uv : TEXCOORD0;
            };

            struct v2f
            {
                float4 pos : SV_POSITION;
                float2 uv : TEXCOORD0;
            };

            v2f vert(appdata v)
            {
                v2f o;
                o.pos = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.uv, _MainTex);
                return o;
            }

            fixed4 frag(v2f i) : SV_Target
            {
                float p = saturate(_Progress);
                if (p >= 0.999) discard;

                float2 uv = i.uv;
                // Sample optional frosted noise/grid texture
                fixed4 texCol = tex2D(_MainTex, uv);

                float mask = 0.0;
                float edge = 0.0;

                if (_Mode < 1.5)
                {
                    // Radial sweep starting from 12 o'clock (top center: dx=0, dy=+1)
                    // Note: in Unity IMGUI Graphics.DrawTexture, uv.y=1 is top, uv.y=0 is bottom.
                    float2 d = uv - float2(0.5, 0.5);
                    // Clockwise angle from 12 o'clock in [0, 1): atan2(x, y)
                    float angCW = atan2(d.x, d.y) / 6.2831853;
                    if (angCW < 0.0) angCW += 1.0;

                    float frac = (_Mode < 0.5) ? angCW : (1.0 - angCW);
                    // Pixels with frac >= p are STILL covered by the frosted veil; frac < p are revealed!
                    float aa = 0.0045;
                    mask = smoothstep(p - aa, p + aa, frac);

                    // Crisp anti-aliased glowing sweep edge right at frac == p (when progress > 0.005)
                    if (p > 0.005 && _EdgeColor.a > 0.01)
                    {
                        float dist = abs(frac - p);
                        edge = (1.0 - smoothstep(0.0, 0.014, dist)) * step(0.005, p);
                    }
                }
                else if (_Mode < 2.5)
                {
                    // Mode 2: VerticalTopDown (veil recedes from top toward bottom, or top uncovered down to bottom)
                    // Top is uv.y = 1, bottom is uv.y = 0 -> fracFromTop = 1.0 - uv.y
                    float frac = 1.0 - uv.y;
                    float aa = 0.01;
                    mask = smoothstep(p - aa, p + aa, frac);
                    if (p > 0.005 && _EdgeColor.a > 0.01)
                    {
                        edge = 1.0 - smoothstep(0.0, 0.025, abs(frac - p));
                    }
                }
                else
                {
                    // Mode 3: VerticalBottomUp (revealed from bottom uv.y=0 upward to top uv.y=1)
                    float frac = uv.y;
                    float aa = 0.01;
                    mask = smoothstep(p - aa, p + aa, frac);
                    if (p > 0.005 && _EdgeColor.a > 0.01)
                    {
                        edge = 1.0 - smoothstep(0.0, 0.025, abs(frac - p));
                    }
                }

                fixed4 veil = fixed4(_VeilColor.rgb * texCol.rgb, _VeilColor.a * texCol.a * mask);
                fixed4 glow = fixed4(_EdgeColor.rgb, _EdgeColor.a * edge);

                // Composite glow over veil
                fixed outA = saturate(veil.a + glow.a * (1.0 - veil.a));
                if (outA < 0.002) discard;
                fixed3 outRgb = (veil.rgb * veil.a * (1.0 - glow.a) + glow.rgb * glow.a) / max(0.001, outA);
                return fixed4(outRgb, outA);
            }
            ENDCG
        }
    }
}
