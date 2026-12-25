using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using N = System.Numerics;

namespace MFLColoring
{
    /// Between Unity's vectors and System.Numerics, which the paint engine uses. Same memory layout, so arrays copy whole.
    static class Convert
    {
        public static N.Vector3 ToNumerics(this Vector3 v) => new(v.x, v.y, v.z);
        public static Vector3 ToUnity(this N.Vector3 v) => new(v.X, v.Y, v.Z);

        /// System.Numerics multiplies vectors from the other side, so rows and columns swap.
        public static N.Matrix4x4 ToNumerics(this Matrix4x4 m) => new(
            m.m00, m.m10, m.m20, m.m30, m.m01, m.m11, m.m21, m.m31, m.m02, m.m12, m.m22, m.m32, m.m03, m.m13, m.m23, m.m33);

        public static N.Vector3[] ToNumerics(Il2CppStructArray<Vector3> source) =>
            MemoryMarshal.Cast<Vector3, N.Vector3>(source.AsSpan()).ToArray();

        public static Il2CppStructArray<Vector3> ToUnity(List<N.Vector3> source)
        {
            var result = new Il2CppStructArray<Vector3>(source.Count);
            MemoryMarshal.Cast<N.Vector3, Vector3>(CollectionsMarshal.AsSpan(source)).CopyTo(result.AsSpan());
            return result;
        }

        public static Il2CppStructArray<Vector2> ToUnity(List<N.Vector2> source)
        {
            var result = new Il2CppStructArray<Vector2>(source.Count);
            MemoryMarshal.Cast<N.Vector2, Vector2>(CollectionsMarshal.AsSpan(source)).CopyTo(result.AsSpan());
            return result;
        }
    }
}
