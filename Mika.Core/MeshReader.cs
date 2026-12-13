using System.Globalization;
using System.Numerics;
using System.Text.Json;

namespace Mika.Core;

public readonly record struct Triangle(Vector3 A, Vector3 B, Vector3 C);

public static class MeshReader
{
    const int FaceLimit = 3000;

    public static Triangle[] Read(string path, CancellationToken token)
    {
        PreviewReader.Validate(path);
        using var stream = File.OpenRead(path);
        if (stream.Length > 8 * 1024 * 1024) throw new InvalidDataException("模型超过 8 MiB");
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        List<Triangle> faces = [];
        void Add(Vector3 a, Vector3 b, Vector3 c)
        {
            token.ThrowIfCancellationRequested();
            if (faces.Count >= FaceLimit) throw new InvalidDataException("预览上限为 3000 个三角形");
            if (!float.IsFinite(a.LengthSquared() + b.LengthSquared() + c.LengthSquared()))
                throw new InvalidDataException("坐标无效");
            faces.Add(new(a, b, c));
        }
        string extension = Path.GetExtension(path).ToLowerInvariant();
        if (extension is ".gltf" or ".glb") ReadGltf(data, extension == ".glb", Add);
        else if (extension == ".stl" && data.Length >= 84 && 84 + BitConverter.ToUInt32(data, 80) * 50L == data.Length)
        {
            for (int i = 96; i < data.Length; i += 50) Add(Vector(data, i), Vector(data, i + 12), Vector(data, i + 24));
        }
        else
        {
            using var reader = new StreamReader(new MemoryStream(data));
            List<Vector3> vertices = [];
            while (reader.ReadLine() is { } line)
            {
                token.ThrowIfCancellationRequested();
                if (line.Length > 65536 || vertices.Count > 100000) throw new InvalidDataException("模型过于复杂");
                var values = line.Split('#', 2)[0].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (values.Length < 4) continue;
                if (values[0] is "vertex" or "v")
                {
                    float At(int index) => float.Parse(values[index], CultureInfo.InvariantCulture);
                    vertices.Add(new(At(1), At(2), At(3)));
                    if (values[0] == "vertex" && vertices.Count == 3)
                    {
                        Add(vertices[0], vertices[1], vertices[2]);
                        vertices.Clear();
                    }
                }
                if (values[0] == "f")
                {
                    Vector3 Get(int i)
                    {
                        int index = int.Parse(values[i].Split('/')[0]);
                        return vertices[index < 0 ? vertices.Count + index : index - 1];
                    }
                    for (int i = 3; i < values.Length; i++) Add(Get(1), Get(i - 1), Get(i));
                }
            }
        }
        if (faces.Count == 0) throw new InvalidDataException("未找到三角面");
        return faces.ToArray();
    }

    static Vector3 Vector(byte[] data, int i) =>
        new(BitConverter.ToSingle(data, i), BitConverter.ToSingle(data, i + 4), BitConverter.ToSingle(data, i + 8));

    static void ReadGltf(byte[] data, bool binary, Action<Vector3, Vector3, Vector3> add)
    {
        int length = binary ? BitConverter.ToInt32(data, 12) : data.Length;
        using var doc = JsonDocument.Parse(data.AsMemory(binary ? 20 : 0, length));
        var root = doc.RootElement;
        byte[] buffer;
        if (binary) buffer = data.AsSpan(checked(28 + length)).ToArray();
        else
        {
            string uri = root.GetProperty("buffers")[0].GetProperty("uri").GetString()!;
            if (!uri.StartsWith("data:", StringComparison.Ordinal) || !uri.Contains(";base64,"))
                throw new InvalidDataException("禁止加载外部模型资源");
            buffer = Convert.FromBase64String(uri[(uri.IndexOf(',') + 1)..]);
        }
        static int Value(JsonElement element, string key, int fallback = 0) =>
            element.TryGetProperty(key, out var field) ? field.GetInt32() : fallback;
        (int Offset, int Stride, int Count, int Type) Access(int id, bool position)
        {
            var a = root.GetProperty("accessors")[id];
            var view = root.GetProperty("bufferViews")[a.GetProperty("bufferView").GetInt32()];
            var type = Value(a, "componentType");
            if (Value(view, "buffer") != 0 || a.TryGetProperty("sparse", out _) ||
                (position ? type != 5126 || a.GetProperty("type").GetString() != "VEC3" : type is not (5121 or 5123 or 5125)))
                throw new InvalidDataException("不支持该顶点格式");
            int size = position ? 12 : type == 5121 ? 1 : type == 5123 ? 2 : 4;
            return (checked(Value(a, "byteOffset") + Value(view, "byteOffset")), Value(view, "byteStride", size), Value(a, "count"), type);
        }
        foreach (var mesh in root.GetProperty("meshes").EnumerateArray())
        foreach (var primitive in mesh.GetProperty("primitives").EnumerateArray())
        {
            if (Value(primitive, "mode", 4) != 4) throw new InvalidDataException("仅支持三角形");
            var positions = Access(primitive.GetProperty("attributes").GetProperty("POSITION").GetInt32(), true);
            bool indexed = primitive.TryGetProperty("indices", out var indices);
            var entries = indexed ? Access(indices.GetInt32(), false) : positions;
            Vector3 Point(int i)
            {
                int at = checked(entries.Offset + i * entries.Stride);
                int index = !indexed ? i : entries.Type switch
                {
                    5121 => buffer[at], 5123 => BitConverter.ToUInt16(buffer, at), _ => BitConverter.ToInt32(buffer, at)
                };
                if (index < 0 || index >= positions.Count) throw new InvalidDataException("索引越界");
                return Vector(buffer, checked(positions.Offset + index * positions.Stride));
            }
            for (int i = 0; i + 2 < entries.Count; i += 3) add(Point(i), Point(i + 1), Point(i + 2));
        }
    }
}
