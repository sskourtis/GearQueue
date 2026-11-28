using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Images;
using GearQueue.IntegrationTests.Infrastructure.Protocol;

namespace GearQueue.IntegrationTests.Infrastructure;

/// <summary>
/// A gearmand server running in Docker, built from the repository's docker/gearman.Dockerfile.
///
/// gearmand runs under a small supervisor loop so tests can stop and start the server process
/// without recreating the container (which would change the mapped host port):
/// <list type="bullet">
/// <item><see cref="StopServerAsync"/> kills gearmand and keeps it down,</item>
/// <item><see cref="StartServerAsync"/> lets the supervisor start it again,</item>
/// <item><see cref="PauseAsync"/> freezes the whole container, simulating a host that stops
/// responding while TCP connections stay open (network partition / half-open connections).</item>
/// </list>
/// </summary>
public sealed class GearmandContainer : IAsyncDisposable
{
    private const int GearmanPort = 4730;
    private const string HoldFile = "/tmp/gearmand.hold";
    private const string PidFile = "/run/gearmand.pid";

    private static readonly SemaphoreSlim ImageLock = new(1, 1);
    private static IFutureDockerImage? _image;

    private readonly IContainer _container;

    public string Host => _container.Hostname;
    public int Port => _container.GetMappedPublicPort(GearmanPort);
    public string ConnectionString => $"Hosts={Host}:{Port}";

    private GearmandContainer(IContainer container)
    {
        _container = container;
    }

    public static async Task<GearmandContainer> StartAsync()
    {
        var image = await GetImageAsync();

        var supervisor =
            $"while true; do " +
            $"if [ ! -f {HoldFile} ]; then gearmand -R --log-file=stderr -P {PidFile} --verbose WARNING; fi; " +
            $"sleep 0.1; done";

        var container = new ContainerBuilder(image)
            .WithPortBinding(GearmanPort, true)
            .WithEntrypoint("/bin/sh", "-c")
            .WithCommand(supervisor)
            .Build();

        await container.StartAsync();

        var gearmand = new GearmandContainer(container);
        await gearmand.WaitUntilReadyAsync();

        return gearmand;
    }

    /// <summary>
    /// Kills gearmand and keeps it down until <see cref="StartServerAsync"/> is called.
    /// All jobs are lost (the server runs without a persistent queue).
    /// </summary>
    public async Task StopServerAsync()
    {
        await ExecAsync($"touch {HoldFile}; kill $(cat {PidFile}); while [ -e /proc/$(cat {PidFile})/status ]; do sleep 0.05; done");
    }

    public async Task StartServerAsync()
    {
        await ExecAsync($"rm -f {HoldFile}");
        await WaitUntilReadyAsync();
    }

    /// <summary>
    /// Restarts gearmand (kill followed by an immediate start by the supervisor).
    /// </summary>
    public async Task RestartServerAsync()
    {
        await StopServerAsync();
        await StartServerAsync();
    }

    /// <summary>
    /// Freezes every process of the container. Open TCP connections stay established but nothing answers.
    /// </summary>
    public Task PauseAsync() => _container.PauseAsync();

    public Task UnpauseAsync() => _container.UnpauseAsync();

    private async Task ExecAsync(string script)
    {
        var result = await _container.ExecAsync(["/bin/sh", "-c", script]);

        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Command failed ({result.ExitCode}): {script}\n{result.Stderr}");
        }
    }

    private async Task WaitUntilReadyAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);

        while (true)
        {
            try
            {
                var lines = await GearmanAdmin.CommandAsync(Host, Port, "version");

                if (lines.Count > 0 && lines[0].StartsWith("OK", StringComparison.Ordinal))
                {
                    return;
                }
            }
            catch (Exception) when (DateTime.UtcNow < deadline)
            {
                // Not listening yet
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("gearmand did not become ready in time");
            }

            await Task.Delay(100);
        }
    }

    private static async Task<IFutureDockerImage> GetImageAsync()
    {
        await ImageLock.WaitAsync();

        try
        {
            if (_image is not null)
            {
                return _image;
            }

            var image = new ImageFromDockerfileBuilder()
                .WithDockerfileDirectory(CommonDirectoryPath.GetSolutionDirectory(), "docker")
                .WithDockerfile("gearman.Dockerfile")
                .WithName("gearqueue-integration-gearmand:latest")
                .WithCleanUp(false)
                .Build();

            await image.CreateAsync();

            return _image = image;
        }
        finally
        {
            ImageLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _container.DisposeAsync();
    }
}

/// <summary>
/// One gearmand container shared by all tests of a class. Tests isolate themselves by using
/// unique function names (<see cref="TestNames.Function"/>).
/// Tests that stop, restart or pause the server must start their own <see cref="GearmandContainer"/>.
/// </summary>
public sealed class GearmandFixture : IAsyncLifetime
{
    private GearmandContainer? _gearmand;

    public GearmandContainer Gearmand => _gearmand ?? throw new InvalidOperationException("Not started");

    public async ValueTask InitializeAsync()
    {
        _gearmand = await GearmandContainer.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_gearmand is not null)
        {
            await _gearmand.DisposeAsync();
        }
    }
}

public static class TestNames
{
    public static string Function(string prefix = "fn") => $"{prefix}-{Guid.NewGuid():N}";
}
