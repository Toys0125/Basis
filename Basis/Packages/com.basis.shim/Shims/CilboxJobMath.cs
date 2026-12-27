using System;
using System.Collections.Generic;
using System.Reflection;
using Unity.Mathematics;
using Unity.Scripting.LifecycleManagement;
using UnityEngine;

namespace Cilbox
{
	// Review the actual resolved member. A Unity value type alone says nothing
	// about thread affinity (for example, SmoothDamp can read Time.deltaTime).
	[NoAutoStaticsCleanup]
	internal static class CilboxJobMath
	{
		private static readonly HashSet<Type> Engine = new HashSet<Type>
		{
			typeof(Vector2), typeof(Vector3), typeof(Vector4), typeof(Vector2Int), typeof(Vector3Int),
			typeof(Quaternion), typeof(Matrix4x4), typeof(Color), typeof(Color32), typeof(Mathf)
		};

		private static readonly HashSet<Type> Mathematics = new HashSet<Type>
		{
			typeof(math), typeof(quaternion), typeof(RigidTransform),
			typeof(bool2), typeof(bool3), typeof(bool4), typeof(half), typeof(half2), typeof(half3), typeof(half4),
			typeof(int2), typeof(int3), typeof(int4), typeof(uint2), typeof(uint3), typeof(uint4),
			typeof(float2), typeof(float3), typeof(float4), typeof(double2), typeof(double3), typeof(double4),
			typeof(bool2x2), typeof(bool2x3), typeof(bool2x4), typeof(bool3x2), typeof(bool3x3), typeof(bool3x4),
			typeof(bool4x2), typeof(bool4x3), typeof(bool4x4), typeof(int2x2), typeof(int2x3), typeof(int2x4),
			typeof(int3x2), typeof(int3x3), typeof(int3x4), typeof(int4x2), typeof(int4x3), typeof(int4x4),
			typeof(uint2x2), typeof(uint2x3), typeof(uint2x4), typeof(uint3x2), typeof(uint3x3), typeof(uint3x4),
			typeof(uint4x2), typeof(uint4x3), typeof(uint4x4),
			typeof(float2x2), typeof(float2x3), typeof(float2x4), typeof(float3x2), typeof(float3x3), typeof(float3x4),
			typeof(float4x2), typeof(float4x3), typeof(float4x4), typeof(double2x2), typeof(double2x3), typeof(double2x4),
			typeof(double3x2), typeof(double3x3), typeof(double3x4), typeof(double4x2), typeof(double4x3), typeof(double4x4)
		};

		private static readonly HashSet<string> Names = new HashSet<string>();
		static CilboxJobMath()
		{
			foreach (Type type in Mathematics) Names.Add(type.FullName);
		}

		internal static bool IsMathematics(string name) => Names.Contains(name);

		internal static bool IsField(string name) => name == "x" || name == "y" || name == "z" || name == "w" ||
			name == "c0" || name == "c1" || name == "c2" || name == "c3" || name == "value" ||
			name == "pos" || name == "rot" || name == "zero" || name == "identity";

		private static bool ScalarOrVector(Type type) =>
			(type.IsPrimitive && type != typeof(IntPtr) && type != typeof(UIntPtr)) ||
			(type.IsValueType && (Engine.Contains(type) || Mathematics.Contains(type)));

		internal static bool Allowed(MemberInfo member)
		{
			Type type = member?.DeclaringType;
			if (!Engine.Contains(type) && !Mathematics.Contains(type)) return false;
			if (member is FieldInfo field)
				return field.IsStatic && field.IsPublic && field.IsInitOnly && field.FieldType == type &&
					(field.Name == "zero" || field.Name == "identity");
			if (!(member is MethodBase method) || !method.IsPublic || method.IsVirtual || method.IsGenericMethod) return false;
			if (method is MethodInfo info && !ScalarOrVector(info.ReturnType)) return false;
			foreach (ParameterInfo parameter in method.GetParameters())
				if (!ScalarOrVector(parameter.ParameterType)) return false;

			string name = method.Name;
			if (method.IsConstructor || (method.IsSpecialName && name.StartsWith("op_", StringComparison.Ordinal))) return true;
			if (Engine.Contains(type)) return EngineCalls.Contains(name);
			if (type == typeof(math)) return MathCalls.Contains(name) || Names.Contains("Unity.Mathematics." + name);
			if (method.IsStatic) return TransformCalls.Contains(name);
			// Swizzles have a fixed component selection. Indexers can perform
			// unchecked pointer arithmetic when collection checks are disabled.
			if (!name.StartsWith("get_", StringComparison.Ordinal) || name.Length < 6 || name.Length > 8) return false;
			for (int i = 4; i < name.Length; i++)
				if ("xyzw".IndexOf(name[i]) < 0) return false;
			return true;
		}

		private static readonly HashSet<string> EngineCalls = new HashSet<string>
		{
			"get_zero", "get_one", "get_up", "get_down", "get_left", "get_right", "get_forward", "get_back",
			"get_magnitude", "get_sqrMagnitude", "get_normalized", "get_identity", "get_eulerAngles", "get_isIdentity",
			"get_inverse", "get_transpose", "get_determinant", "get_rotation", "get_lossyScale",
			"get_red", "get_green", "get_blue", "get_white", "get_black", "get_gray", "get_grey", "get_clear",
			"get_yellow", "get_cyan", "get_magenta", "get_linear", "get_gamma", "get_grayscale", "get_maxColorComponent",
			"Dot", "Cross", "Normalize", "Magnitude", "SqrMagnitude", "Distance", "Scale", "ClampMagnitude",
			"Reflect", "Project", "ProjectOnPlane", "Angle", "SignedAngle", "Lerp", "LerpUnclamped", "InverseLerp",
			"Slerp", "SlerpUnclamped", "RotateTowards", "MoveTowards", "AngleAxis", "Euler", "Inverse", "FromToRotation",
			"TRS", "Translate", "Rotate", "Transpose", "Determinant", "MultiplyPoint", "MultiplyPoint3x4", "MultiplyVector",
			"Abs", "Min", "Max", "Clamp", "Clamp01", "Sqrt", "Pow", "Exp", "Log", "Log10", "Sin", "Cos", "Tan",
			"Asin", "Acos", "Atan", "Atan2", "Ceil", "Floor", "Round", "CeilToInt", "FloorToInt", "RoundToInt", "Sign",
			"Approximately", "SmoothStep", "Repeat", "PingPong", "DeltaAngle", "LerpAngle", "MoveTowardsAngle"
		};

		private static readonly HashSet<string> TransformCalls = new HashSet<string>
		{
			"AxisAngle", "EulerXYZ", "EulerXZY", "EulerYXZ", "EulerYZX", "EulerZXY", "EulerZYX",
			"RotateX", "RotateY", "RotateZ", "LookRotation", "LookRotationSafe", "Scale", "Translate", "TRS"
		};

		private static readonly HashSet<string> MathCalls = new HashSet<string>
		{
			"dot", "cross", "length", "lengthsq", "distance", "distancesq", "normalize", "normalizesafe", "reflect",
			"refract", "project", "projectsafe", "mul", "rotate", "transform", "inverse", "transpose", "determinant",
			"conjugate", "rotation", "angle", "lerp", "unlerp", "remap", "slerp", "nlerp", "smoothstep", "step",
			"min", "max", "cmin", "cmax", "csum", "clamp", "saturate", "abs", "sign", "sqrt", "rsqrt", "pow",
			"exp", "exp2", "log", "log2", "log10", "sin", "cos", "tan", "asin", "acos", "atan", "atan2", "degrees",
			"radians", "round", "trunc", "frac", "floor", "ceil", "rcp", "mad", "fmod", "select", "any", "all",
			"isfinite", "isinf", "isnan", "asfloat", "asint", "asuint"
		};
	}
}
