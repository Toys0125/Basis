using System;
using System.Collections.Generic;
using System.Threading;
using UnityEngine;

namespace Cilbox
{
	public enum JobStatus { Pending, Running, Succeeded, Failed, Cancelled, Rejected }
	public enum JobFailure { None, MaxJobsReached, UnsafeCode, BudgetExceeded, ExecutionFailed }
	public enum LimitScope { None, Box, Proxy, Global }

	public sealed class CilboxJob<T>
	{
		private readonly JobRecord record;
		internal CilboxJob(JobRecord record) => this.record = record;

		public JobStatus Status => record.Status == JobStatus.Pending && record.Started ? JobStatus.Running : record.Status;
		public JobFailure Reason => record.Reason;
		public LimitScope LimitScope => record.Scope;
		public bool IsCompleted => Status >= JobStatus.Succeeded;
		public T Result => Status == JobStatus.Succeeded ? (T)record.Value : throw new InvalidOperationException("No successful job result.");
		public void Cancel() => record.Cancel();

		public event Action<CilboxJob<T>> Completed
		{
			add => record.Subscribe(value);
			remove => record.Unsubscribe(value);
		}
	}

#if UNITY_6000_7_OR_NEWER
	[Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
	public static class CilboxJobs
	{
		[ThreadStatic] internal static CilboxProxy Current;
		internal static CilboxProxy Owner
		{
			get
			{
				var owner = Current;
				if (ReferenceEquals(owner, null) || owner.box.jobThread != Thread.CurrentThread.ManagedThreadId ||
					!owner || owner.disabled || !owner.isActiveAndEnabled || !owner.box || owner.box.disabled || !owner.box.isActiveAndEnabled)
					throw new InvalidOperationException("Jobs require a live, main-thread CILBox script.");
				return owner;
			}
		}

		public static int MaxJobs => Owner.box.MaxJobs;
		public static int JobCount => Owner.box.jobs?.Count ?? 0;
		public static int MaxProxyJobs => Owner.MaxProxyJobs;
		public static int ProxyJobCount => Owner.jobCount;

		public static CilboxJob<R> Schedule<R>(Func<R> function) =>
			Submit<R>(function, Array.Empty<object>());
		public static CilboxJob<R> Schedule<A, R>(Func<A, R> function, A a) =>
			Submit<R>(function, new object[] { a });
		public static CilboxJob<R> Schedule<A, B, R>(Func<A, B, R> function, A a, B b) =>
			Submit<R>(function, new object[] { a, b });
		public static CilboxJob<R> Schedule<A, B, C, R>(Func<A, B, C, R> function, A a, B b, C c) =>
			Submit<R>(function, new object[] { a, b, c });
		public static CilboxJob<R> Schedule<A, B, C, D, R>(Func<A, B, C, D, R> function, A a, B b, C c, D d) =>
			Submit<R>(function, new object[] { a, b, c, d });

		public static bool TrySchedule<R>(Func<R> function, out CilboxJob<R> job) =>
			(job = Schedule(function)).Status != JobStatus.Rejected;
		public static bool TrySchedule<A, R>(Func<A, R> function, A a, out CilboxJob<R> job) =>
			(job = Schedule(function, a)).Status != JobStatus.Rejected;
		public static bool TrySchedule<A, B, R>(Func<A, B, R> function, A a, B b, out CilboxJob<R> job) =>
			(job = Schedule(function, a, b)).Status != JobStatus.Rejected;
		public static bool TrySchedule<A, B, C, R>(Func<A, B, C, R> function, A a, B b, C c, out CilboxJob<R> job) =>
			(job = Schedule(function, a, b, c)).Status != JobStatus.Rejected;
		public static bool TrySchedule<A, B, C, D, R>(Func<A, B, C, D, R> function, A a, B b, C c, D d, out CilboxJob<R> job) =>
			(job = Schedule(function, a, b, c, d)).Status != JobStatus.Rejected;

		private static CilboxJob<R> Submit<R>(Delegate function, object[] args)
		{
			CilboxProxy owner = Owner;
			var scheduler = owner.box.jobs ??= new JobScheduler(owner.box);
			var record = new JobRecord(scheduler, owner);
			var job = new CilboxJob<R>(record);
			record.Handle = job;
			scheduler.Admit(record, function, args, typeof(R));
			return job;
		}
	}

	public abstract partial class Cilbox
	{
		[SerializeField, Min(0)] private int maxJobs = 4;
		public int MaxJobs => Math.Min(32, Math.Max(0, maxJobs));
		internal int jobThread;
		internal JobScheduler jobs;
		private void OnDisable() => StopJobs();

		private void StopJobs()
		{
			jobs?.Stop();
			jobs = null;
		}
	}

	internal sealed class JobRecord
	{
		internal readonly JobScheduler Scheduler;
		internal readonly CilboxProxy Owner;
		internal object Handle;
		internal volatile JobStatus Status;
		internal volatile bool Started;
		internal JobFailure Reason;
		internal LimitScope Scope;
		internal JobBudget Budget;
		internal object Value;
		internal JobFailure Outcome;
		private readonly List<Subscription> listeners = new List<Subscription>();
		private readonly int generation;

		internal JobRecord(JobScheduler scheduler, CilboxProxy owner)
		{
			Scheduler = scheduler;
			Owner = owner;
			generation = owner.jobGeneration;
		}

		internal void Cancel()
		{
			if (Status < JobStatus.Succeeded && Budget != null) Budget.Cancelled = true;
		}

		internal void Reject(JobFailure reason, LimitScope scope = LimitScope.None)
		{
			Reason = reason;
			Scope = scope;
			Budget = null;
			Status = JobStatus.Rejected;
		}

		private sealed class Subscription
		{
			internal CilboxProxy Owner;
			internal int Generation;
			internal CilboxPlatform.DelegateRepackage Target;
		}

		internal void Subscribe(Delegate callback)
		{
			if (callback == null) return;
			var owner = CilboxJobs.Owner;
			if (owner.box.jobs != Scheduler || Owner.jobGeneration != generation) return;
			var target = JobPlan.Target(callback, owner.box);
			if ((!ReferenceEquals(target.o, null) && !ReferenceEquals(target.o, owner)) ||
				!target.meth.isVoid || target.meth.typeParameters.Length != 1 ||
				target.meth.typeParameters[0] != Handle.GetType()) throw new JobRejected();
			if (listeners.Count >= 64) throw new InvalidOperationException("Job subscription limit reached.");
			listeners.Add(new Subscription { Owner = owner, Generation = owner.jobGeneration, Target = target });
			if (Status >= JobStatus.Succeeded) Scheduler.Notify(this);
		}

		internal void Unsubscribe(Delegate callback)
		{
			if (callback?.Target is not CilboxPlatform.DelegateRepackage target) return;
			for (int i = listeners.Count - 1; i >= 0; i--)
			{
				var sub = listeners[i];
				if (sub.Owner == CilboxJobs.Owner && sub.Target.meth == target.meth && ReferenceEquals(sub.Target.Receiver, target.Receiver))
				{
					listeners.RemoveAt(i);
					break;
				}
			}
		}

		internal void Detach(CilboxProxy proxy)
		{
			if (ReferenceEquals(Owner, proxy))
			{
				Cancel();
				listeners.Clear();
			}
			else listeners.RemoveAll(sub => ReferenceEquals(sub.Owner, proxy));
		}

		internal void Deliver()
		{
			var pending = listeners.ToArray();
			listeners.Clear();
			foreach (var sub in pending)
			{
				if (!Owner || Owner.jobGeneration != generation || !sub.Owner || sub.Generation != sub.Owner.jobGeneration ||
					sub.Owner.disabled || !sub.Owner.isActiveAndEnabled || sub.Owner.box.jobs != Scheduler) continue;
				try { sub.Target.meth.InterpretReceiver(sub.Target.Receiver, new[] { Handle }, sub.Owner); }
				catch (Exception e) { Debug.LogException(e); }
			}
		}
	}
}
