using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Cilbox;
using NUnit.Framework;
using UnityEngine;
using Unity.Mathematics;

namespace Basis.Tests.Sync
{
    public sealed class BasisCilboxJobTests
    {
        // Compile this fixture with the real exporter. Never run these methods as CLR delegates.
        [Cilboxable]
        private sealed class Script
        {
            private int calls;
            private int remaining;
            private float[] scaled;

            private static float[] Scale(float[] input, float gain)
            {
                var output = new float[input.Length];
                Parallel.For(0, input.Length, i => output[i] = input[i] * gain);
                return output;
            }

            public CilboxJob<float[]> Begin(float[] samples)
            {
                var job = CilboxJobs.Schedule(Scale, samples, 0.5f);
                job.Completed += OnScaled;
                return job;
            }

            private void OnScaled(CilboxJob<float[]> job)
            {
                calls++;
                remaining = CilboxJobs.JobCount + CilboxJobs.ProxyJobCount;
                if (job.Status == JobStatus.Succeeded) scaled = job.Result;
            }

            public float[] Scaled() => scaled;
            public int Calls() => calls;
            public int Remaining() => remaining;
            public float[] Direct(float[] samples) => Scale(samples, 3f);
            public CilboxJob<int> Capture(int[] values) => CilboxJobs.Schedule(() => values[0] + 1);
            public CilboxJob<int> Try(int value)
            {
                if (CilboxJobs.TrySchedule(Increment, value, out var job))
                    job.Completed += j => calls += j.Result;
                else
                    job.Completed += Count;
                return job;
            }

            private static int Increment(int value) => value + 1;
            private void Count(CilboxJob<int> job) => calls++;
            public void Late(CilboxJob<int> job) => job.Completed += Count;
            public void Remove(CilboxJob<int> job) => job.Completed -= Count;
            public CilboxJob<int> Divide(int divisor) => CilboxJobs.Schedule(n => 100 / n, divisor);
            public CilboxJob<int> UnityAccess() => CilboxJobs.Schedule(ReadClock);
            private static int ReadClock() => Indirect();
            private static int Indirect() => Time.frameCount;
            public CilboxJob<int> LoopAccess() => CilboxJobs.Schedule(UnsafeLoop, new int[3]);
            private static int UnsafeLoop(int[] values)
            {
                Parallel.For(0, values.Length, i => values[i] = Indirect());
                return values[0];
            }

            public CilboxJob<int> BadIndex() => CilboxJobs.Schedule(SharedWrite, new int[3]);
            private static int SharedWrite(int[] values)
            {
                Parallel.For(0, values.Length, i => values[0] = i);
                return values[0];
            }

            public CilboxJob<int[]> Reverse(int[] values) => CilboxJobs.Schedule(ReverseInto, values, new int[values.Length]);
            public CilboxJob<int[]> Aliased(int[] values) => CilboxJobs.Schedule(ReverseInto, values, values);
            private static int[] ReverseInto(int[] input, int[] output)
            {
                Parallel.For(0, output.Length, i => output[i] = input[input.Length - i - 1]);
                return output;
            }

            public CilboxJob<int> Nested() => CilboxJobs.Schedule(NestedFor, new int[2]);
            private static int NestedFor(int[] values)
            {
                Parallel.For(0, values.Length, i => Parallel.For(0, values.Length, j => values[j] = i));
                return values[0];
            }

            private struct SceneData { public GameObject Target; }
            public CilboxJob<int> ObjectField() => CilboxJobs.Schedule(Ignore, new SceneData { Target = null });
            private static int Ignore(SceneData data) => 42;
            public CilboxJob<int> CapturedProxy() => CilboxJobs.Schedule(() => calls);
            public CilboxJob<int> Oversized() => CilboxJobs.Schedule(Allocate, 100000000);
            private static int Allocate(int count) => new int[count].Length;
            public CilboxJob<int> Sum(int n) => CilboxJobs.Schedule(SumTo, n);
            private static int SumTo(int n)
            {
                int result = 0;
                for (int i = 1; i <= n; i++) result += i;
                return result;
            }

            public CilboxJob<int> Endless() => CilboxJobs.Schedule(Spin);
            private static int Spin() { while (true) { } }
            public CilboxJob<int> NullableValue(int? value) => CilboxJobs.Schedule(Unwrap, value);
            private static int Unwrap(int? value) => value.GetValueOrDefault(10);

            public CilboxJob<Vector3[]> TransformPoints(Vector3[] points, Quaternion rotation) =>
                CilboxJobs.Schedule(Transform, points, rotation);

            private static Vector3[] Transform(Vector3[] points, Quaternion rotation)
            {
                var matrix = Matrix4x4.TRS(Vector3.one, rotation, Vector3.one);
                var result = new Vector3[points.Length];
                Parallel.For(0, points.Length, i =>
                    result[i] = matrix.MultiplyPoint3x4(points[i].normalized * Mathf.Abs(points[i].x)));
                return result;
            }

            public CilboxJob<Vector3> LocalVector(float x) => CilboxJobs.Schedule(Build, x);
            private static Vector3 Build(float x)
            {
                var value = new Vector3(x, 2f, 3f);
                return value * value.sqrMagnitude + Vector3.one;
            }

            public CilboxJob<Color32> Tint(Color32 color) =>
                CilboxJobs.Schedule(c => (Color32)Color.Lerp(c, Color.black, 0.5f), color);

            public CilboxJob<float3> Rotate(float3 point) => CilboxJobs.Schedule(RotatePoint, point);
            private static float3 RotatePoint(float3 point) =>
                math.mul(quaternion.identity, math.normalize(point) + new float3(2, 3, 4)).zyx;

            public CilboxJob<Vector3[]> ListPoints(List<Vector3> points) => CilboxJobs.Schedule(Move, points);
            private static Vector3[] Move(List<Vector3> points)
            {
                var matrix = Matrix4x4.Translate(Vector3.one);
                var output = points.ToArray();
                Parallel.For(0, output.Length, i => output[i] = matrix.MultiplyPoint3x4(points[i]));
                return output;
            }

            public CilboxJob<string[]> Labels(List<string> names) => CilboxJobs.Schedule(Format, names);
            private static string[] Format(List<string> names)
            {
                var output = new string[names.Count];
                Parallel.For(0, output.Length, i => output[i] = string.IsNullOrEmpty(names[i]) ?
                    string.Empty : "id-" + names[i].Substring(1));
                return output;
            }

            public CilboxJob<Dictionary<string, List<int>>> Groups(Dictionary<string, List<int>> source) =>
                CilboxJobs.Schedule(UpdateGroups, source);
            private static Dictionary<string, List<int>> UpdateGroups(Dictionary<string, List<int>> source)
            {
                if (source.ContainsKey("a")) source["a"].Add(7);
                var result = new Dictionary<string, List<int>>();
                result.Add("first", source["a"]);
                result["second"] = source["b"];
                return result;
            }

            public CilboxJob<int> CollectionObject(List<GameObject> objects) => CilboxJobs.Schedule(x => x.Count, objects);
            public CilboxJob<int> SharedList(List<int> values) => CilboxJobs.Schedule(Mutate, values);
            private static int Mutate(List<int> values)
            {
                Parallel.For(0, values.Count, i => values[i] = i);
                return values.Count;
            }
            public CilboxJob<int> TextScore(string text) => CilboxJobs.Schedule(Score, text);
            private static int Score(string text) => text == "xy" ? text.Length + text[1] : 0;
            public CilboxJob<int> HugeList(int capacity) => CilboxJobs.Schedule(n => new List<int>(n).Count, capacity);
            public CilboxJob<int> HugeString(string text) => CilboxJobs.Schedule(Grow, text);
            private static int Grow(string text)
            {
                for (int i = 0; i < 20; i++) text = text + text;
                return text.Length;
            }

            public enum Direction { Left, Right }
            public CilboxJob<int> EnumValue() => CilboxJobs.Schedule(ToNumber, Direction.Right);
            private static int ToNumber(Direction value) => (int)value;
            public CilboxJob<int> Producer() => CilboxJobs.Schedule(Increment, 41);
            private struct Pair { public int A; public int B; }
            public CilboxJob<int> Data(int a, int b) => CilboxJobs.Schedule(Add, new Pair { A = a, B = b });
            private static int Add(Pair pair) => pair.A + pair.B;
        }

        private GameObject host;
        private CilboxBasisCommon box;
        private CilboxProxy proxy;
        private string assembly;
        private readonly MethodInfo Tick = typeof(Cilbox.Cilbox).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic);

        [OneTimeSetUp]
        public void Compile()
        {
            assembly = CilboxScenePostprocessor.CompileScripts(new[] { typeof(Script) }, out _).SerializeString();
        }

        [SetUp]
        public void SetUp()
        {
            host = new GameObject("Cilbox job test");
            box = host.AddComponent<CilboxSceneBasis>();
            box.assemblyData = assembly;
            box.BoxInitialize();
            proxy = NewProxy();
        }

        private CilboxProxy NewProxy()
        {
            var script = host.AddComponent<CilboxProxy>();
            script.box = box;
            script.cls = box.GetClass(typeof(Script).FullName);
            script.fields = new StackElement[script.cls.instanceFieldNames.Length];
            for (int i = 0; i < script.fields.Length; i++)
                script.fields[i].type = StackElement.StackTypeFromType(script.cls.instanceFieldTypes[i]);
            return script;
        }

        [TearDown]
        public void TearDown()
        {
            box.ForceReinit();
            UnityEngine.Object.DestroyImmediate(host);
        }

        private object Call(string name, params object[] args) => proxy.cls.InterpretMethod(proxy, name, args);
        private void Pump() => Tick.Invoke(box, null);

        private void Complete<T>(CilboxJob<T> job)
        {
            Assert.IsTrue(SpinWait.SpinUntil(() => { Pump(); return job.IsCompleted; }, 3000), "Timed out waiting for job");
        }

        [Test]
        public void ScaleSnapshotsInputsAndPublishesBeforeCallback()
        {
            var input = new[] { 2f, 8f, 18f };
            var job = (CilboxJob<float[]>)Call("Begin", input);
            input[0] = 99;
            Assert.AreEqual(0, Call("Calls"));
            Complete(job);
            Assert.AreEqual(JobStatus.Succeeded, job.Status, job.Reason.ToString());
            CollectionAssert.AreEqual(new[] { 1f, 4f, 9f }, job.Result);
            Assert.AreSame(job.Result, Call("Scaled"));
            Assert.AreEqual(1, Call("Calls"));
            Assert.AreEqual(0, Call("Remaining"));
            CollectionAssert.AreEqual(new[] { 297f, 24f, 54f }, (float[])Call("Direct", input));
        }

        [Test]
        public void CapturesStructsAndNullablesAreTransported()
        {
            var input = new[] { 4 };
            var capture = (CilboxJob<int>)Call("Capture", input);
            input[0] = 33;
            Complete(capture);
            Assert.AreEqual(5, capture.Result);
            var pair = (CilboxJob<int>)Call("Data", 12, 30);
            Complete(pair);
            Assert.AreEqual(42, pair.Result);
            var nullable = (CilboxJob<int>)Call("NullableValue", new object[] { null });
            Complete(nullable);
            Assert.AreEqual(10, nullable.Result);
            var some = (CilboxJob<int>)Call("NullableValue", 25);
            Complete(some);
            Assert.AreEqual(25, some.Result);
            var direction = (CilboxJob<int>)Call("EnumValue");
            Complete(direction);
            Assert.AreEqual(1, direction.Result);
        }

        [Test]
        public void EngineValuesAndStructArrayReadsWorkInParallel()
        {
            var points = new[] { new Vector3(2, 0, 0), new Vector3(-3, 0, 0) };
            var job = (CilboxJob<Vector3[]>)Call("TransformPoints", points, Quaternion.identity);
            Complete(job);
            Assert.AreEqual(JobStatus.Succeeded, job.Status, job.Reason.ToString());
            CollectionAssert.AreEqual(new[] { new Vector3(3, 1, 1), new Vector3(-2, 1, 1) }, job.Result);
            var color = (CilboxJob<Color32>)Call("Tint", new Color32(200, 100, 50, 255));
            Complete(color);
            Assert.AreEqual(JobStatus.Succeeded, color.Status, color.Reason.ToString());
            Assert.AreEqual(new Color32(100, 50, 25, 255), color.Result);
        }

        [Test]
        public void ConstructorCanInitializeLocalVector()
        {
            var job = (CilboxJob<Vector3>)Call("LocalVector", 4f);
            Complete(job);
            Assert.AreEqual(JobStatus.Succeeded, job.Status, job.Reason.ToString());
            Assert.AreEqual(new Vector3(117, 59, 88), job.Result);
        }

        [Test]
        public void MathematicsAllowsPureOperationsAndBlocksUncheckedAccess()
        {
            var job = (CilboxJob<float3>)Call("Rotate", new float3(2, 0, 0));
            Complete(job);
            Assert.AreEqual(JobStatus.Succeeded, job.Status, job.Reason.ToString());
            Assert.AreEqual(new float3(4, 3, 3), job.Result);
            Assert.IsFalse(box.CheckMethodAllowed(out _, typeof(float3), "get_Item",
                new[] { SerializedTypeDescriptorBuilder.FromNativeType(typeof(int)) }, Array.Empty<SerializedTypeDescriptor>(), null));
            foreach (var method in typeof(Vector3).GetMethods())
                if (method.Name == "SmoothDamp") Assert.IsFalse(box.CheckJobMathMember(method));
        }

        [Test]
        public void ReadonlyMathConstantsCannotBeWrittenThroughNativeHandles()
        {
            int index = Array.FindIndex(box.metadatas, t => t?.nativeField?.DeclaringType == typeof(quaternion)
                && t.nativeField.Name == nameof(quaternion.identity));
            Assert.GreaterOrEqual(index, 0);
            var handle = StackElement.CreateNativeHandleReference(null, (uint)index);
            Assert.Throws<FieldAccessException>(() => handle.DereferenceLoadNativeHandle(box, quaternion.identity));
        }

        [Test]
        public void ListOfVectorsIsCopiedBeforeParallelReads()
        {
            var input = new List<Vector3> { Vector3.left, Vector3.right };
            var job = (CilboxJob<Vector3[]>)Call("ListPoints", input);
            input.Clear();
            Complete(job);
            Assert.AreEqual(JobStatus.Succeeded, job.Status, job.Reason.ToString());
            CollectionAssert.AreEqual(new[] { new Vector3(0, 1, 1), new Vector3(2, 1, 1) }, job.Result);
        }

        [Test]
        public void ParallelLabelsReadASnapshotAndWriteImmutableStrings()
        {
            var input = new List<string> { "A12", null, "B34" };
            var job = (CilboxJob<string[]>)Call("Labels", input);
            input.Clear();
            Complete(job);
            Assert.AreEqual(JobStatus.Succeeded, job.Status, job.Reason.ToString());
            CollectionAssert.AreEqual(new[] { "id-12", "", "id-34" }, job.Result);
        }

        [Test]
        public void StringEqualityAndIndexingAreOrdinal()
        {
            var job = (CilboxJob<int>)Call("TextScore", new string(new[] { 'x', 'y' }));
            Complete(job);
            Assert.AreEqual(JobStatus.Succeeded, job.Status, job.Reason.ToString());
            Assert.AreEqual(123, job.Result);
        }

        [Test]
        public void NestedCollectionsPreserveAliasesWithoutSharingWithCaller()
        {
            var list = new List<int> { 1 };
            var groups = new Dictionary<string, List<int>> { ["a"] = list, ["b"] = list };
            var job = (CilboxJob<Dictionary<string, List<int>>>)Call("Groups", groups);
            list[0] = 3;
            Complete(job);
            Assert.AreEqual(JobStatus.Succeeded, job.Status, job.Reason.ToString());
            CollectionAssert.AreEqual(new[] { 1, 7 }, job.Result["first"]);
            Assert.AreSame(job.Result["first"], job.Result["second"]);
            CollectionAssert.AreEqual(new[] { 3 }, list);
        }

        private sealed class CustomList : List<string> { }

        [Test]
        public void RejectsCustomContainersComparersObjectsAndParallelMutations()
        {
            var custom = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
            Assert.AreEqual(JobFailure.UnsafeCode, ((CilboxJob<Dictionary<string, List<int>>>)Call("Groups", custom)).Reason);
            Assert.AreEqual(JobFailure.UnsafeCode, ((CilboxJob<string[]>)Call("Labels", new CustomList())).Reason);
            Assert.AreEqual(JobFailure.UnsafeCode, ((CilboxJob<int>)Call("CollectionObject", new List<GameObject>())).Reason);
            Assert.AreEqual(JobFailure.UnsafeCode, ((CilboxJob<int>)Call("SharedList", new List<int> { 1 })).Reason);
        }

        [Test]
        public void ChargesManagedAllocationsBeforeCallingTheRuntime()
        {
            var list = (CilboxJob<int>)Call("HugeList", int.MaxValue);
            Complete(list);
            Assert.AreEqual(JobFailure.BudgetExceeded, list.Reason);
            var text = (CilboxJob<int>)Call("HugeString", new string('a', 128));
            Complete(text);
            Assert.AreEqual(JobFailure.BudgetExceeded, text.Reason);
        }

        [Test]
        public void TryScheduleRejectsAtBothLimitsAndReleasesBeforeCallbacks()
        {
            typeof(Cilbox.Cilbox).GetField("maxJobs", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(box, 3);
            var first = (CilboxJob<int>)Call("Try", 1);
            var second = (CilboxJob<int>)Call("Try", 2);
            var denied = (CilboxJob<int>)Call("Try", 3);
            Assert.AreEqual(JobStatus.Rejected, denied.Status);
            Assert.AreEqual(JobFailure.MaxJobsReached, denied.Reason);
            Assert.AreEqual(LimitScope.Proxy, denied.LimitScope);
            var original = proxy;
            proxy = NewProxy();
            var third = (CilboxJob<int>)Call("Try", 4);
            Assert.AreEqual(LimitScope.Box, ((CilboxJob<int>)Call("Try", 5)).LimitScope);
            Complete(first);
            Complete(second);
            Complete(third);
            Assert.AreEqual(6, Call("Calls"));
            proxy = original;
            Assert.AreEqual(6, Call("Calls"));
            Call("Late", first);
            Call("Remove", first);
            Pump();
            Assert.AreEqual(6, Call("Calls"));
            Call("Late", first);
            Pump();
            Assert.AreEqual(7, Call("Calls"));
        }

        [Test]
        public void ReadOnlyInputsAllowRandomAccessButAliasedOutputsAreProtected()
        {
            var input = new[] { 1, 2, 3, 4 };
            var reverse = (CilboxJob<int[]>)Call("Reverse", input);
            Complete(reverse);
            CollectionAssert.AreEqual(new[] { 4, 3, 2, 1 }, reverse.Result);
            var aliased = (CilboxJob<int[]>)Call("Aliased", input);
            Complete(aliased);
            Assert.AreEqual(JobFailure.UnsafeCode, aliased.Reason);
            CollectionAssert.AreEqual(new[] { 1, 2, 3, 4 }, input);
        }

        [Test]
        public void BackwardBranchesRunAndExcessAllocationFailsWithinTheJob()
        {
            var sum = (CilboxJob<int>)Call("Sum", 10);
            Complete(sum);
            Assert.AreEqual(55, sum.Result);
            var oversized = (CilboxJob<int>)Call("Oversized");
            Complete(oversized);
            Assert.AreEqual(JobFailure.BudgetExceeded, oversized.Reason);
            Assert.IsFalse(box.disabled);
        }

        [Test]
        public void BranchIntoOperandAndMissingReturnMetadataAreRejected()
        {
            var compiled = SerializedAssembly.DeserializeString(assembly);
            var script = Array.Find(compiled.classes, c => c.className == typeof(Script).FullName);
            Array.Find(script.methods, m => m.methodName == "SumTo").body =
                new byte[] { 0x2b, 0x01, 0x20, 0x16, 0x2a, 0x00, 0x00, 0x2a };
            Array.Find(script.methods, m => m.methodName == "Increment").returnType = null;
            box.ForceReinit();
            box.assemblyData = compiled.SerializeString();
            box.BoxInitialize();
            proxy = NewProxy();
            Assert.AreEqual(JobFailure.UnsafeCode, ((CilboxJob<int>)Call("Sum", 1)).Reason);
            Assert.AreEqual(JobFailure.UnsafeCode, ((CilboxJob<int>)Call("Try", 1)).Reason);
        }

        [TestCase("UnityAccess")]
        [TestCase("LoopAccess")]
        [TestCase("ObjectField")]
        [TestCase("CapturedProxy")]
        [TestCase("Nested")]
        public void RejectsUnsafeGraphsBeforeDispatch(string method)
        {
            var job = (CilboxJob<int>)Call(method);
            Assert.AreEqual(JobStatus.Rejected, job.Status);
            Assert.AreEqual(JobFailure.UnsafeCode, job.Reason);
            Assert.IsFalse(box.disabled);
        }

        [Test]
        public void CancellationFailureAndLoopViolationsStayInTheJob()
        {
            var spin = (CilboxJob<int>)Call("Endless");
            Call("Late", spin);
            spin.Cancel();
            Complete(spin);
            Assert.AreEqual(JobStatus.Cancelled, spin.Status);
            var failure = (CilboxJob<int>)Call("Divide", 0);
            Call("Late", failure);
            Complete(failure);
            Assert.AreEqual(JobStatus.Failed, failure.Status);
            Assert.AreEqual(2, Call("Calls"));
            var illegal = (CilboxJob<int>)Call("BadIndex");
            Complete(illegal);
            Assert.AreEqual(JobFailure.UnsafeCode, illegal.Reason);
            Assert.IsFalse(proxy.disabled);
            Assert.IsFalse(box.disabled);
        }

        [Test]
        public void WorkerTimeoutAndBoxTeardownDoNotDisableTheScript()
        {
            box.timeoutLengthUs = 100000;
            var spin = (CilboxJob<int>)Call("Endless");
            Complete(spin);
            Assert.AreEqual(JobFailure.BudgetExceeded, spin.Reason);
            Assert.IsFalse(box.disabled);
            var next = (CilboxJob<int>)Call("Producer");
            box.ForceReinit();
            Assert.AreEqual(JobStatus.Cancelled, next.Status);
        }

        [Test]
        public void DisabledProxyLosesCallbacks()
        {
            var job = (CilboxJob<int>)Call("Try", 7);
            proxy.DisableProxy();
            Complete(job);
            Assert.AreEqual(JobStatus.Cancelled, job.Status);
            Assert.AreEqual(0, proxy.fields[Array.IndexOf(proxy.cls.instanceFieldNames, "calls")].i);
        }

        [TestCase(typeof(CilboxAvatarBasis))]
        [TestCase(typeof(CilboxSceneBasis))]
        public void OnlyControlledParallelOverloadIsExposed(Type boxType)
        {
            var policy = (CilboxBasisCommon)host.AddComponent(boxType);
            policy.classes = box.classes;
            Assert.IsTrue(policy.CheckTypeAllowed(typeof(CilboxJobs)));
            Assert.IsFalse(policy.CheckTypeAllowed(typeof(Task)));
            Assert.IsFalse(policy.CheckTypeAllowed(typeof(Thread)));
            Type[] types = { typeof(int), typeof(int), typeof(Action<int>) };
            var parameters = Array.ConvertAll(types, SerializedTypeDescriptorBuilder.FromNativeType);
            var generics = Array.Empty<SerializedTypeDescriptor>();
            Assert.IsTrue(policy.CheckMethodAllowed(out var method, typeof(Parallel), "For", parameters, generics, null));
            Assert.AreEqual(CilboxUsage.ParallelForMethod, method);
            parameters[0] = SerializedTypeDescriptorBuilder.FromNativeType(typeof(long));
            Assert.IsFalse(policy.CheckMethodAllowed(out _, typeof(Parallel), "For", parameters, generics, null));
            Assert.IsFalse(policy.CheckMethodAllowed(out _, typeof(Parallel), "Invoke", null, null, null));
        }
    }
}
