using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DotNet.Testcontainers.Containers;
using Xunit;

namespace TestFramework.Container.Tests;

/// <summary>
/// A container whose Docker-assigned host port is already held by a socket on the host is built again and
/// started again; nothing else is.
/// </summary>
/// <remarks>
/// Docker draws assigned host ports from the range the operating system also uses for outbound source ports,
/// and it never retries when one of them turns out to be taken. Restarting the same container leaves it
/// running without its published port, so the only recovery is a new container. No Docker here: the
/// containers are stand-ins that fail the way the daemon does, and the host records what was removed.
/// </remarks>
public class ContainerStartupTests
{
    private const string AssignedPortsOnly = """{"10000/tcp":[{"HostIp":"127.0.0.1","HostPort":""}],"10001/tcp":[{"HostIp":"127.0.0.1","HostPort":"0"}]}""";

    private static Exception BindCollision(string endpoint)
        => new InvalidOperationException(
            $"Docker API responded with status code=InternalServerError, response={{\"message\":\"driver failed programming external connectivity on endpoint tf-test: Error starting userland proxy: listen tcp4 {endpoint}: bind: address already in use\"}}");

    [Fact]
    public async Task AStartThatCollidesOnAnAssignedPort_IsBuiltAgain_AndTheNewContainerIsHandedOver()
    {
        Host host = new(AssignedPortsOnly);
        List<IContainer> built = [];

        IContainer handedOver = await ContainerStartup.BringUpAsync(
            () => Track(built, built.Count == 0 ? StandIn.FailingWith(BindCollision("127.0.0.1:54321")) : StandIn.Starting()),
            started => Task.FromResult(started),
            host,
            CancellationToken.None);

        Assert.Equal(2, built.Count);
        Assert.Same(built[1], handedOver);
        Assert.True(StandIn.Of(handedOver).Started);
    }

    [Fact]
    public async Task EveryContainerWhoseStartCollided_IsRemoved_AndTheOneHandedOverIsNot()
    {
        Host host = new(AssignedPortsOnly);
        List<IContainer> built = [];

        IContainer handedOver = await ContainerStartup.BringUpAsync(
            () => Track(built, built.Count < 2 ? StandIn.FailingWith(BindCollision("127.0.0.1:5000" + built.Count)) : StandIn.Starting()),
            started => Task.FromResult(started),
            host,
            CancellationToken.None);

        Assert.Equal([built[0], built[1]], host.Removed);
        Assert.DoesNotContain(handedOver, host.Removed);
    }

    [Fact]
    public async Task EachRebuild_IsReportedOnce_NamingTheCollidingAddress()
    {
        Host host = new(AssignedPortsOnly);
        List<IContainer> built = [];

        await ContainerStartup.BringUpAsync(
            () => Track(built, built.Count < 2 ? StandIn.FailingWith(BindCollision("127.0.0.1:5000" + built.Count)) : StandIn.Starting()),
            started => Task.FromResult(started),
            host,
            CancellationToken.None);

        Assert.Equal(["127.0.0.1:50000 attempt 1", "127.0.0.1:50001 attempt 2"], host.Reported);
    }

    [Fact]
    public async Task ACollisionTheCallersOwnStartWrapped_IsStillRebuilt_AndOtherWrappedFailuresKeepTheCallersWords()
    {
        Host host = new(AssignedPortsOnly);
        List<IContainer> built = [];
        static async Task NamedStartAsync(IContainer container, CancellationToken token)
        {
            try
            {
                await container.StartAsync(token);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException($"The container for API 'orders' did not start.", exception);
            }
        }

        IContainer handedOver = await ContainerStartup.BringUpAsync(
            () => Track(built, built.Count == 0 ? StandIn.FailingWith(BindCollision("127.0.0.1:54321")) : StandIn.Starting()),
            NamedStartAsync,
            started => Task.FromResult(started),
            host,
            CancellationToken.None);

        Assert.Same(built[1], handedOver);

        InvalidOperationException named = await Assert.ThrowsAsync<InvalidOperationException>(() => ContainerStartup.BringUpAsync(
            () => StandIn.FailingWith(new InvalidOperationException("exec format error")),
            NamedStartAsync,
            started => Task.FromResult(started),
            host,
            CancellationToken.None));

        Assert.Equal("The container for API 'orders' did not start.", named.Message);
    }

    [Fact]
    public async Task AFailureThatIsNotABindCollision_IsNotRetried_AndPropagatesUnchanged()
    {
        Host host = new(AssignedPortsOnly);
        InvalidOperationException failure = new("No such image: example/missing:1.0");
        List<IContainer> built = [];

        InvalidOperationException reported = await Assert.ThrowsAsync<InvalidOperationException>(() => ContainerStartup.BringUpAsync(
            () => Track(built, StandIn.FailingWith(failure)),
            started => Task.FromResult(started),
            host,
            CancellationToken.None));

        Assert.Same(failure, reported);
        Assert.Single(built);
        Assert.Equal([built[0]], host.Removed);
    }

    [Fact]
    public async Task ACollisionOnAPortRequestedByNumber_IsAConfigurationError_AndIsNotRetried()
    {
        Host host = new("""{"1433/tcp":[{"HostIp":"127.0.0.1","HostPort":"14330"}],"80/tcp":[{"HostIp":"127.0.0.1","HostPort":""}]}""");
        Exception failure = BindCollision("127.0.0.1:14330");
        List<IContainer> built = [];

        Exception reported = await Assert.ThrowsAnyAsync<Exception>(() => ContainerStartup.BringUpAsync(
            () => Track(built, StandIn.FailingWith(failure)),
            started => Task.FromResult(started),
            host,
            CancellationToken.None));

        Assert.Same(failure, reported);
        Assert.Single(built);
        Assert.Equal([built[0]], host.Removed);
    }

    [Fact]
    public async Task ACollisionOnAContainerThatCannotBeInspected_IsNotRetried()
    {
        Host host = new(portBindings: null);
        Exception failure = BindCollision("127.0.0.1:54321");
        List<IContainer> built = [];

        Exception reported = await Assert.ThrowsAnyAsync<Exception>(() => ContainerStartup.BringUpAsync(
            () => Track(built, StandIn.FailingWith(failure)),
            started => Task.FromResult(started),
            host,
            CancellationToken.None));

        Assert.Same(failure, reported);
        Assert.Single(built);
    }

    [Fact]
    public async Task WhenEveryAttemptCollides_TheStartFailsNamingTheCollidingAddress_AfterTheMaximumNumberOfAttempts()
    {
        Host host = new(AssignedPortsOnly);
        List<IContainer> built = [];
        Exception last = BindCollision("127.0.0.1:54325");

        HostPortCollisionException reported = await Assert.ThrowsAsync<HostPortCollisionException>(() => ContainerStartup.BringUpAsync(
            () => Track(built, StandIn.FailingWith(built.Count == ContainerStartup.MaxStartAttempts - 1 ? last : BindCollision("127.0.0.1:5432" + built.Count))),
            started => Task.FromResult(started),
            host,
            CancellationToken.None));

        Assert.Equal(ContainerStartup.MaxStartAttempts, built.Count);
        Assert.Equal(ContainerStartup.MaxStartAttempts, reported.Attempts);
        Assert.Equal("127.0.0.1", reported.Address);
        Assert.Equal(54325, reported.Port);
        Assert.Contains("127.0.0.1:54325", reported.Message);
        Assert.Same(last, reported.InnerException);
        Assert.Equal(built, host.Removed);
    }

    [Fact]
    public async Task AFailureAfterTheContainerStarted_IsNotRetried_AndTheContainerIsRemoved()
    {
        Host host = new(AssignedPortsOnly);
        TimeoutException failure = new("the readiness probe never answered");
        List<IContainer> built = [];

        TimeoutException reported = await Assert.ThrowsAsync<TimeoutException>(() => ContainerStartup.BringUpAsync<IContainer, IContainer>(
            () => Track(built, StandIn.Starting()),
            _ => throw failure,
            host,
            CancellationToken.None));

        Assert.Same(failure, reported);
        Assert.Single(built);
        Assert.Equal([built[0]], host.Removed);
    }

    [Fact]
    public async Task ACancelledSetup_IsNotStartedAgain()
    {
        using CancellationTokenSource setup = new();
        Host host = new(AssignedPortsOnly) { OnReport = setup.Cancel };
        List<IContainer> built = [];

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ContainerStartup.BringUpAsync(
            () => Track(built, built.Count == 0 ? StandIn.FailingWith(BindCollision("127.0.0.1:54321")) : StandIn.Starting()),
            started => Task.FromResult(started),
            host,
            setup.Token));

        Assert.False(StandIn.Of(built[^1]).Started, "A container was started after the setup was cancelled.");
        Assert.Equal(built, host.Removed);
    }

    [Theory]
    [InlineData("Error starting userland proxy: listen tcp4 127.0.0.1:54321: bind: address already in use", "127.0.0.1", 54321)]
    [InlineData("Error starting userland proxy: listen tcp 0.0.0.0:61000: bind: address already in use", "0.0.0.0", 61000)]
    [InlineData("Error starting userland proxy: listen tcp6 [::1]:49200: bind: address already in use", "[::1]", 49200)]
    [InlineData("ports are not available: exposing port TCP 127.0.0.1:63552 -> 127.0.0.1:0: listen tcp4 127.0.0.1:63552: bind: Only one usage of each socket address (protocol/network address/port) is normally permitted.", "127.0.0.1", 63552)]
    public void TheDaemonsBindCollision_IsRecognised_WithTheAddressItNames(string message, string address, int port)
    {
        HostPortCollision? collision = HostPortCollision.Find(new InvalidOperationException(message));

        Assert.NotNull(collision);
        Assert.Equal(address, collision.Address);
        Assert.Equal(port, collision.Port);
    }

    [Theory]
    [InlineData("Bind for 0.0.0.0:8080 failed: port is already allocated")]
    [InlineData("listen tcp4 127.0.0.1:54321: bind: An attempt was made to access a socket in a way forbidden by its access permissions.")]
    [InlineData("No such image: example/missing:1.0")]
    public void OtherStartFailures_AreNotTakenForABindCollision(string message)
    {
        Assert.Null(HostPortCollision.Find(new InvalidOperationException(message)));
    }

    [Theory]
    [InlineData("""{"80/tcp":[{"HostIp":"127.0.0.1","HostPort":""}]}""", "CollisionOnAssignedPort")]
    [InlineData("""{"80/tcp":[{"HostIp":"127.0.0.1","HostPort":"0"}]}""", "CollisionOnAssignedPort")]
    [InlineData("""{"80/tcp":[{"HostIp":"127.0.0.1","HostPort":"54321"}]}""", "CollisionOnFixedPort")]
    [InlineData("""{"80/tcp":[{"HostIp":"127.0.0.1","HostPort":"54300-54400"}]}""", "CollisionOnFixedPort")]
    [InlineData("""{"80/tcp":[{"HostIp":"127.0.0.1","HostPort":"8080"}]}""", "Unclassified")]
    [InlineData("""{"80/tcp":[{"HostIp":"127.0.0.1","HostPort":"eighty"}],"81/tcp":[{"HostIp":"","HostPort":""}]}""", "Unclassified")]
    [InlineData("null", "Unclassified")]
    [InlineData("not json", "Unclassified")]
    public void ACollisionIsRetriedOnlyWhenTheContainerLeftThatPortToDocker(string portBindings, string expected)
    {
        HostPortCollision collision = new("127.0.0.1", 54321);

        Assert.Equal(Enum.Parse<StartFailureKind>(expected), RequestedHostPorts.Parse(portBindings)?.Classify(collision) ?? StartFailureKind.Unclassified);
    }

    [Fact]
    public void ABindCollisionWrappedByTheClientLibrary_IsStillRecognised()
    {
        Exception wrapped = new AggregateException(new InvalidOperationException("start failed", BindCollision("127.0.0.1:54321")));

        Assert.Equal(54321, HostPortCollision.Find(wrapped)?.Port);
    }

    private static IContainer Track(List<IContainer> built, IContainer container)
    {
        built.Add(container);
        return container;
    }

    private sealed class Host(string? portBindings) : IContainerStartHost
    {
        public List<IContainer> Removed { get; } = [];

        public List<string> Reported { get; } = [];

        public Action? OnReport { get; init; }

        public Task<string?> ReadPortBindingsAsync(IContainer container, CancellationToken cancellationToken)
            => Task.FromResult(portBindings);

        public Task RemoveAsync(IContainer container)
        {
            Removed.Add(container);
            return Task.CompletedTask;
        }

        public void ReportRebuild(HostPortCollision collision, int attempt, int maxAttempts)
        {
            Reported.Add($"{collision.Endpoint} attempt {attempt}");
            OnReport?.Invoke();
        }
    }

    public class StandIn : DispatchProxy
    {
        private Exception? startFailure;

        public bool Started { get; private set; }

        public string Id { get; } = $"tf-stand-in-{Guid.NewGuid():N}";

        public static IContainer Starting() => Create<IContainer, StandIn>();

        public static StandIn Of(IContainer container) => (StandIn)(object)container;

        public static IContainer FailingWith(Exception failure)
        {
            IContainer container = Starting();
            Of(container).startFailure = failure;
            return container;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case "get_Id":
                    return Id;
                case nameof(IContainer.StartAsync):
                    return StartAsync((CancellationToken)args![0]!);
                case nameof(IAsyncDisposable.DisposeAsync):
                    return ValueTask.CompletedTask;
                default:
                    throw new NotSupportedException(targetMethod?.Name);
            }
        }

        private Task StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (startFailure is not null)
                return Task.FromException(startFailure);

            Started = true;
            return Task.CompletedTask;
        }
    }
}
