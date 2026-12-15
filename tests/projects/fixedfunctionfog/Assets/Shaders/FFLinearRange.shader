Shader "Probe/FFLinearRange" {
    SubShader {
        Pass {
            Lighting Off
            Fog { Mode Linear Range 1, 4 }
            Color (1, 1, 1, 1)
        }
    }
}
