using GearQueue.Options;
using GearQueue.Worker;
using GearQueue.Worker.Executor;
using GearQueue.Worker.Pipeline;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using static GearQueue.UnitTests.Worker.JobContextUtils;

namespace GearQueue.UnitTests.Worker;

public class AsynchronousJobExecutorTests
{
    private const int MaxConcurrency = 5;
    private readonly int _connectionId = Random.Shared.Next(1, 100);
    private readonly IWorkerPipeline _pipeline = Substitute.For<IWorkerPipeline>();
    private readonly AsynchronousJobExecutor _sut;

    public AsynchronousJobExecutorTests()
    {
        _sut = new AsynchronousJobExecutor(new WorkerOptions
            {
                MaxConcurrency = MaxConcurrency,
            },
            _pipeline,
            Substitute.For<ILoggerFactory>());
    }
    
    [InlineData(JobResult.Success)]
    [InlineData(JobResult.PermanentFailure)]
    [InlineData(JobResult.Failure)]
    [Theory]
    public async Task Execute_ShouldReturnCorrectResult_WhenCalledForRegularJob(JobResult returnedResult)
    {
        // Arrange
        var context = CreateJobContext(_connectionId);
        _pipeline.InvokeAsync(context).Returns(_ =>
        {
            context.SetResult(returnedResult);
            return Task.CompletedTask;
        });
        
        var receivedResults = _sut.RegisterResults(_connectionId);

        // Act
        var result = await _sut.Execute(context, CancellationToken.None);
        await _sut.WaitAllExecutions();

        // Assert
        Assert.Null(result);
        Assert.Equal([(context.JobHandle, returnedResult)], receivedResults);
    }
    
    [Fact]
    public async Task Execute_ShouldReturnPermanentFailure_WhenCalledForRegularJobAndResultIsUnset()
    {
        // Arrange
        var context = CreateJobContext(_connectionId);
        _pipeline.InvokeAsync(context).Returns(Task.CompletedTask);
        var receivedResults = _sut.RegisterResults(_connectionId);

        // Act
        var result = await _sut.Execute(context, CancellationToken.None);
        await _sut.WaitAllExecutions();
        
        // Assert
        Assert.Null(result);
        Assert.Equal([(context.JobHandle, JobResult.PermanentFailure)], receivedResults);
    }
    
    [Fact]
    public async Task Execute_ShouldReturnPermanentFailure_WhenPipelineThrows()
    {
        // Arrange
        var context = CreateJobContext(_connectionId);
        _pipeline.InvokeAsync(context).Throws(new Exception("handler error"));
        var receivedResults = _sut.RegisterResults(_connectionId);
        
        // Act
        var result = await _sut.Execute(context, CancellationToken.None);
        await _sut.WaitAllExecutions();
        
        // Assert
        Assert.Null(result);
        Assert.Equal([(context.JobHandle, JobResult.PermanentFailure)], receivedResults);
    }
    
    [InlineData(JobResult.Success)]
    [InlineData(JobResult.PermanentFailure)]
    [InlineData(JobResult.Failure)]
    [Theory]
    public async Task Execute_ShouldReturnCorrectResult_WhenCalledForBatchJob(JobResult returnedResult)
    {
        // Arrange
        var context = CreateBatchJobContext(Random.Shared.Next(4,8), _connectionId);
        _pipeline.InvokeAsync(context).Returns(_ =>
        {
            context.SetResult(returnedResult);
            return Task.CompletedTask;
        });
        var receivedResults = _sut.RegisterResults(_connectionId);

        // Act
        var result = await _sut.Execute(context, CancellationToken.None);
        await _sut.WaitAllExecutions();
        
        // Assert
        Assert.Null(result);
        Assert.Equal(context.Batches.Count(), receivedResults.Count);
        Assert.Equal(receivedResults.Count, receivedResults.Select(c => c.Handle).Distinct().Count());;
        foreach (var receivedResult in receivedResults)
        {
            Assert.Equal(returnedResult, receivedResult.Result);
            Assert.Contains(receivedResult.Handle, context.Batches.Select(b => b.JobHandle));
        }
    }
    

    [Fact]
    public async Task Execute_ShouldReturnPermanentFailure_WhenCalledForBatchJobAndResultIsUnset()
    {
        // Arrange
        var context = CreateBatchJobContext(Random.Shared.Next(4,8), _connectionId);
        _pipeline.InvokeAsync(context).Returns(Task.CompletedTask);
        var receivedResults = _sut.RegisterResults(_connectionId);

        // Act
        var result = await _sut.Execute(context, CancellationToken.None);
        await _sut.WaitAllExecutions();
        
        // Assert
        Assert.Null(result);
        Assert.Equal(context.Batches.Count(), receivedResults.Count);
        Assert.Equal(receivedResults.Count, receivedResults.Select(c => c.Handle).Distinct().Count());;
        foreach (var receivedResult in receivedResults)
        {
            Assert.Equal(JobResult.PermanentFailure, receivedResult.Result);
            Assert.Contains(receivedResult.Handle, context.Batches.Select(b => b.JobHandle));
        }
    }
    
    [Fact]
    public async Task Execute_ShouldReturnPermanentFailure_WhenCalledForBatchJobAndPipelineThrows()
    {
        // Arrange
        var context = CreateBatchJobContext(Random.Shared.Next(4,8), _connectionId);
        _pipeline.InvokeAsync(context).Throws(new Exception("handler error"));
        var receivedResults = _sut.RegisterResults(_connectionId);

        // Act
        var result = await _sut.Execute(context, CancellationToken.None);
        await _sut.WaitAllExecutions();
        
        // Assert
        Assert.Null(result);
        Assert.Equal(context.Batches.Count(), receivedResults.Count);
        Assert.Equal(receivedResults.Count, receivedResults.Select(c => c.Handle).Distinct().Count());;
        foreach (var receivedResult in receivedResults)
        {
            Assert.Equal(JobResult.PermanentFailure, receivedResult.Result);
            Assert.Contains(receivedResult.Handle, context.Batches.Select(b => b.JobHandle));
        }
    }
    
    [Fact]
    public async Task Execute_ShouldExecuteJobsConcurrently_WhenCalledMultipleTimes()
    {
        // Arrange
        const int taskDelayMs = 50;
        var current = 0;
        var peak = 0;
        var receivedResults = _sut.RegisterResults(_connectionId);
        _pipeline.InvokeAsync(Arg.Any<JobContext>()).Returns(async (info) =>
        {
            var running = Interlocked.Increment(ref current);
            InterlockedMax(ref peak, running);

            await Task.Delay(taskDelayMs);

            info.Arg<JobContext>().SetResult(JobResult.Success);
            Interlocked.Decrement(ref current);
        });

        // Act
        for (var i = 0; i < MaxConcurrency; i++)
        {
            var context = CreateJobContext( _connectionId);

            var result = await _sut.Execute(context, CancellationToken.None);

            Assert.Null(result);
        }

        await _sut.WaitAllExecutions();

        // Assert - all jobs ran at the same time
        Assert.Equal(MaxConcurrency, peak);
        foreach (var (_, result) in receivedResults)
        {
            Assert.Equal(JobResult.Success, result);
        }
    }
    
    [Fact]
    public async Task Execute_ShouldExecuteJobsConcurrentlyUpToLimit_WhenCalledMultipleTimes()
    {
        // Arrange
        const int taskDelayMs = 50;
        var current = 0;
        var peak = 0;
        var receivedResults = _sut.RegisterResults(_connectionId);
        _pipeline.InvokeAsync(Arg.Any<JobContext>()).Returns(async (info) =>
        {
            var running = Interlocked.Increment(ref current);
            InterlockedMax(ref peak, running);

            await Task.Delay(taskDelayMs);

            info.Arg<JobContext>().SetResult(JobResult.Success);
            Interlocked.Decrement(ref current);
        });

        // Act - submit twice the limit
        for (var i = 0; i < (MaxConcurrency * 2); i++)
        {
            var context = CreateJobContext( _connectionId);

            var result = await _sut.Execute(context, CancellationToken.None);

            Assert.Null(result);
        }

        await _sut.WaitAllExecutions();

        // Assert - concurrency was capped at the limit and never exceeded it
        Assert.Equal(MaxConcurrency, peak);
        foreach (var (_, result) in receivedResults)
        {
            Assert.Equal(JobResult.Success, result);
        }
    }

    // Atomically raises target to value if value is greater. There is no
    // built-in Interlocked.Max, so this is the standard CAS loop.
    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        do
        {
            current = Volatile.Read(ref target);
            if (value <= current)
            {
                return;
            }
        } while (Interlocked.CompareExchange(ref target, value, current) != current);
    }

    [Fact]
    public async Task Execute_ReportsTheResultOnlyOnce_WhenReportingFails()
    {
        // Arrange
        var context = CreateJobContext(_connectionId);
        _pipeline.InvokeAsync(context).Returns(_ =>
        {
            context.SetResult(JobResult.Success);
            return Task.CompletedTask;
        });

        var reported = new List<(string Handle, JobResult Result)>();
        _sut.RegisterAsyncResultCallback(_connectionId, (handle, result) =>
        {
            reported.Add((handle, result));
            throw new InvalidOperationException("connection gone");
        });

        // Act
        await _sut.Execute(context, CancellationToken.None);
        await _sut.WaitAllExecutions();

        // Assert: no second, contradicting PermanentFailure after the failed Success report
        Assert.Equal([(context.JobHandle, JobResult.Success)], reported);
    }

    [Fact]
    public async Task Execute_ReportsEveryJobOfABatchOnce_WhenReportingOneOfThemFails()
    {
        // Arrange
        var context = CreateBatchJobContext(5, _connectionId);
        _pipeline.InvokeAsync(context).Returns(_ =>
        {
            context.SetResult(JobResult.Success);
            return Task.CompletedTask;
        });

        var failingHandle = context.Batches[0].JobHandle;
        var reported = new List<(string Handle, JobResult Result)>();
        _sut.RegisterAsyncResultCallback(_connectionId, (handle, result) =>
        {
            reported.Add((handle, result));
            return handle == failingHandle
                ? throw new InvalidOperationException("connection gone")
                : Task.CompletedTask;
        });

        // Act
        await _sut.Execute(context, CancellationToken.None);
        await _sut.WaitAllExecutions();

        // Assert
        Assert.Equal(
            context.Batches.Select(b => (b.JobHandle, JobResult.Success)).Order(),
            reported.Order());
    }
}
