---
name: umbrella-dotnet-scaffold-hangfire-job
description: 'Add a recurring Hangfire job to an existing Umbrella ASP.NET Core scheduler. Scaffold a scoped server adapter, register its schedule, and preserve eligibility, retry, and failure behavior.'
---

# Scaffold a Hangfire Job

## Purpose

Schedule an operation through a thin adapter in the server project. Keep Hangfire types and scheduling policy out of Core and client projects. Use [Set Up Hangfire](../umbrella-dotnet-setup-hangfire/SKILL.md) if the server has no scheduler.

## Discovery

Read the scheduler registration and an existing job. Trace the underlying operation's enablement, eligibility, retries, failure outcomes, authorization needs, and concurrency protections. Preserve separate manual or startup entry points where their behavior differs. Agree on the recurring ID, cadence, time zone, and missed-run behavior from the task and existing conventions.

## Step 1 -- Scaffold the adapter

- Follow the server's job layout. A typical Umbrella implementation puts a public `I<Operation>Job` in `Jobs/Abstractions` and an internal sealed `<Operation>Job` in `Jobs`, registered as a scoped pair. Expose `Task ExecuteAsync(CancellationToken cancellationToken = default)` and delegate to the existing service.
- Check cancellation first, pass the worker token through asynchronous operations, and let cancellation propagate. Apply the same enablement and due-time checks to both scheduled and dashboard-triggered work. For example, the recurring inventory refresh can check whether work is due while a separate authorized **Refresh now** action explicitly forces it.
- Return normally for expected skips such as disabled or not due. Propagate infrastructure exceptions and report an attempted but unsuccessful result as a failed Hangfire execution. For batched work, retain completed progress and log useful counts when reporting partial failure. Keep sensitive values out of logs and persisted job arguments.
- Choose one owner for retries. When a later schedule already picks up work using persisted retry eligibility, apply `[AutomaticRetry(Attempts = 0)]` to the method Hangfire stores, including the interface method when the expression uses the interface. When Hangfire owns retries, choose a policy that is safe for repeated execution. Shutdown recovery and manual retries can still replay work.

## Step 2 -- Register the recurring job

Reuse the server's startup registrar and injected `IRecurringJobManager`. Choose a stable, unique ID and use the same ID on every replica. For maintenance work that only needs one catch-up after downtime, use a UTC CRON schedule and relaxed misfire handling. Choose the job's time zone and missed-run behavior deliberately when the operation follows a local calendar or needs to account for individually missed runs.

```csharp
var options = new RecurringJobOptions
{
    TimeZone = TimeZoneInfo.Utc,
    MisfireHandling = MisfireHandlingMode.Relaxed
};
_jobs.AddOrUpdate("inventory-refresh",
    Job.FromExpression<IInventoryRefreshJob>(job => job.ExecuteAsync(CancellationToken.None)),
    "*/5 * * * *", options);
```

Hangfire supplies the runtime token for the stored invocation. Treat the recurring ID and the serialized type and method as durable contracts. Plan for queued invocations when changing or removing them. If a feature switch disables the job, remove its recurring definition with `RemoveIfExists` and also check enablement in the adapter. Previously queued jobs remain possible. For a hosted-loop migration, retire the loop registration and coordinate the cutover across replicas.

See Hangfire's [recurring job](https://docs.hangfire.io/en/latest/background-methods/performing-recurrent-tasks.html) and [cancellation](https://docs.hangfire.io/en/latest/background-methods/using-cancellation-tokens.html) guidance.

## Step 3 -- Coordinate shared progress when needed

- Assume redelivery is possible. Reuse existing domain leases, transactional claims, or idempotency protections. A unique recurring ID deduplicates registration, while executions can still overlap.
- For a paged job that must serialize work across replicas, such as file cleanup, keep a shared checkpoint with the partition, continuation token, and next eligible UTC time. With Hangfire SQL storage, one option is a named storage hash guarded by a named lock acquired through `IStorageConnection.AcquireDistributedLock`. Use a bounded wait and hold the lock across reading the checkpoint, checking eligibility, processing a bounded page, and saving progress. Treat lock contention as a skip only if a later execution can safely resume. Propagate other storage failures.
- Define cursor and partial failure behavior for the operation. For example, reset an unusable inventory cursor and defer the scan, retain completed work after individual file failures, and revisit failed files on later passes. On cancellation, leave the last confirmed checkpoint available for resumption. Keep dry-run and retention rules in the underlying service.
- Background execution has no authenticated request principal. If the operation requires an identity, use the app's dedicated maintenance identity with the required permissions. Establish it before creating or resolving the operational scope. If setting an ambient principal, restore the previous principal in `finally`.

## Verification

1. Read `.ai-shared\bundles\umbrella\analyzer-compatibility.md` and build affected projects with installed analyzers.
2. Verify enablement and eligibility, forwarded cancellation, visible failures, and the selected retry behavior. If the job supplies an identity, verify scope resolution under that identity and restoration afterwards.
3. Use disposable scheduler storage for registration and execution tests when those behaviors change. Verify repeated registration and UTC scheduling for the sample pattern. For shared checkpoints, exercise restart recovery and two workers to verify non-overlapping progress.
4. Update the consuming app's job documentation with the stable ID, schedule, and any operator-visible behavior.
