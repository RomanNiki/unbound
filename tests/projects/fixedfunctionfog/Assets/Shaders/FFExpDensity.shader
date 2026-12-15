Shader "Probe/FFExpDensity" {
    SubShader {
        Pass {
            Lighting Off
            Fog { Mode Exp Density 0.8 }
            Color (1, 1, 1, 1)
        }
    }
}
