using System;
using System.Collections.Generic;
using System.Reflection;
using Op = Cilbox.CilboxUtil.OpCodes;

namespace Cilbox
{
	internal sealed class JobRejected : Exception { }

	// Walk *resolved* metadata after the box's ordinary permission checks and redirects.
	// No permission grant can extend this worker subset. Scan dead code too, and validate
	// instruction boundaries so a branch cannot reinterpret an operand as a call.
	internal sealed class JobPlan
	{
		internal readonly CilMetadataTokenInfo[] Metadata;
		internal readonly CilboxClass[] Classes;
		internal readonly Dictionary<string, int> ClassIds;
		internal readonly Dictionary<CilboxMethod, CilboxMethod> Verified = new Dictionary<CilboxMethod, CilboxMethod>();
		internal readonly HashSet<CilboxClass> DataClasses = new HashSet<CilboxClass>();
		internal readonly HashSet<CilboxMethod> Bodies = new HashSet<CilboxMethod>();
		private readonly HashSet<CilboxMethod> methods = new HashSet<CilboxMethod>();
		private readonly HashSet<CilboxMethod> visiting = new HashSet<CilboxMethod>();
		internal readonly Cilbox Box;
		private int bytes;
		internal int StackSize { get; private set; }

		internal JobPlan(Cilbox box)
		{
			Box = box;
			Metadata = box.metadatas;
			Classes = box.classesList;
			ClassIds = box.classes;
		}

		internal static CilboxPlatform.DelegateRepackage Target(Delegate callback, Cilbox box)
		{
			if (callback == null || callback.GetInvocationList().Length != 1 ||
				!(callback.Target is CilboxPlatform.DelegateRepackage target) ||
				!ReferenceEquals(target.meth?.parentClass?.box, box) ||
				target.meth.isStatic != (target.Receiver == null) ||
				(target.closure != null && target.closure.cls != target.meth.parentClass))
				throw new JobRejected();
			return target;
		}

		internal void Verify(CilboxMethod method, Type[] signature, bool loop)
		{
			if (method.isConstructor || method.isVoid != loop || method.typeParameters.Length != signature.Length - 1)
				throw new JobRejected();
			for (int i = 0; i < method.typeParameters.Length; i++)
				if (DataType(method.signature.parameters[i].type) != signature[i]) throw new JobRejected();
			if (!loop && DataType(method.signature.returnType) != signature[signature.Length - 1]) throw new JobRejected();
			Visit(method, loop);
		}

		private Type DataType(SerializedTypeDescriptor descriptor, bool allowClosure = false, int depth = 0)
		{
			if (descriptor == null || depth > 16) throw new JobRejected();
			string name = descriptor.typeName;
			bool array = name.EndsWith("[]", StringComparison.Ordinal);
			CilboxClass cls = Box.GetClass(array ? name.Substring(0, name.Length - 2) : name);
			if (cls != null)
			{
				CheckClass(cls, allowClosure && !array, depth);
				return array ? typeof(object[]) : typeof(object);
			}
			Type type = Box.usage.GetNativeTypeFromDescriptor(descriptor);
			if (!JobData.IsData(type)) throw new JobRejected();
			return type;
		}

		private void CheckClass(CilboxClass cls, bool allowClosure, int depth = 0)
		{
			if (cls.definition == null || (!cls.definition.isValueType &&
				(!allowClosure || !cls.className.Contains("+<>c")))) throw new JobRejected();
			if (!DataClasses.Add(cls)) return;
			foreach (var field in cls.definition.instanceFields) DataType(field.type, true, depth + 1);
		}

		private void Visit(CilboxMethod method, bool loop)
		{
			var verified = loop ? Bodies : methods;
			if (verified.Contains(method)) return;
			if (visiting.Count >= 32 || !visiting.Add(method) || method.hasExceptionClauses ||
				method.byteCode.Length == 0 || (bytes += method.byteCode.Length) > 65536 ||
				method.MaxStackSize < 0 || method.MaxStackSize > Cilbox.defaultStackSize ||
				method.signature == null) throw new JobRejected();

			if (!method.isStatic) CheckClass(method.parentClass, true);
			if (!method.isVoid) DataType(method.signature.returnType);
			foreach (var parameter in method.signature.parameters) DataType(parameter.type);
			foreach (var local in method.signature.locals) DataType(local.type, true);

			if (!Verified.TryGetValue(method, out var snapshot))
			{
				Verified.Add(method, snapshot = method.WorkerCopy());
				// Recursion is rejected, so at most one frame per method can be live.
				// Small loops should not rent and clear a full 1024-slot stack per index.
				StackSize = Math.Min(Cilbox.defaultStackSize, StackSize + method.MaxStackSize +
					method.methodLocals.Length + method.typeParameters.Length + 1);
			}
			byte[] code = snapshot.byteCode;
			var starts = new bool[code.Length];
			var branches = new List<int>();
			int pc = 0;
			while (pc < code.Length)
			{
				int start = pc;
				starts[start] = true;
				Op.OpCode op = Op.ReadOpCode(code, ref pc);
				int id = (ushort)op.Value;
				if (op.Size != pc - start || (id == 0 && code[start] != 0)) throw new JobRejected();
				int operand = pc;
				pc += Op.OperandLength[(int)op.OperandType];
				if (pc > code.Length) throw new JobRejected();
				if (id >= 0x2b && id <= 0x44)
				{
					branches.Add(checked(pc + (id < 0x38 ? unchecked((sbyte)code[operand]) : BitConverter.ToInt32(code, operand))));
					continue;
				}
				if (id == 0x45)
				{
					int count = BitConverter.ToInt32(code, operand);
					if (count < 0 || count > (code.Length - pc) / 4) throw new JobRejected();
					int end = pc + count * 4;
					for (; pc < end; pc += 4) branches.Add(checked(end + BitConverter.ToInt32(code, pc)));
					continue;
				}

				if (id >= 2 && id <= 0x13)
				{
					bool arg = id <= 5 || (id >= 0x0e && id <= 0x10);
					int index = id >= 0x0e ? code[operand] : arg ? id - 2 : (id - 6) % 4;
					int limit = arg ? method.typeParameters.Length + (method.isStatic ? 0 : 1) : method.typeLocals.Length;
					if (index >= limit) throw new JobRejected();

					// Struct reads and nullable accessors only need a value. Never let a
					// pointer to a pooled frame escape into a capture or another frame.
					// Only initobj consumes a writable address, immediately and locally.
					if ((id == 0x0f || id == 0x12) && !(pc + 1 < code.Length && code[pc] == 0xfe && code[pc + 1] == 0x15))
						code[start] = (byte)(id - 1);
					continue;
				}

				// Stack, constants, numerical operations, comparisons and array operations.
				if (id == 0 || (id >= 0x14 && id <= 0x23) || id == 0x25 || id == 0x26 || id == 0x2a ||
					(id >= 0x58 && id <= 0x6e) || id == 0x76 || id == 0x8e ||
					(id >= 0x90 && id <= 0xa2) || (id >= 0xd1 && id <= 0xd3) ||
					(id >= 0xfe01 && id <= 0xfe05)) continue;

				if (pc - operand != 4) throw new JobRejected();
				var token = Metadata[BitConverter.ToInt32(code, operand)];
				switch (id)
				{
					case 0x28: case 0x73: case 0xfe06: // call, newobj, ldftn
						CheckCall(token, id, loop);
						break;
					case 0x7b: case 0x7d: // ldfld, stfld
						if (token.type != MetaTokenType.mtField || !token.isValid || token.fieldIsStatic ||
							(loop && id == 0x7d)) throw new JobRejected();
						if (token.nativeField != null)
						{
							if (!JobData.IsData(token.nativeField.DeclaringType) || token.nativeField.IsStatic) throw new JobRejected();
						}
						else CheckClass(Classes[token.interpretiveFieldClass], true);
						break;
					case 0x8d: case 0xa3: case 0xa4: case 0xfe15: // newarr, ldelem, stelem, initobj
						if (token.type != MetaTokenType.mtType) throw new JobRejected();
						if (token.nativeTypeIsCilboxProxy) CheckClass(Box.GetClass(token.Name), false);
						else if (!JobData.IsData(token.nativeType)) throw new JobRejected();
						break;
					default: throw new JobRejected();
				}
			}
			foreach (int target in branches)
				if ((uint)target >= starts.Length || !starts[target]) throw new JobRejected();
			visiting.Remove(method);
			verified.Add(method);
		}

		private void CheckCall(CilMetadataTokenInfo token, int id, bool loop)
		{
			if (token.type != MetaTokenType.mtMethod || !token.isValid || token.shim != null) throw new JobRejected();
			if (!token.isNative)
			{
				CilboxMethod next = Classes[token.interpretiveMethodClass].methods[token.interpretiveMethod];
				if (id == 0xfe06)
				{
					if (loop || !next.isVoid || next.isConstructor || next.typeParameters.Length != 1 ||
						next.typeParameters[0] != typeof(int)) throw new JobRejected();
					Visit(next, true);
				}
				else Visit(next, loop);
				return;
			}

			MethodBase native = token.nativeMethod;
			if (id == 0xfe06) throw new JobRejected();
			if (native == CilboxUsage.ParallelForMethod && !loop && id == 0x28) return;
			Type type = native.DeclaringType;
			if (type == typeof(CilboxPlatform) && native.Name == nameof(CilboxPlatform.ProxyForGeneratingActions) &&
				id == 0x73 && !loop && native.GetGenericArguments()[0] == typeof(Action<int>)) return;
			if (type == typeof(object) && native.IsConstructor && id == 0x28) return;
			if (Nullable.GetUnderlyingType(type) != null && JobData.IsData(type) &&
				(native.IsConstructor || native.Name == "get_HasValue" || native.Name == "get_Value" ||
				native.Name == "GetValueOrDefault")) return;
			if ((type == typeof(Math) || type == typeof(MathF) || type == typeof(decimal)) &&
				native.IsStatic && native is MethodInfo info && !info.ReturnType.IsArray && JobData.IsData(info.ReturnType))
			{
				foreach (var parameter in token.nativeParameterTypes)
					if (!JobData.IsData(parameter) || parameter.IsArray) throw new JobRejected();
				return;
			}
			throw new JobRejected();
		}
	}
}
