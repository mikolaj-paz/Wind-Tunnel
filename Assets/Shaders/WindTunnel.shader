Shader "Wind Tunnel/Field"
{
    Properties
    {
        _FieldTex ("Field", 2D) = "black" {}
        _ColorMap ("Color Map (LUT 256x1)", 2D) = "white" {}
        _VisibleST ("Visible Scale/Offset", Vector) = (1, 1, 0, 0)
        _Range ("Range (min, max)", Vector) = (-2, 1, 0, 0)
        _Inflow ("Inflow Speed", Float) = 1
        _Density ("Density", Float) = 1
        _View ("View", Integer) = 0
        _Smooth ("Smooth (0/1: linear sampling)", Integer) = 1
    }
    SubShader
    {
        Tags { "RenderType" = "Transparent" "Queue" = "Transparent" "RenderPipeline" = "UniversalPipeline" }
        ZWrite Off
        Cull Off

        Pass
        {
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            TEXTURE2D(_FieldTex);
            TEXTURE2D(_ColorMap);

            CBUFFER_START(UnityPerMaterial)
                float4 _FieldTex_TexelSize;
                float4 _VisibleST;
                float2 _Range;
                float _Inflow;
                float _Density;
                int _View;
                int _Smooth; // 0/1
            CBUFFER_END

            struct Attributes { float4 positionOS : POSITION; float2 uv : TEXCOORD0; };
            struct Varyings { float4 positionCS : SV_POSITION; float2 uv : TEXCOORD0; };

            Varyings vert(Attributes v)
            {
                Varyings o;
                o.positionCS = TransformObjectToHClip(v.positionOS.xyz);
                o.uv = v.uv * _VisibleST.xy + _VisibleST.zw;
                return o;
            }
            float ViewValue(float4 f)
            {
                if (_View == 1)
                {
                    // |v| / prędkość napływu: 1 = napływ, niezależnie od InflowSpeed.
                    return length(f.rg) / max(_Inflow, 1e-6);
                }
                return f.b / max(0.5 * _Density * _Inflow * _Inflow, 1e-6);
            }

            half4 frag(Varyings i) : SV_Target
            {
                float4 f = _Smooth != 0
                    ? SAMPLE_TEXTURE2D(_FieldTex, sampler_LinearClamp, i.uv)
                    : SAMPLE_TEXTURE2D(_FieldTex, sampler_PointClamp, i.uv);

                float t = saturate((ViewValue(f) - _Range.x) / (_Range.y - _Range.x));
                return SAMPLE_TEXTURE2D(_ColorMap, sampler_LinearClamp, float2(t * (255.0 / 256.0) + 0.5 / 256.0, 0.5));
            }
            ENDHLSL
        }
    }
}
