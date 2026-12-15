Shader "Probe/FFLinearColor" {
    SubShader {
        Pass {
            Lighting Off
            Fog { Mode Linear Color (1, 0, 0, 1) }
            Color (1, 1, 1, 1)
        }
    }
}
