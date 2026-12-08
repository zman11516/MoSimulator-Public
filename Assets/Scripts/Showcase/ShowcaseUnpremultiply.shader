// Turns the showcase overlay's premultiplied picture (what UI and TextMeshPro leave over a clear texture) into
// straight alpha, the usual form for a ProRes 4444 file with transparency: colour divided back out by coverage.
Shader "Hidden/MoSim/Showcase/Unpremultiply"
{
    Properties
    {
        _MainTex ("Premultiplied overlay", 2D) = "black" {}
    }

    SubShader
    {
        Cull Off
        ZWrite Off
        ZTest Always
        Blend Off

        Pass
        {
            CGPROGRAM
            #pragma vertex vert_img
            #pragma fragment frag
            #include "UnityCG.cginc"

            sampler2D _MainTex;

            float4 frag(v2f_img i) : SV_Target
            {
                float4 c = tex2D(_MainTex, i.uv);
                c.a = saturate(c.a);
                c.rgb = c.a > 0.0005 ? saturate(c.rgb / c.a) : 0;
                return c;
            }
            ENDCG
        }
    }
}
