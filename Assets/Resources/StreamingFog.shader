Shader "Hidden/Voxel Colony/Streaming Fog"
{
    SubShader
    {
        Tags { "RenderPipeline"="UniversalPipeline" "Queue"="Overlay" "RenderType"="Transparent" }
        Pass
        {
            Cull Off
            ZWrite Off
            ZTest Always
            Blend SrcAlpha OneMinusSrcAlpha

            HLSLPROGRAM
            #pragma target 4.5
            #pragma vertex Vert
            #pragma fragment Frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/DeclareDepthTexture.hlsl"

            struct ChunkSlot
            {
                int4 cell;
                float4 transition;
            };

            StructuredBuffer<ChunkSlot> _LoadedChunks;
            float _ChunkMask;
            float _ChunkSize;
            float _Encroachment;
            float _OpaqueDepth;
            float _FogTime;
            float3 _ChunkBoundsMin;
            float3 _ChunkBoundsMax;
            float4 _FogColor;

            uint ChunkHash(int3 cell)
            {
                uint3 key = asuint(cell);
                uint hash = key.x * 73856093u ^ key.y * 19349663u ^ key.z * 83492791u;
                hash ^= hash >> 16;
                hash *= 0x7feb352du;
                return hash ^ (hash >> 15);
            }

            float ChunkFogOpacity(int3 cell)
            {
                uint mask = (uint)_ChunkMask;
                uint slot = ChunkHash(cell) & mask;
                [loop]
                for (uint probe = 0; probe <= mask; probe++)
                {
                    ChunkSlot entry = _LoadedChunks[slot];
                    if (entry.cell.w == 0) return -1.0;
                    if (all(entry.cell.xyz == cell))
                    {
                        float4 fade = entry.transition;
                        if (_FogTime >= fade.y) return fade.w;
                        return lerp(fade.z, fade.w, smoothstep(fade.x, fade.y, _FogTime));
                    }
                    slot = (slot + 1u) & mask;
                }
                return -1.0;
            }

            float4 Vert(float3 positionOS : POSITION) : SV_POSITION
            {
                return float4(positionOS.xy, UNITY_NEAR_CLIP_VALUE, 1.0);
            }

            float TraceChunkFog(float3 origin, float3 direction, float surfaceDistance)
            {
                const float epsilon = 0.0001;
                float3 raySign = step(0.0, direction) * 2.0 - 1.0;
                float3 inverse = raySign / max(abs(direction), 1e-8);
                float3 slabA = (_ChunkBoundsMin - origin) * inverse;
                float3 slabB = (_ChunkBoundsMax - origin) * inverse;
                float3 entry = min(slabA, slabB);
                float3 exit = max(slabA, slabB);
                float boundsEntry = max(entry.x, max(entry.y, entry.z));
                float distance = max(0.0, boundsEntry);
                float boundsExit = min(exit.x, min(exit.y, exit.z));
                if (distance > boundsExit || distance > surfaceDistance + epsilon) return 0.0;

                float reach = _Encroachment / _ChunkSize;
                float opaqueReach = _OpaqueDepth / _ChunkSize;
                // Include one sample just past the loaded bounds so the outer wall is encountered.
                float end = min(surfaceDistance + max(reach, epsilon), boundsExit + epsilon);
                int3 cell = (int3)floor(origin + direction * (distance + epsilon));
                int3 cellStep = (int3)raySign;
                float3 next = ((float3)cell + max(raySign, 0.0) - origin) * inverse;
                float3 delta = abs(inverse);
                next = lerp(next, 1e9, step(abs(direction), 1e-8));
                int steps = (int)ceil(max(0.0, end - distance) * dot(abs(direction), float3(1, 1, 1))) + 4;
                float opacity = 0.0;
                bool enteredLoaded = false;
                bool enteredFromAbove = direction.y < 0.0 && entry.y >= boundsEntry - epsilon;

                [loop]
                for (int i = 0; i < steps && distance < end; i++)
                {
                    float crossing = min(next.x, min(next.y, next.z));
                    float chunkOpacity = ChunkFogOpacity(cell);
                    if (!enteredLoaded && chunkOpacity >= 0.0 && distance <= surfaceDistance + epsilon)
                    {
                        // Keep the roof open for Commander, but hide exposed side and underside cuts.
                        if (distance > epsilon && !enteredFromAbove) return 1.0;
                        enteredLoaded = true;
                    }
                    if (enteredLoaded)
                    {
                        float fromSurface = distance - surfaceDistance;
                        if (fromSurface <= 0.0 || (reach > 0.0 && fromSurface < reach))
                        {
                            float coverage = 1.0;
                            if (fromSurface > opaqueReach)
                                coverage = 1.0 - smoothstep(opaqueReach, reach, fromSurface);
                            opacity = max(opacity, (chunkOpacity < 0.0 ? 1.0 : chunkOpacity) * coverage);
                            if (opacity >= 1.0) return 1.0;
                        }
                    }

                    // Advance all tied axes at an edge or corner.
                    enteredFromAbove = direction.y < 0.0 && next.y <= crossing + epsilon;
                    if (next.x <= crossing) { cell.x += cellStep.x; next.x += delta.x; }
                    if (next.y <= crossing) { cell.y += cellStep.y; next.y += delta.y; }
                    if (next.z <= crossing) { cell.z += cellStep.z; next.z += delta.z; }
                    distance = crossing;
                }
                return opacity;
            }

            float4 Frag(float4 positionCS : SV_POSITION) : SV_Target
            {
                float2 uv = GetNormalizedScreenSpaceUV(positionCS);
                float depth = SampleSceneDepth(uv);
                #if UNITY_REVERSED_Z
                    bool background = depth <= 0.0;
                #else
                    bool background = depth >= 1.0;
                    depth = lerp(UNITY_NEAR_CLIP_VALUE, 1.0, depth);
                #endif

                float3 origin = ComputeWorldSpacePosition(uv, UNITY_NEAR_CLIP_VALUE, UNITY_MATRIX_I_VP) / _ChunkSize;
                // Empty pixels still need to trace the unloaded boundary, using the camera far plane.
                float rayDepth = background ? UNITY_RAW_FAR_CLIP_VALUE : depth;
                float3 ray = ComputeWorldSpacePosition(uv, rayDepth, UNITY_MATRIX_I_VP) / _ChunkSize - origin;
                float surfaceDistance = length(ray);
                if (surfaceDistance < 1e-6) discard;
                float3 direction = ray / surfaceDistance;
                float opacity = TraceChunkFog(origin, direction, surfaceDistance);
                // Keep horizon cuts hidden without obscuring the sky or sun higher overhead.
                if (background)
                    opacity *= 1.0 - smoothstep(0.0348995, 0.2079117, direction.y); // 2 to 12 degrees.
                if (opacity <= 0.0) discard;
                return float4(_FogColor.rgb, opacity);
            }
            ENDHLSL
        }
    }
}
