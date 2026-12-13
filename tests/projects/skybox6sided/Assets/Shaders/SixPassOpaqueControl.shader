Shader "Custom/SixPassOpaqueControl"
{
    SubShader
    {
        Tags { "Queue"="Geometry" "RenderType"="Opaque" }
        Cull Off ZWrite Off
        Pass
        {
            CGPROGRAM
            #include "UnityCG.cginc"
            #pragma vertex v
            #pragma fragment f
            struct a { float4 p : POSITION; };
            float4 v(a i) : SV_POSITION { return UnityObjectToClipPos(i.p); }
            half4 f() : SV_Target { return half4(0.1, 0, 0, 1); }
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #include "UnityCG.cginc"
            #pragma vertex v
            #pragma fragment f
            struct a { float4 p : POSITION; };
            float4 v(a i) : SV_POSITION { return UnityObjectToClipPos(i.p); }
            half4 f() : SV_Target { return half4(0.2, 0, 0, 1); }
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #include "UnityCG.cginc"
            #pragma vertex v
            #pragma fragment f
            struct a { float4 p : POSITION; };
            float4 v(a i) : SV_POSITION { return UnityObjectToClipPos(i.p); }
            half4 f() : SV_Target { return half4(0.3, 0, 0, 1); }
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #include "UnityCG.cginc"
            #pragma vertex v
            #pragma fragment f
            struct a { float4 p : POSITION; };
            float4 v(a i) : SV_POSITION { return UnityObjectToClipPos(i.p); }
            half4 f() : SV_Target { return half4(0.4, 0, 0, 1); }
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #include "UnityCG.cginc"
            #pragma vertex v
            #pragma fragment f
            struct a { float4 p : POSITION; };
            float4 v(a i) : SV_POSITION { return UnityObjectToClipPos(i.p); }
            half4 f() : SV_Target { return half4(0.5, 0, 0, 1); }
            ENDCG
        }
        Pass
        {
            CGPROGRAM
            #include "UnityCG.cginc"
            #pragma vertex v
            #pragma fragment f
            struct a { float4 p : POSITION; };
            float4 v(a i) : SV_POSITION { return UnityObjectToClipPos(i.p); }
            half4 f() : SV_Target { return half4(0.6, 0, 0, 1); }
            ENDCG
        }
    }
}
