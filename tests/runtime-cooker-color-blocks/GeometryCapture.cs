using System.Text.Json;
using UnityEngine;

/// <summary>
/// 可选的旧新完整输出比对出口。只在显式指定路径时写隔离夹具的网格/变换/排序/材质纯值，
/// 不包含随构造次数变化的原生指针，不读取真实游戏。断言仍在 Program 中独立执行。
/// </summary>
internal static class GeometryCapture
{
    private static readonly List<object> Samples = new();

    internal static void Add(string label, IEnumerable<GameObject> roots)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("COOKER_GEOMETRY_OUTPUT"))) return;
        Samples.Add(new { label, roots = roots.OrderBy(root => root.transform.position.x).Select(root =>
        {
            var mesh = root.Components.OfType<MeshFilter>().Single().sharedMesh;
            var renderer = root.Components.OfType<MeshRenderer>().Single();
            var material = renderer.sharedMaterial!;
            return new
            {
                root.activeSelf, root.layer, position = root.transform.position, localPosition = root.transform.localPosition,
                scale = root.transform.localScale, renderer.sortingLayerID, renderer.sortingOrder,
                vertices = Enumerable.Range(0, mesh.vertices.Length).Select(index => mesh.vertices[index]).ToArray(),
                uv = Enumerable.Range(0, mesh.uv.Length).Select(index => mesh.uv[index]).ToArray(),
                colors = Enumerable.Range(0, mesh.colors32.Length).Select(index => mesh.colors32[index]).ToArray(),
                triangles = Enumerable.Range(0, mesh.triangles.Length).Select(index => mesh.triangles[index]).ToArray(),
                shader = material.shader.name, material.ColorAssignments, material.VectorAssignments,
                textureWidth = material.mainTexture!.width, textureHeight = material.mainTexture.height,
            };
        }).ToArray() });
    }

    internal static void Save()
    {
        var path = Environment.GetEnvironmentVariable("COOKER_GEOMETRY_OUTPUT");
        if (!string.IsNullOrEmpty(path)) File.WriteAllText(path, JsonSerializer.Serialize(Samples));
    }
}
