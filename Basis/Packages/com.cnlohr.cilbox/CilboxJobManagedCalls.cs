using System;
using System.Collections;
using System.Reflection;

namespace Cilbox
{
	internal static class JobManagedCalls
	{
		internal static bool Allowed(MethodBase method, Type[] parameters, int opcode, bool loop)
		{
			Type type = method.DeclaringType;
			if (!JobData.IsData(type) || method.IsGenericMethod || method.IsConstructor != (opcode == 0x73) ||
				(method.IsStatic && opcode != 0x28)) return false;
			if (method.IsConstructor)
				return type != typeof(string) && (parameters.Length == 0 ||
					(parameters.Length == 1 && parameters[0] == typeof(int)));

			if (type != typeof(string))
			{
				// List<T> and Dictionary<K,V> only. Never dispatch through a collection
				// interface, call a comparison callback or share a writer between iterations.
				return method.Name == "get_Count" || method.Name == "get_Item" ||
					method.Name == "ContainsKey" || method.Name == "ToArray" ||
					(!loop && (method.Name == "Add" || method.Name == "set_Item"));
			}

			switch (method.Name)
			{
				case "get_Length": case "get_Chars": case "Substring":
				case "IsNullOrEmpty": case "IsNullOrWhiteSpace":
				case "op_Equality": case "op_Inequality":
					return true;
				case "Equals": case "CompareOrdinal": case "Concat":
					foreach (Type parameter in parameters)
						if (parameter != typeof(string)) return false;
					return true;
				default: return false;
			}
		}

		internal static void BeforeCall(JobBudget budget, MethodBase method, object receiver, object[] arguments)
		{
			Type type = method.DeclaringType;
			if (receiver != null && receiver.GetType() != type) throw new JobRejected();
			if (type == typeof(string))
			{
				if (method.Name == "Concat")
				{
					long length = 0;
					foreach (string part in arguments) length += part?.Length ?? 0;
					budget.Allocate(32 + 2 * length);
				}
				else if (method.Name == "Substring" && receiver is string text)
				{
					long length = arguments.Length == 2 ? (int)arguments[1] : text.Length - (long)(int)arguments[0];
					budget.Allocate(32 + 2 * length);
				}
				return;
			}

			if (method.IsConstructor)
				budget.Allocate(JobData.CollectionBytes(type, arguments.Length == 0 ? 0 : (int)arguments[0]));
			else if (method.Name == "ToArray" && receiver is IList list)
				budget.Allocate(64 + checked(list.Count * JobData.Size(type.GetGenericArguments()[0])));
			else if (method.Name == "Add" || (method.Name == "set_Item" && type.GetGenericArguments().Length == 2))
				budget.Allocate(JobData.CollectionBytes(type, 1));
		}
	}
}
