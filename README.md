# GearQueue

GearQueue is a high-performance C# client library for the [Gearman Job Server](http://gearman.org/).  
It provides fully asynchronous APIs, efficient connection pooling, and flexible worker configuration for building scalable distributed systems.

[Documentation](https://github.com/sskourtis/GearQueue/wiki)

> [!WARNING]  
> While there are no known issues, GearQueue is very new and has not been tested in production yet.

---

## HighLights

- Support for multiple Gearman hosts with health tracking
- High-performance connection pooling for job submissions
- Fully asynchronous design (no synchronous job support)
- Built-in JSON serialization, with the option to define custom serializers
- Multiple function handler registrations per worker
- Configurable concurrency settings per worker
- Reusable middleware support for workers
- Metrics collection support (Prometheus integration available as a separate library)
- Batch job processing, configurable by batch size and timeout
- Key-based batching support

---

##  Installation

Install from NuGet:

```bash
dotnet add package GearQueue
dotnet add package GearQueue.DependencyInjection
```

## Quick Start

**Define the job contract**

```csharp
[GearQueueJob("test-function")]
public class JobContract
{
    public string TestField { get; set; }
}
```

**Create a job handler**

```csharp
public class SampleHandler : AbstractHandler<JobContract>
{
    public override Task<JobResult> Handle(JobContract job, JobContext context)
    {
        // process the job, honoring context.CancellationToken (signalled on shutdown)

        return Task.FromResult(JobResult.Success);
    }
}
```

**Register GearQueue in dependency injection**

```csharp
builder.Services.AddGearQueue(g =>
{
    // Optional: System.Text.Json (GearQueueJsonJobSerializer) is used by default
    // g.SetDefaultSerializer(new GearQueueNewtonsoftJsonJobSerializer());

    g.AddProducer("Hosts=localhost:4730; MaxConnections=100");

    g.AddWorker("Hosts=localhost:4730; MaxConcurrency=10; Connections=1")
        .SetHandler<SampleHandler>("test-function");

    // Registers an IProducer<T> for every class with the [GearQueueJob] attribute
    g.RegisterTypedProducerFromAssembly(Assembly.GetAssembly(typeof(Program))!);
});
```

**Submit jobs**

```csharp
// Typed producer, registered by RegisterTypedProducerFromAssembly
var producer = serviceProvider.GetRequiredService<IProducer<JobContract>>();

var submitted = await producer.Produce(new JobContract
{
    TestField = "dummy data"
});

// false: no server accepted the job (all unreachable, timed out or rejected it). Nothing was queued.
```

## How it behaves

- **Submissions** return `true` once a job server confirmed the job. They return `false` when no server accepted it
  (with several servers, the next one is tried first); they throw only for invalid arguments or cancellation.
- **Results**: `JobResult.Success` completes the job. `Failure` and `PermanentFailure` both send `WORK_FAIL`, and
  gearman **drops** the job: there are no automatic retries. Retry inside the handler, or submit a new job and return
  `Success`. A handler that throws reports `PermanentFailure`.
- **At-least-once**: a job whose result never reaches the server (crash, lost connection) is requeued by the server
  and runs again. Handlers should be idempotent.
- **Unique IDs**: `JobOptions.UniqueId` de-duplicates jobs: while a job with the same function and unique ID is
  queued or running, another submission is merged into it and its payload discarded. Leave it unset unless that is
  what you want. Unique ID and batch key together are limited to 64 bytes.
- **Dependency injection**: each job (or batch) runs in its own DI scope (`CreateScope`, default `true`), so scoped
  dependencies such as a `DbContext` are created per job and disposed afterwards.
- **Shutdown**: running jobs finish and report their result (bounded by the host's shutdown timeout) and their
  `CancellationToken` is cancelled. Jobs that were received but not started are handed back to the server.
- **Resilience**: workers reconnect on any connection or protocol error; producers discard connections whose state is
  uncertain and stop sending to servers that keep failing until their health check interval elapses.

## Development

```bash
# Unit tests
dotnet test test/GearQueue.UnitTests

# Integration tests (require a running Docker daemon)
dotnet test test/GearQueue.IntegrationTests
```

The integration tests build a gearmand image from `docker/gearman.Dockerfile` with
[Testcontainers](https://dotnet.testcontainers.org/) and also use an in-process scripted fake server
(`FakeGearmanServer`) for deterministic fault injection (timeouts, partial packets, unexpected packets, resets).

If Testcontainers fails to pull images with `unauthorized: incorrect username or password`, your
`~/.docker/config.json` holds stale Docker Hub credentials. Run `docker login` again, or pull the images
named in the error once with `docker pull` (Testcontainers reuses locally cached images).
