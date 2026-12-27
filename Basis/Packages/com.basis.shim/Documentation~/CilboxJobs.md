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

## Data and operations

The Basis policy resolves calls first. CILBox checks the job, every helper and each loop body before dispatch. Export scripts with return-type metadata.

- Pass primitives, enums, nullable values, one-dimensional arrays and structs whose fields are all data. The job receives a snapshot of arguments and captures. Results are copied back on success.
- Use arithmetic, array access, direct script helpers and scalar operations from `Math`, `MathF` and `decimal`.
- Unity values include `Vector2`, `Vector3`, `Vector4`, their integer variants, `Quaternion`, `Matrix4x4`, `Color` and `Color32`. Reviewed operations include vector arithmetic, normalization, interpolation, quaternion rotation, matrix transforms and scalar `Mathf` functions. Read scene state on the main thread before scheduling.
- `Unity.Mathematics` supports boolean, integer, half, float and double vectors, boolean, integer, float and double matrices, `quaternion` and `RigidTransform`. Use named components, swizzles and functions such as `math.mul`, `math.dot` and `math.normalizesafe`. Unchecked vector and matrix indexers are blocked.
- Strings are immutable. Jobs can use literals, length, character indexing, ordinal equality and comparison, null or whitespace checks, substrings and string-only concatenation.
- Use concrete `List<T>` and `Dictionary<TKey, TValue>` with data-only elements. Dictionary keys must be strings, primitives, enums or decimals with the default comparer. Nested collections keep aliases within one snapshot. Subclasses and custom comparers are rejected.
- Read collections with `Count`, indexers, `Dictionary.ContainsKey` and `List.ToArray`. Outside parallel loops you can also use `Add` and assign through indexers. Use indexed loops over lists. Enumerators, LINQ and callbacks are outside the worker subset.

For example, schedule this function with `CilboxJobs.Schedule(TransformPoints, points, matrix)`. The input list stays private to the caller and each iteration owns one output slot.

```csharp
static Vector3[] TransformPoints(System.Collections.Generic.List<Vector3> points, Matrix4x4 matrix)
{
    var output = new Vector3[points.Count];
    Parallel.For(0, output.Length, i => output[i] = matrix.MultiplyPoint3x4(points[i]));
    return output;
}
```

## Worker restrictions

- Capturing a behaviour, Unity object or another delegate is rejected. Workers cannot use scene APIs, implicit time reads such as `SmoothDamp`, arbitrary static fields, dynamic dispatch, recursion, exception handlers, nested jobs or nested parallel loops.
- Only `Parallel.For(int, int, Action<int>)` is available. It completes synchronously. Read-only inputs can be indexed freely. For arrays being written, each iteration may access only its own index. Write self-contained values or strings into flat arrays. Capture arrays in locals instead of accessing behaviour fields. Outside a job the loop copies back arrays only after success.
- The box timeout, a shared instruction limit and a 16 MiB data budget apply across the job and its loop partitions. Snapshots, collection growth and new strings count toward this budget. Invalid worker code is rejected before scheduling. A runtime violation such as writing another iteration's element fails the job.
