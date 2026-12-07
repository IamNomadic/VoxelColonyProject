Shader "Voxel Colony/Tile Lighting"
{
    Properties
    {
        _MainTex ("Atlas", 2D) = "white" {}
        _AlphaClip ("Alpha Clip", Float) = 0
        _Cutoff ("Cutoff", Range(0, 1)) = 0.5
        _SrcBlend ("Source Blend", Float) = 1
        _DstBlend ("Destination Blend", Float) = 0
        _ZWrite ("Depth Write", Float) = 1
        _Cull ("Cull", Float) = 2
        _TileSkyBrightness ("Sky Brightness", Float) = 1
        _TileMinimumBrightness ("Minimum Brightness", Range(0, 1)) = 0
        _TileLightingContrast ("Lighting Contrast", Range(0.25, 4)) = 1
        _TileBlockBrightness ("Block Brightness", Range(0, 2)) = 1
        _ChunkFade ("Chunk Fade", Range(0, 1)) = 1
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "RenderType"="Opaque" "Queue"="Geometry" }
        HLSLINCLUDE
        #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
        TEXTURE2D(_MainTex);
        SAMPLER(sampler_MainTex);
        CBUFFER_START(UnityPerMaterial)
            float4 _MainTex_ST;
            float _AlphaClip, _Cutoff, _TileSkyBrightness;
            float _TileMinimumBrightness, _TileLightingContrast, _TileBlockBrightness;
            float _ChunkFade;
        CBUFFER_END
        float4 _PlayerAura;
        float _PlayerAuraBrightness;
        struct Attributes
        {
            float3 position : POSITION;
            float3 normal : NORMAL;
            float2 uv : TEXCOORD0;
            float2 lighting : TEXCOORD1;
            float4 color : COLOR;
        };
        struct Varyings
        {
            float4 position : SV_POSITION;
            float2 uv : TEXCOORD0;
            float2 lighting : TEXCOORD1;
            float4 color : COLOR;
            float3 normalWS : TEXCOORD2;
            float3 positionWS : TEXCOORD3;
        };
        Varyings Vert(Attributes input)
        {
            Varyings output;
            output.position = TransformObjectToHClip(input.position);
            output.uv = TRANSFORM_TEX(input.uv, _MainTex);
            output.lighting = input.lighting;
            output.color = input.color;
            output.normalWS = TransformObjectToWorldNormal(input.normal);
            output.positionWS = TransformObjectToWorld(input.position);
            return output;
        }
        float4 Surface(Varyings input)
        {
            if (_ChunkFade < 1.0)
            {
                // Ordered screen-space dither preserves depth and alpha-clipped foliage during the fade.
                float2 pixel = fmod(floor(input.position.xy), 4.0);
                float2 low = fmod(pixel, 2.0);
                float2 high = floor(pixel / 2.0);
                float threshold = 4.0 * (2.0 * low.x + 3.0 * low.y - 4.0 * low.x * low.y)
                    + 2.0 * high.x + 3.0 * high.y - 4.0 * high.x * high.y;
                clip(_ChunkFade - (threshold + 1.0) / 17.0);
            }
            float4 color = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, input.uv) * input.color;
            if (_AlphaClip > 0.5) clip(color.a - _Cutoff);
            return color;
        }
        ENDHLSL
        Pass
        {
            Name "Forward"
            Tags { "LightMode"="UniversalForwardOnly" }
            Blend [_SrcBlend] [_DstBlend]
            ZWrite [_ZWrite]
            Cull [_Cull]
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            float4 Frag(Varyings input) : SV_Target
            {
                float4 color = Surface(input);
                float brightness = pow(saturate(max(input.lighting.x * _TileBlockBrightness,
                    input.lighting.y * _TileSkyBrightness)), _TileLightingContrast);
                float aura = saturate(1.0 - distance(input.positionWS, _PlayerAura.xyz) /
                    max(_PlayerAura.w, 0.001));
                brightness = max(brightness, aura * aura * _PlayerAuraBrightness);
                color.rgb *= lerp(_TileMinimumBrightness, 1.0, brightness);
                return color;
            }
            ENDHLSL
        }
        Pass
        {
            Name "DepthNormals"
            Tags { "LightMode"="DepthNormalsOnly" }
            ZWrite [_ZWrite]
            Cull [_Cull]
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment DepthNormals
            #pragma multi_compile_fragment _ _GBUFFER_NORMALS_OCT
            float4 DepthNormals(Varyings input) : SV_Target
            {
                Surface(input);
                float3 normal = normalize(input.normalWS);
                #if defined(_GBUFFER_NORMALS_OCT)
                    float2 oct = PackNormalOctQuadEncode(normal);
                    return float4(PackFloat2To888(saturate(oct * 0.5 + 0.5)), 0.0);
                #else
                    return float4(normal, 0.0);
                #endif
            }
            ENDHLSL
        }
        Pass
        {
            Name "DepthOnly"
            Tags { "LightMode"="DepthOnly" }
            ZWrite [_ZWrite]
            ColorMask R
            Cull [_Cull]
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Depth
            float4 Depth(Varyings input) : SV_Target
            {
                Surface(input);
                return input.position.z;
            }
            ENDHLSL
        }
    }
}
