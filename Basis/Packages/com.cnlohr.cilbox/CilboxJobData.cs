using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Cilbox
{
	// A snapshot preserves array aliases within a call, but never shares an array with its caller.
	internal sealed class JobData
	{
		private readonly Dictionary<Array, Array> copies = new Dictionary<Array, Array>();
		private readonly JobBudget budget;
		internal JobData(JobBudget budget) => this.budget = budget;

		private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

		internal static bool IsData(Type type, int depth = 0)
		{
			if (type == null || depth > 16 || type == typeof(void) || type == typeof(IntPtr) ||
				type == typeof(UIntPtr) || type.IsPointer || type.IsByRef || type.IsByRefLike ||
				type.ContainsGenericParameters || type.Assembly == typeof(Cilbox).Assembly) return false;
			if (type.IsPrimitive || type.IsEnum || type == typeof(decimal)) return true;
			if (type.IsArray) return type.GetArrayRank() == 1 && IsData(type.GetElementType(), depth + 1);
			if (!type.IsValueType || type.IsExplicitLayout) return false;
			foreach (FieldInfo field in type.GetFields(Fields))
				if (!IsData(field.FieldType, depth + 1)) return false;
			return true;
		}

		internal static bool NeedsCopy(Type type)
		{
			if (!type.IsValueType) return true;
			if (type.IsPrimitive || type.IsEnum || type == typeof(decimal)) return false;
			foreach (FieldInfo field in type.GetFields(Fields))
				if (NeedsCopy(field.FieldType)) return true;
			return false;
		}

		// Charge an upper bound for inline fields as well as the container. Nested
		// arrays are charged again when visited. Do not call user constructors.
		internal static long Size(Type type)
		{
			if (!type.IsValueType || type.IsPrimitive || type.IsEnum) return 8;
			long size = 8;
			foreach (FieldInfo field in type.GetFields(Fields)) size = checked(size + Size(field.FieldType));
			return size;
		}

		internal object Copy(object value, int depth = 0)
		{
			if (value == null) return null;
			if (depth > 32) throw new JobRejected();
			if (value is CilboxHeapInstance heap)
			{
				if (!budget.Plan.DataClasses.Contains(heap.cls) || heap.fields.Length != heap.cls.instanceFieldTypes.Length)
					throw new JobRejected();
				budget.Allocate(64L + 24L * heap.fields.Length);
				var copy = new CilboxHeapInstance { cls = heap.cls, className = heap.className, fields = new StackElement[heap.fields.Length] };
				for (int i = 0; i < heap.fields.Length; i++)
				{
					StackElement field = heap.fields[i];
					if (field.type > StackType.Object) throw new JobRejected();
					// Load into a fresh slot: numeric StackElements can retain a stale object reference.
					copy.fields[i].Load(Copy(field.AsObject(), depth + 1));
				}
				return copy;
			}

			Type type = value.GetType();
			if (value is Array array)
			{
				if (copies.TryGetValue(array, out Array existing)) return existing;
				if (!IsData(type) && type != typeof(object[])) throw new JobRejected();
				Type element = type.GetElementType();
				budget.Allocate(64 + checked(array.LongLength * Size(element)));
				Array copy = (Array)array.Clone();
				copies.Add(array, copy);
				if (NeedsCopy(element))
					for (int i = 0; i < copy.Length; i++) copy.SetValue(Copy(array.GetValue(i), depth + 1), i);
				return copy;
			}

			if (!IsData(type)) throw new JobRejected();
			if (type.IsPrimitive || type.IsEnum) return value;
			object result = RuntimeHelpers.GetObjectValue(value);
			foreach (FieldInfo field in type.GetFields(Fields))
				if (NeedsCopy(field.FieldType)) field.SetValue(result, Copy(field.GetValue(value), depth + 1));
			return result;
		}

		// Only flat, self-contained elements can be written by a parallel iteration.
		internal void CopyBack()
		{
			foreach (var pair in copies)
				if (!NeedsCopy(pair.Key.GetType().GetElementType()))
					Array.Copy(pair.Value, pair.Key, pair.Key.Length);
		}
	}
}
