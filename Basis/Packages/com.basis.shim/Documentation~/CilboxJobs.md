# Data-only CILBox jobs

Schedule work from a live CILBox script. Copy any Unity values you need into data first. Apply the result to the scene from the completion callback.

```csharp
using Cilbox;
using System.Threading.Tasks;
using UnityEngine;

[Cilboxable]
public class ScaleSamples : MonoBehaviour
{
    public float[] samples;
    private float[] scaled;

    static float[] Scale(float[] input, float gain)
    {
        var output = new float[input.Length];
        Parallel.For(0, input.Length, i => output[i] = input[i] * gain);
        return output;
    }

    void Start()
    {
        var job = CilboxJobs.Schedule(Scale, samples, 0.5f);
        job.Completed += OnScaled;
    }

    void OnScaled(CilboxJob<float[]> job)
    {
        if (job.Status == JobStatus.Succeeded) scaled = job.Result;
    }
}
```

## Scheduling and completion

`Schedule` accepts an interpreted function with zero to four arguments. `TrySchedule` uses the same admission check and returns a handle even on rejection.

```csharp
if (CilboxJobs.TrySchedule(Scale, samples, 0.5f, out var job))
    job.Completed += OnScaled;
else if (job.Reason == JobFailure.MaxJobsReached)
    Debug.Log(job.LimitScope.ToString());
```

- Poll `IsCompleted` or subscribe to `Completed`. Success, failure, cancellation and rejection all support late subscriptions. Handlers run on a main-thread update after capacity is released. Read `Result` only on success.
- `Cancel()` requests cooperative cancellation. Disabling or destroying a proxy cancels its jobs and removes its subscriptions. Disabling or reloading a box stops its jobs.
- Set **Max Jobs** on the box and **Max Proxy Jobs** on each proxy. Defaults are 4 and 2, with a hard maximum of 32 each. Zero disables admission. Scripts can read `CilboxJobs.MaxJobs`, `JobCount`, `MaxProxyJobs` and `ProxyJobCount`. Counts can change before the next call. Use `TrySchedule` to reserve capacity.
- `LimitScope` identifies a box, proxy or global worker limit. The global limit is 4–8 outstanding worker tasks, depending on CPU count.

## Worker restrictions

The Basis policy resolves calls first. CILBox then checks the worker function, every helper and the loop body. Scripts need to be exported with return-type metadata to schedule jobs.

- Pass primitive values, enums, nullable values, one-dimensional arrays and structs with data-only fields. Arguments and data-only closures are copied. Capturing a behaviour, Unity object or another delegate is rejected.
- Use arithmetic, array operations, direct script helpers and supported scalar operations from `Math`, `MathF` and `decimal`. Static fields, virtual or indirect calls, recursion, exception handlers, Unity API calls, nested jobs and nested parallel loops are rejected.
- Only `Parallel.For(int, int, Action<int>)` is available. It completes synchronously. Read-only inputs can be indexed freely. For arrays being written, each iteration may access only its own index. Write self-contained values into flat arrays. Capture arrays in locals instead of accessing behaviour fields. Outside a job the loop copies back arrays only after success.
- The box timeout, a shared instruction limit and a 16 MiB data budget apply across the job and its loop partitions. Invalid worker code is rejected before scheduling. A runtime violation such as writing another iteration's element fails the job.
