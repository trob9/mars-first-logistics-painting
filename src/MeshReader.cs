using System;
using System.Collections.Generic;
using System.IO;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using UnityEngine;
using UnityEngine.Rendering;
using V3 = System.Numerics.Vector3;

namespace MFLColoring
{
    /// Copies a game mesh into plain arrays, or returns null if it can't.
    ///
    /// Stations ship with their meshes only on the graphics card (Mesh.isReadable is false), and Unity's own
    /// GraphicsBuffer class is stripped from this build. So those are copied back through Direct3D itself.
    static class MeshReader
    {
        public static MeshData Read(Mesh mesh)
        {
            try
            {
                return mesh.isReadable ? ReadFromMemory(mesh) : ReadFromGraphicsCard(mesh);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning($"Can't paint on mesh '{mesh.name}': {e.Message}");
                return null;
            }
        }

        static MeshData ReadFromMemory(Mesh mesh)
        {
            // Mesh.triangles and Mesh.uv are missing from this game's stripped engine; the list versions work.
            var ids = new float[mesh.vertexCount];
            if (mesh.HasVertexAttribute(VertexAttribute.TexCoord0))
            {
                var uvs = new Il2CppSystem.Collections.Generic.List<Vector2>();
                mesh.GetUVs(0, uvs);
                var array = uvs.ToArray();
                for (int i = 0; i < ids.Length; i++) ids[i] = array[i].y;
            }
            var indices = new List<int>();
            for (int sub = 0; sub < mesh.subMeshCount; sub++)
            {
                if (mesh.GetTopology(sub) != MeshTopology.Triangles) continue;
                var part = new Il2CppSystem.Collections.Generic.List<int>();
                mesh.GetTriangles(part, sub);
                indices.AddRange(part.ToArray());
            }
            return new MeshData(Convert.ToNumerics(mesh.vertices), Convert.ToNumerics(mesh.normals), ids, indices.ToArray());
        }

        static MeshData ReadFromGraphicsCard(Mesh mesh)
        {
            if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11) throw new NotSupportedException("needs Direct3D 11");
            var streams = new Dictionary<int, byte[]>();
            float[] Attribute(VertexAttribute attribute, int parts)
            {
                int stream = mesh.GetVertexAttributeStream(attribute), stride = mesh.GetVertexBufferStride(stream), offset = mesh.GetVertexAttributeOffset(attribute);
                var format = mesh.GetVertexAttributeFormat(attribute);
                if (!streams.TryGetValue(stream, out var bytes)) streams[stream] = bytes = ReadBuffer(mesh.GetNativeVertexBufferPtr(stream));
                var values = new float[mesh.vertexCount * parts];
                for (int i = 0; i < values.Length; i++)
                {
                    int at = i / parts * stride + offset, k = i % parts;
                    values[i] = format switch
                    {
                        VertexAttributeFormat.Float32 => BitConverter.ToSingle(bytes, at + k * 4),
                        VertexAttributeFormat.Float16 => (float)BitConverter.ToHalf(bytes, at + k * 2),
                        VertexAttributeFormat.SNorm8 => (sbyte)bytes[at + k] / 127f,
                        VertexAttributeFormat.SNorm16 => BitConverter.ToInt16(bytes, at + k * 2) / 32767f,
                        _ => throw new InvalidDataException($"unknown {attribute} format {format}"),
                    };
                }
                return values;
            }
            V3[] Vectors(VertexAttribute attribute)
            {
                var f = Attribute(attribute, 3);
                var v = new V3[mesh.vertexCount];
                for (int i = 0; i < v.Length; i++) v[i] = new V3(f[i * 3], f[i * 3 + 1], f[i * 3 + 2]);
                return v;
            }

            var positions = Vectors(VertexAttribute.Position);
            var normals = Vectors(VertexAttribute.Normal);
            var ids = new float[positions.Length];
            if (mesh.HasVertexAttribute(VertexAttribute.TexCoord0))
            {
                var uv = Attribute(VertexAttribute.TexCoord0, 2);
                for (int i = 0; i < ids.Length; i++) ids[i] = uv[i * 2 + 1];
            }

            var raw = ReadBuffer(mesh.GetNativeIndexBufferPtr());
            bool wide = mesh.indexFormat == IndexFormat.UInt32;
            var indices = new List<int>();
            for (int sub = 0; sub < mesh.subMeshCount; sub++)
            {
                if (mesh.GetTopology(sub) != MeshTopology.Triangles) continue;
                int start = (int)mesh.GetIndexStart(sub), count = (int)mesh.GetIndexCount(sub), first = (int)mesh.GetBaseVertex(sub);
                for (int i = start; i < start + count; i++)
                    indices.Add(first + (wide ? BitConverter.ToInt32(raw, i * 4) : BitConverter.ToUInt16(raw, i * 2)));
            }
            return new MeshData(positions, normals, ids, indices.ToArray());
        }

        /// Copy the buffer into one the processor may read, then read that.
        static unsafe byte[] ReadBuffer(IntPtr pointer)
        {
            if (pointer == IntPtr.Zero) throw new InvalidDataException("no graphics buffer");
            var buffer = (ID3D11Buffer*)pointer;
            ID3D11Device* device = null;
            ID3D11DeviceContext* context = null;
            ID3D11Multithread* threads = null;
            ID3D11Buffer* copy = null;
            try
            {
                D3D11_BUFFER_DESC description;
                buffer->GetDesc(&description);
                buffer->GetDevice(&device);
                device->GetImmediateContext(&context);
                // Unity draws from another thread; this makes Direct3D take turns.
                var id = new Guid("9B7E4E00-342C-4106-A19F-4F2704F689F0"); // ID3D11Multithread
                if (((IUnknown*)context)->QueryInterface(&id, (void**)&threads) < 0) throw new NotSupportedException("no thread protection");
                threads->SetMultithreadProtected(1);

                description.Usage = D3D11_USAGE.D3D11_USAGE_STAGING;
                description.BindFlags = description.MiscFlags = description.StructureByteStride = 0;
                description.CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ;
                if (device->CreateBuffer(&description, null, &copy) < 0) throw new IOException("no staging buffer");
                context->CopyResource((ID3D11Resource*)copy, (ID3D11Resource*)buffer);
                D3D11_MAPPED_SUBRESOURCE map;
                if (context->Map((ID3D11Resource*)copy, 0, D3D11_MAP.D3D11_MAP_READ, 0, &map) < 0) throw new IOException("can't read graphics memory");
                var bytes = new Span<byte>(map.pData, (int)description.ByteWidth).ToArray();
                context->Unmap((ID3D11Resource*)copy, 0);
                return bytes;
            }
            finally
            {
                if (copy != null) copy->Release();
                if (threads != null) threads->Release();
                if (context != null) context->Release();
                if (device != null) device->Release();
            }
        }
    }
}
