using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Cilbox
{
	// Preserve aliases within the snapshot without calling a script's Equals or GetHashCode.
	internal sealed class JobData
	{
		private sealed class Identity : IEqualityComparer<object>
		{
			public new bool Equals(object x, object y) => ReferenceEquals(x, y);
			public int GetHashCode(object value) => RuntimeHelpers.GetHashCode(value);
		}

		private readonly Dictionary<object, object> copies = new Dictionary<object, object>(new Identity());
		private readonly JobBudget budget;
		internal JobData(JobBudget budget) => this.budget = budget;

		private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

		internal static bool IsData(Type type, int depth = 0)
		{
			if (type == null || depth > 16 || type == typeof(void) || type == typeof(IntPtr) ||
				type == typeof(UIntPtr) || type.IsPointer || type.IsByRef || type.IsByRefLike ||
				type.ContainsGenericParameters || type.Assembly == typeof(Cilbox).Assembly) return false;
			// Color32 is an explicit-layout union of four bytes and an int.
			if (type == typeof(UnityEngine.Color32) || type == typeof(string) ||
				type.IsPrimitive || type.IsEnum || type == typeof(decimal)) return true;
			if (IsCollection(type))
			{
				Type[] args = type.GetGenericArguments();
				// Dictionary lookups run equality and hash code implementations.
				// Never invoke arbitrary struct methods from native collection code.
				if (args.Length == 2 && !(args[0].IsPrimitive || args[0].IsEnum ||
					args[0] == typeof(string) || args[0] == typeof(decimal))) return false;
				if (args.Length == 2 && !IsData(args[0], depth + 1)) return false;
				return IsData(args[args.Length - 1], depth + 1);
			}
			if (type.IsArray) return type.GetArrayRank() == 1 && IsData(type.GetElementType(), depth + 1);
			if (!type.IsValueType || type.IsExplicitLayout) return false;
			foreach (FieldInfo field in type.GetFields(Fields))
				if (!IsData(field.FieldType, depth + 1)) return false;
			return true;
		}

		internal static bool IsCollection(Type type) => type.IsGenericType &&
			(type.GetGenericTypeDefinition() == typeof(List<>) || type.GetGenericTypeDefinition() == typeof(Dictionary<,>));

		// Reserve space for spare capacity, dictionary buckets and entries.
		internal static long CollectionBytes(Type type, int count)
		{
			if (count < 0) throw new JobRejected();
			Type[] args = type.GetGenericArguments();
			long entry = args.Length == 1 ? Size(args[0]) : 24 + Size(args[0]) + Size(args[1]);
			return checked(128 + 3L * count * entry);
		}

		internal static bool CanWriteElement(Type type) => type == typeof(string) || !NeedsCopy(type);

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
			if (!type.IsValueType && copies.TryGetValue(value, out object existing)) return existing;
			if (value is string text)
			{
				budget.Allocate(32L + 2L * text.Length);
				copies.Add(text, text);
				return text;
			}
			if (value is Array array)
			{
				if (!IsData(type) && type != typeof(object[])) throw new JobRejected();
				Type element = type.GetElementType();
				budget.Allocate(64 + checked(array.LongLength * Size(element)));
				Array copy = (Array)array.Clone();
				copies.Add(array, copy);
				if (NeedsCopy(element))
					for (int i = 0; i < copy.Length; i++)
					{
						if ((i & 63) == 0) budget.Check();
						copy.SetValue(Copy(array.GetValue(i), depth + 1), i);
					}
				return copy;
			}

			if (!IsData(type)) throw new JobRejected();
			if (IsCollection(type)) return CopyCollection((ICollection)value, type, depth);
			if (type.IsPrimitive || type.IsEnum) return value;
			object result = RuntimeHelpers.GetObjectValue(value);
			foreach (FieldInfo field in type.GetFields(Fields))
				if (NeedsCopy(field.FieldType)) field.SetValue(result, Copy(field.GetValue(value), depth + 1));
			return result;
		}

		private object CopyCollection(ICollection source, Type type, int depth)
		{
			// Only exact BCL types reach here. Never enumerate arbitrary IEnumerable
			// implementations or transfer a user-provided comparer onto the worker.
			budget.Allocate(CollectionBytes(type, source.Count));
			if (source is IList && !NeedsCopy(type.GetGenericArguments()[0]))
			{
				// The exact List<T> copy constructor bulk-copies self-contained
				// values, avoiding boxing and reflection per vector or sample.
				object flat = Activator.CreateInstance(type, source);
				copies.Add(source, flat);
				return flat;
			}
			object copy = Activator.CreateInstance(type, source.Count);
			copies.Add(source, copy);
			if (source is IList list)
			{
				var target = (IList)copy;
				for (int i = 0; i < list.Count; i++)
				{
					if ((i & 63) == 0) budget.Check();
					target.Add(Copy(list[i], depth + 1));
				}
			}
			else
			{
				// Compare against a fresh dictionary of the same closed type.
				// Reference equality cannot dispatch to a custom comparer.
				PropertyInfo comparer = type.GetProperty("Comparer");
				if (!ReferenceEquals(comparer.GetValue(source), comparer.GetValue(copy))) throw new JobRejected();
				var target = (IDictionary)copy;
				foreach (DictionaryEntry entry in (IDictionary)source)
				{
					if ((target.Count & 63) == 0) budget.Check();
					target.Add(Copy(entry.Key, depth + 1), Copy(entry.Value, depth + 1));
				}
			}
			return copy;
		}

		// Only flat, self-contained elements can be written by a parallel iteration.
		internal void CopyBack()
		{
			foreach (var pair in copies)
				if (pair.Key is Array array && CanWriteElement(array.GetType().GetElementType()))
					Array.Copy((Array)pair.Value, array, array.Length);
		}
	}
}
