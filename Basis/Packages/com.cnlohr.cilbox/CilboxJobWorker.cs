using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Cilbox
{
	// One budget for the whole graph, including all Parallel.For partitions.
	internal sealed class JobBudget
	{
		internal readonly JobPlan Plan;
		private long remainingBytes = 16L << 20;
		private long remainingInstructions = 16000000;
		private readonly long ticks;
		private long deadline;
		internal volatile bool Cancelled;

		internal JobBudget(Cilbox box)
		{
			Plan = new JobPlan(box);
			ticks = Math.Max(1, Math.Min(1000000, box.timeoutLengthUs)) * Stopwatch.Frequency / 1000000;
		}

		internal void Start(long stop = long.MaxValue)
		{
			deadline = Math.Min(stop, Stopwatch.GetTimestamp() + ticks);
			Check();
		}

		internal void Allocate(long bytes)
		{
			if (bytes < 0 || Interlocked.Add(ref remainingBytes, -bytes) < 0) throw new TimeoutException();
		}

		internal void Check()
		{
			if (Cancelled) throw new OperationCanceledException();
			if (Stopwatch.GetTimestamp() > deadline || Interlocked.Add(ref remainingInstructions, -64) < 0)
				throw new TimeoutException();
		}
	}

#if UNITY_6000_7_OR_NEWER
	[Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
	internal sealed class JobWorker
	{
		[ThreadStatic] private static JobWorker current;
		// Only take immediately available helper slots. The calling worker can always
		// complete the loop itself, even when other boxes have saturated the pool.
		private static readonly SemaphoreSlim helpers = new SemaphoreSlim(Math.Min(3, Math.Max(0, Environment.ProcessorCount - 1)));
		internal readonly JobBudget Budget;
		internal long Instructions;
		private readonly ConcurrentDictionary<Array, bool> writes;
		private int? iteration;

		internal JobWorker(JobBudget budget, ConcurrentDictionary<Array, bool> writes = null)
		{
			Budget = budget;
			this.writes = writes;
		}

		internal object Execute(CilboxMethod method, object receiver, object[] arguments)
		{
			JobWorker previous = current;
			current = this;
			try
			{
				Budget.Check();
				return Budget.Plan.Verified[method].InterpretWorker(this, receiver, arguments);
			}
			finally { current = previous; }
		}

		internal void Access(Array array, int index, bool write)
		{
			if (array is StackElement[]) throw new JobRejected();
			if (!iteration.HasValue || (!write && index == iteration.Value)) return;
			if (write && index != iteration.Value) throw new JobRejected();

			// The first non-local read or write establishes the mode for this array.
			// Use array identity so aliases passed through helpers cannot race a writer.
			if (!writes.TryGetValue(array, out bool mode))
			{
				if (write && !JobData.CanWriteElement(array.GetType().GetElementType())) throw new JobRejected();
				mode = writes.GetOrAdd(array, write);
			}
			if (mode != write) throw new JobRejected();
		}

		internal static ParallelLoopResult For(int fromInclusive, int toExclusive, Action<int> body)
		{
			JobWorker parent = current;
			if (parent?.iteration != null) throw new JobRejected();
			Cilbox box = parent == null ? CilboxJobs.Owner.box : parent.Budget.Plan.Box;
			var target = JobPlan.Target(body, box);
			if (!ReferenceEquals(target.o, null)) throw new JobRejected();
			JobBudget budget = parent?.Budget ?? new JobBudget(box);
			JobData snapshot = null;
			object receiver = target.Receiver;
			if (parent == null)
			{
				budget.Plan.Verify(target.meth, new[] { typeof(int), typeof(void) }, true);
				budget.Start(box.interpreterAccountingDropDead);
				snapshot = new JobData(budget);
				receiver = snapshot.Copy(receiver);
			}
			else if (!budget.Plan.Bodies.Contains(target.meth)) throw new JobRejected();

			int extra = 0;
			try
			{
				while (extra < 3 && helpers.Wait(0)) extra++;
				var options = new ParallelOptions { MaxDegreeOfParallelism = extra + 1, TaskScheduler = TaskScheduler.Default };
				var access = new ConcurrentDictionary<Array, bool>();
				var result = Parallel.For(fromInclusive, toExclusive, options, () => new JobWorker(budget, access),
					(i, _, worker) =>
					{
						worker.iteration = i;
						worker.Execute(target.meth, receiver, null);
						return worker;
					}, _ => { });
				budget.Check();
				snapshot?.CopyBack();
				return result;
			}
			finally { if (extra > 0) helpers.Release(extra); }
		}

		internal int Index => iteration.Value;
	}
}
