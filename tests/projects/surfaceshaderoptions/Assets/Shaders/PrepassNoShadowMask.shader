Shader "Probe/PrepassNoShadowMask"
{
    SubShader
    {
        Pass
        {
            Tags { "LightMode"="Deferred" }
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #pragma multi_compile_prepassfinal noshadowmask
            float4 vert(float4 v : POSITION) : SV_POSITION { return UnityObjectToClipPos(v); }
            fixed4 frag() : SV_Target { return fixed4(1,1,1,1); }
            ENDCG
        }
    }
}
