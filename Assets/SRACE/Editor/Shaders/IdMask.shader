// IdMask.shader: replacement shader for occlusion-aware labels (editor
// evaluation tools only). Every opaque object renders its _SraceId colour,
// set per renderer through a MaterialPropertyBlock; objects without one
// render black and still occlude. Transparent objects are not drawn.
Shader "Hidden/SRACE/IdMask"
{
    CGINCLUDE
    #include "UnityCG.cginc"

    float4 _SraceId;

    float4 vert(float4 vertex : POSITION) : SV_POSITION
    {
        return UnityObjectToClipPos(vertex);
    }

    fixed4 frag() : SV_Target
    {
        return _SraceId;
    }
    ENDCG

    SubShader
    {
        Tags { "RenderType" = "Opaque" }
        Pass
        {
            ZWrite On
            ZTest LEqual
            Cull Back
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            ENDCG
        }
    }

    SubShader
    {
        Tags { "RenderType" = "TransparentCutout" }
        Pass
        {
            ZWrite On
            ZTest LEqual
            Cull Back
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            ENDCG
        }
    }
}
