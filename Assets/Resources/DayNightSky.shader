Shader "Voxel Colony/Day Night Sky"
{
    Properties
    {
        _SunDirection ("Sun Direction", Vector) = (0, 1, 0, 0)
        _SunColor ("Sun Color", Color) = (1, 1, 1, 1)
        _HorizonColor ("Horizon Color", Color) = (0.65, 0.75, 0.85, 1)
        _ZenithColor ("Zenith Color", Color) = (0.18, 0.42, 0.78, 1)
        _Daylight ("Daylight", Range(0, 1)) = 1
        _SunRadius ("Sun Angular Radius", Float) = 0.0139626
        _MoonRadius ("Moon Angular Radius", Float) = 0.020944
        _RainIntensity ("Rain Intensity", Range(0, 1)) = 0
        _WeatherTime ("Weather Time", Float) = 0
        _CloudColor ("Cloud Color", Color) = (0.32, 0.36, 0.4, 1)
    }
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Background" "RenderType"="Background" "PreviewType"="Skybox" }
        Pass
        {
            Cull Off
            ZWrite Off
            HLSLPROGRAM
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                float4 _SunDirection;
                float4 _SunColor;
                float4 _HorizonColor;
                float4 _ZenithColor;
                float _Daylight;
                float _SunRadius;
                float _MoonRadius;
                float _RainIntensity;
                float _WeatherTime;
                float4 _CloudColor;
            CBUFFER_END

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 direction : TEXCOORD0;
            };

            Varyings Vert(float3 positionOS : POSITION)
            {
                Varyings output;
                output.positionCS = TransformObjectToHClip(positionOS);
                output.direction = TransformObjectToWorldDir(positionOS, false);
                return output;
            }

            float SquareDistance(float3 direction, float3 center)
            {
                float3 reference = abs(center.z) < 0.99 ? float3(0, 0, 1) : float3(1, 0, 0);
                float3 right = normalize(cross(reference, center));
                float3 up = cross(center, right);
                float2 offset = float2(dot(direction, right), dot(direction, up));
                return max(abs(offset.x), abs(offset.y)) / max(dot(direction, center), 0.00001);
            }

            float Square(float separation, float radius)
            {
                float edge = max(fwidth(separation), 0.00001);
                return 1.0 - smoothstep(radius - edge, radius + edge, separation);
            }

            float CloudNoise(float3 samplePosition)
            {
                float3 cell = floor(samplePosition);
                float3 blend = frac(samplePosition);
                blend = blend * blend * (3.0 - 2.0 * blend);
                float value = 0.0;
                for (int z = 0; z <= 1; z++)
                for (int y = 0; y <= 1; y++)
                for (int x = 0; x <= 1; x++)
                {
                    float3 corner = float3(x, y, z);
                    float hash = frac(sin(dot(cell + corner, float3(127.1, 311.7, 74.7))) * 43758.5453);
                    float3 weight = lerp(1.0 - blend, blend, corner);
                    value += hash * weight.x * weight.y * weight.z;
                }
                return value;
            }

            float4 Frag(Varyings input) : SV_Target
            {
                float3 direction = normalize(input.direction);
                float3 sunDirection = normalize(_SunDirection.xyz);
                float3 color = lerp(_HorizonColor.rgb, _ZenithColor.rgb,
                    pow(saturate(direction.y), 0.4));
                // Project onto each body's tangent plane for camera-independent square silhouettes.
                float sunDistance = SquareDistance(direction, sunDirection);
                float moonDistance = SquareDistance(direction, -sunDirection);
                float aboveHorizon = smoothstep(-0.01, 0.02, direction.y);
                float sun = Square(sunDistance, _SunRadius) * aboveHorizon * step(0.0, dot(direction, sunDirection));
                float moon = Square(moonDistance, _MoonRadius) * aboveHorizon * (1.0 - _Daylight)
                    * step(0.0, dot(direction, -sunDirection));
                float glow = exp(-sunDistance * sunDistance / (_SunRadius * _SunRadius * 16.0));
                color += _SunColor.rgb * glow * 0.15 * aboveHorizon * step(0.0, dot(direction, sunDirection));
                color = lerp(color, _SunColor.rgb * 1.5, sun);
                float moonShade = sqrt(saturate(1.0 - moonDistance * moonDistance / (_MoonRadius * _MoonRadius)));
                color = lerp(color, float3(0.65, 0.75, 0.9) * (0.65 + 0.35 * moonShade), moon);
                if (_RainIntensity > 0.0)
                {
                    float3 cloudPoint = direction * 7.0 + float3(_WeatherTime * 0.008, 0, _WeatherTime * 0.004);
                    float cloud = CloudNoise(cloudPoint) * 0.7 + CloudNoise(cloudPoint * 2.3) * 0.3;
                    float coverage = _RainIntensity * smoothstep(-0.05, 0.15, direction.y)
                        * lerp(0.85, 1.0, smoothstep(0.25, 0.65, cloud));
                    color = lerp(color, _CloudColor.rgb * lerp(0.65, 1.25, cloud), coverage);
                }
                return float4(color, 1.0);
            }
            ENDHLSL
        }
    }
}
