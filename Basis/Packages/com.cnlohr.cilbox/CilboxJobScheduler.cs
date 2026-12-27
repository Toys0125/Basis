using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace Cilbox
{
	// The main thread owns admission, publication, subscription and teardown.
	// Workers publish exactly one outcome through finished, never a script callback.
#if UNITY_6000_7_OR_NEWER
	[Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
	internal sealed class JobScheduler
	{
		private static readonly SemaphoreSlim slots = new SemaphoreSlim(Math.Max(4, Math.Min(8, Environment.ProcessorCount)));
		private readonly Cilbox box;
		private readonly HashSet<JobRecord> active = new HashSet<JobRecord>();
		private readonly HashSet<JobRecord> notifications = new HashSet<JobRecord>();
		private readonly ConcurrentQueue<JobRecord> finished = new ConcurrentQueue<JobRecord>();
		internal int Count => active.Count;

		internal JobScheduler(Cilbox box) => this.box = box;

		internal void Admit(JobRecord job, Delegate callback, object[] args, Type resultType)
		{
			// No script code runs between either check and the two reservations.
			LimitScope scope = Count >= box.MaxJobs ? LimitScope.Box :
				job.Owner.jobCount >= job.Owner.MaxProxyJobs ? LimitScope.Proxy :
				!slots.Wait(0) ? LimitScope.Global : LimitScope.None;
			if (scope != LimitScope.None)
			{
				job.Reject(JobFailure.MaxJobsReached, scope);
				return;
			}
			active.Add(job);
			job.Owner.jobCount++;
			try
			{
				var target = JobPlan.Target(callback, box);
				if (!ReferenceEquals(target.o, null)) throw new JobRejected();
				var budget = job.Budget = new JobBudget(box);
				budget.Plan.Verify(target.meth, callback.GetType().GetGenericArguments(), false);
				budget.Start(box.interpreterAccountingDropDead);
				var snapshot = new JobData(budget);
				object receiver = snapshot.Copy(target.Receiver);
				for (int i = 0; i < args.Length; i++) args[i] = snapshot.Copy(args[i]);
				budget.Check();
				CilboxMethod method = target.meth;
				if (!ThreadPool.QueueUserWorkItem(_ => Run(job, method, receiver, args, resultType)))
					throw new InvalidOperationException();
			}
			catch (Exception error)
			{
				slots.Release();
				Release(job);
				job.Reject(error is TimeoutException ? JobFailure.BudgetExceeded : JobFailure.UnsafeCode);
			}
		}

		private void Run(JobRecord job, CilboxMethod method, object receiver, object[] args, Type resultType)
		{
			try
			{
				job.Started = true;
				JobBudget budget = job.Budget;
				budget.Start();
				object value = new JobWorker(budget).Execute(method, receiver, args);
				budget.Check();
				// Check the actual value as well as the serialized signature. In particular
				// a malformed ret must not export a method pointer, delegate or stack slot.
				if (value != null && !resultType.IsInstanceOfType(value))
				{
					Type type = Nullable.GetUnderlyingType(resultType) ?? resultType;
					if (!value.GetType().IsPrimitive || (!type.IsPrimitive && !type.IsEnum)) throw new JobRejected();
					value = type.IsEnum ? Enum.ToObject(type, value) : Convert.ChangeType(value, type);
				}
				if (value == null && resultType.IsValueType && Nullable.GetUnderlyingType(resultType) == null) throw new JobRejected();
				job.Value = new JobData(budget).Copy(value);
				budget.Check();
			}
			catch (Exception error)
			{
				Exception cause = error is AggregateException batch ? batch.Flatten().InnerExceptions[0] : error.GetBaseException();
				job.Outcome = cause is TimeoutException ? JobFailure.BudgetExceeded :
					cause is JobRejected ? JobFailure.UnsafeCode : JobFailure.ExecutionFailed;
			}
			finally
			{
				slots.Release();
				finished.Enqueue(job);
			}
		}

		private bool Release(JobRecord job)
		{
			if (!active.Remove(job)) return false;
			job.Owner.jobCount--;
			return true;
		}

		internal void Notify(JobRecord job) => notifications.Add(job);

		internal void Dispatch()
		{
			while (finished.TryDequeue(out var job))
			{
				if (!Release(job)) continue;
				bool cancelled = job.Budget.Cancelled;
				job.Budget = null;
				job.Reason = cancelled ? JobFailure.None : job.Outcome;
				job.Status = cancelled ? JobStatus.Cancelled :
					job.Reason == JobFailure.None ? JobStatus.Succeeded : JobStatus.Failed;
				Notify(job);
			}
			if (notifications.Count == 0) return;
			// Subscriptions made during a callback run on the next frame.
			var pending = new List<JobRecord>(notifications);
			notifications.Clear();
			foreach (var record in pending) record.Deliver();
		}

		internal void Detach(CilboxProxy owner)
		{
			foreach (var job in active) job.Detach(owner);
			foreach (var job in notifications) job.Detach(owner);
		}

		internal void Stop()
		{
			foreach (var job in active)
			{
				job.Detach(job.Owner);
				job.Owner.jobCount--;
				job.Status = JobStatus.Cancelled;
			}
			active.Clear();
			foreach (var job in notifications) job.Detach(job.Owner);
			notifications.Clear();
		}
	}
}
