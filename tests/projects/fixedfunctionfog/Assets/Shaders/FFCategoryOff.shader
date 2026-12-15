Shader "Probe/FFCategoryOff" {
    Category {
        Lighting Off
        Fog { Mode Off }
        SubShader {
            Pass {
                Color (1, 1, 1, 1)
            }
        }
    }
}
