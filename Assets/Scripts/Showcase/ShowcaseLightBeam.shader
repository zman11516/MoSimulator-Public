// The showcase's light-show beams: the visible shaft of a stage spot light in haze, and the glow at its lens.
// Additive and unlit. A beam is an open cone (uv.y runs from the lens to the far end): it fades along its length
// and toward its silhouette, so it reads as a soft volume instead of a solid cone, and it fades out near the camera.
// With _Radial set it draws a round glow on a camera-facing quad instead (the lens flare).
Shader "MoSim/Showcase/LightBeam"
{
    Properties
    {
        _Color ("Color", Color) = (1, 1, 1, 1)
        _Intensity ("Intensity", Float) = 0.35
        _Radial ("Round glow (lens flare)", Float) = 0
        _EdgePower ("Edge softness", Float) = 2
        _LengthPower ("Fade along the beam", Float) = 1.2
        _NearFade ("Fade near the camera (m)", Float) = 1.5
    }

    SubShader
    {
        Tags { "RenderType" = "Transparent" "Queue" = "Transparent+10" "RenderPipeline" = "UniversalPipeline" "IgnoreProjector" = "True" }

        Pass
        {
            Name "Beam"
            Tags { "LightMode" = "SRPDefaultUnlit" }
            Blend One One
            ZWrite Off
            Cull Off

            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            CBUFFER_START(UnityPerMaterial)
                half4 _Color;
                half _Intensity;
                half _Radial;
                half _EdgePower;
                half _LengthPower;
                half _NearFade;
            CBUFFER_END

            struct Attributes
            {
                float4 positionOS : POSITION;
                float3 normalOS : NORMAL;
                float2 uv : TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float3 positionWS : TEXCOORD0;
                float3 normalWS : TEXCOORD1;
                float2 uv : TEXCOORD2;
            };

            Varyings vert(Attributes v)
            {
                Varyings o;
                o.positionWS = TransformObjectToWorld(v.positionOS.xyz);
                o.positionCS = TransformWorldToHClip(o.positionWS);
                o.normalWS = TransformObjectToWorldNormal(v.normalOS);
                o.uv = v.uv;
                return o;
            }

            half4 frag(Varyings i) : SV_Target
            {
                float3 toCam = GetCameraPositionWS() - i.positionWS;
                float dist = length(toCam);
                float3 view = toCam / max(dist, 1e-4);

                half a;
                if (_Radial > 0.5)
                {
                    float r = length(i.uv * 2.0 - 1.0);
                    a = pow(saturate(1.0 - r), 2.2);
                }
                else
                {
                    half edge = pow(saturate(abs(dot(normalize(i.normalWS), view))), _EdgePower);
                    half along = pow(saturate(1.0 - i.uv.y), _LengthPower);
                    a = edge * along;
                }
                a *= saturate((dist - 0.2) / max(_NearFade, 0.01));
                return half4(_Color.rgb * (a * _Intensity), 0);
            }
            ENDHLSL
        }
    }
}
