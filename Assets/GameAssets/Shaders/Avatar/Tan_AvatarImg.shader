Shader "Tan/Tan_AvatarImg"
{
    Properties
    {
        _MainTex ("Texture", 2D) = "white" {}
        //_MaskRadius ("MaskRadius", Range(0.0, 0.5)) = 0.4
        _OutlineWidth ("OutlineWidth", Range(0.0, 0.1)) = 0.015
        _OutlineColor ("OutlineColor", Color) = (1, 1, 1, 1)
    }
    SubShader
    {
        Tags
        {
            "RenderType" = "Opaque"
            "Queue" = "Geometry"
            "RenderPipeline" = "UniversalPipeline"
        }
        
        //Cull Off
        ZWrite On

        Pass
        {
            Tags
            {
                "LightMode" = "UniversalForward"
            }
            
            HLSLPROGRAM
            #pragma vertex vert
            #pragma fragment frag

            #include "Packages/com.unity.render-pipelines.universal/ShaderLibrary/Core.hlsl"

            struct Attributes
            {
                float4 positionOS : POSITION;
                float2 uv :         TEXCOORD0;
            };

            struct Varyings
            {
                float4 positionCS : SV_POSITION;
                float2 uv :          TEXCOORD0;

                UNITY_VERTEX_OUTPUT_STEREO
            };

            CBUFFER_START(UnityPerMaterial)
            float4 _MainTex_ST;
            //half _MaskRadius;
            half _OutlineWidth;
            half4 _OutlineColor;
            CBUFFER_END

            TEXTURE2D(_MainTex);
            SAMPLER(sampler_MainTex);

            Varyings vert(Attributes i)
            {
                Varyings o;

				UNITY_INITIALIZE_VERTEX_OUTPUT_STEREO(o);

                o.positionCS = TransformObjectToHClip(i.positionOS.xyz);
            	o.uv = i.uv;
                return o;
            }

            half4 frag(Varyings i) : SV_Target
            {
                UNITY_SETUP_STEREO_EYE_INDEX_POST_VERTEX(i);

                half4 color = SAMPLE_TEXTURE2D(_MainTex, sampler_MainTex, i.uv);
				half dis = distance(half2(.5, .5), i.uv);
				//half mask01 = step(dis, _MaskRadius);
				//half mask02 = step(dis - _OutlineWidth, _MaskRadius);
				//clip(mask02 - 0.5);
				//color = lerp(color, _OutlineColor, saturate(mask02 - mask01));

            	half a = 0.5 - _OutlineWidth;
            	half outlineMask = smoothstep(a, a + 0.01, dis);
            	color = lerp(color, _OutlineColor, outlineMask);
            	
                return color;
            }
            ENDHLSL
        }
    }
}
