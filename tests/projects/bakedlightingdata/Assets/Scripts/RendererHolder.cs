using UnityEngine;

/// <summary>Holds a serialized reference to a prefab instance's <see cref="MeshRenderer"/> so
/// Unity writes a stripped component document in the scene YAML, exercising the prefab-source
/// lookup fallback in <c>BakedLighting.Find</c>.</summary>
public class RendererHolder : MonoBehaviour
{
    public MeshRenderer targetRenderer;
}
