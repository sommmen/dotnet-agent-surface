using System.Net;
using System.Net.Sockets;
using RabbitMQ.Client;

namespace DotNetAgentSurface.Cap.RabbitMq.Tests.Integration;

/// <summary>
/// The probe opens a real AMQP connection. The refused-connection and no-secret-leak cases need no broker; the credentials
/// and virtual-host cases are opt-in through <c>DOTNETAGENTSURFACE_CAP_RABBITMQ_URI</c> like the rest of this project.
/// </summary>
public sealed class CapRabbitMqProbeTests
{
    [Fact]
    public async Task A_closed_port_is_reported_without_the_user_or_password()
    {
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        var factory = new ConnectionFactory { Uri = new Uri($"amqp://probe-user:probe-secret@127.0.0.1:{port}/probe-vhost") };

        var reason = await CapRabbitMqProbeExtensions.ProbeAsync(factory, TestContext.Current.CancellationToken);

        Assert.NotNull(reason);
        Assert.Contains($"127.0.0.1:{port}", reason);
        Assert.DoesNotContain("probe-user", reason);
        Assert.DoesNotContain("probe-secret", reason);
        Assert.DoesNotContain("probe-vhost", reason);
    }

    [Fact]
    public void UseRabbitMqProbe_installs_a_deep_probe_and_keeps_the_options_fluent()
    {
        var options = new CapPublisherRuntimeOptions();

        var returned = options.UseRabbitMqProbe(new Uri("amqp://guest:guest@localhost:5672/"));

        Assert.Same(options, returned);
        Assert.NotNull(options.ProbeAsync);
    }

    [Fact]
    public async Task A_listener_that_never_speaks_AMQP_is_bounded_by_the_probe_timeout()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var port = ((IPEndPoint)silent.LocalEndpoint).Port;
        var options = new CapPublisherRuntimeOptions { ProbeTimeout = TimeSpan.FromMilliseconds(500) }
            .UseRabbitMqProbe(new Uri($"amqp://guest:guest@127.0.0.1:{port}/"));
        using var cancellation = new CancellationTokenSource(options.ProbeTimeout);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => options.ProbeAsync!(cancellation.Token));
    }

    [Fact]
    public async Task Wrong_credentials_are_reported_before_publishing()
    {
        var brokerUri = new UriBuilder(RequireBrokerUri()) { Password = $"wrong-{Guid.NewGuid():N}" }.Uri;

        var reason = await CapRabbitMqProbeExtensions.ProbeAsync(new ConnectionFactory { Uri = brokerUri }, TestContext.Current.CancellationToken);

        Assert.Contains("refused the credentials", reason);
        Assert.DoesNotContain(Uri.UnescapeDataString(brokerUri.UserInfo), reason);
    }

    [Fact]
    public async Task A_missing_virtual_host_is_reported_before_publishing()
    {
        var vhost = $"no-such-vhost-{Guid.NewGuid():N}";
        var brokerUri = new UriBuilder(RequireBrokerUri()) { Path = "/" + vhost }.Uri;

        var reason = await CapRabbitMqProbeExtensions.ProbeAsync(new ConnectionFactory { Uri = brokerUri }, TestContext.Current.CancellationToken);

        Assert.Contains(vhost, reason);
        Assert.Contains("virtual host", reason);
    }

    [Fact]
    public async Task A_good_broker_passes_the_probe()
    {
        var reason = await CapRabbitMqProbeExtensions.ProbeAsync(new ConnectionFactory { Uri = RequireBrokerUri() }, TestContext.Current.CancellationToken);

        Assert.Null(reason);
    }

    private static Uri RequireBrokerUri()
    {
        var uri = Environment.GetEnvironmentVariable(CapRabbitMqCompatibilityTests.UriEnvironmentVariable);
        Assert.SkipWhen(
            string.IsNullOrWhiteSpace(uri),
            $"Set {CapRabbitMqCompatibilityTests.UriEnvironmentVariable} to an AMQP URI to run the opt-in CAP RabbitMQ suite.");
        return new Uri(uri);
    }
}
