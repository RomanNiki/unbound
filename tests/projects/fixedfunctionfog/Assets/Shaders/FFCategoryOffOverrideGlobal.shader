Shader "Probe/FFCategoryOffOverrideGlobal" {
    Category {
        Lighting Off
        Fog { Mode Off }
        SubShader {
            Pass {
                Fog { Mode Global }
                Color (1, 1, 1, 1)
            }
        }
    }
}
