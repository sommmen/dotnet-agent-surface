using System.Net.Sockets;
using DotNetAgentSurface.Cap;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace DotNetAgentSurface.Cap.RabbitMq;

/// <summary>Adds an AMQP-level probe to the CAP publisher runtime.</summary>
public static class CapRabbitMqProbeExtensions
{
    /// <summary>
    /// Probes the broker at <paramref name="amqpUri"/> with a real AMQP connection (handshake, credentials and virtual host)
    /// before the first publish, so wrong credentials or a missing virtual host are reported as a skipped publish with a
    /// one-line reason instead of a send that fails later. The whole probe is bounded by
    /// <see cref="CapPublisherRuntimeOptions.ProbeTimeout"/>. The reason names the host and virtual host but never the user,
    /// the password or the full URI. The cheap TCP check (<see cref="CapPublisherRuntimeOptions.ProbeEndpoint"/>) stays the default.
    /// </summary>
    /// <param name="options">The publisher runtime options.</param>
    /// <param name="amqpUri">An <c>amqp://</c> or <c>amqps://</c> URI that carries the credentials and virtual host.</param>
    public static CapPublisherRuntimeOptions UseRabbitMqProbe(this CapPublisherRuntimeOptions options, Uri amqpUri)
    {
        ArgumentNullException.ThrowIfNull(amqpUri);
        return options.UseRabbitMqProbe(new ConnectionFactory { Uri = amqpUri });
    }

    /// <summary>Probes the broker described by <paramref name="factory"/>; see <see cref="UseRabbitMqProbe(CapPublisherRuntimeOptions, Uri)"/>.</summary>
    /// <param name="options">The publisher runtime options.</param>
    /// <param name="factory">The connection factory; it is only used to open and close one probe connection.</param>
    public static CapPublisherRuntimeOptions UseRabbitMqProbe(this CapPublisherRuntimeOptions options, ConnectionFactory factory)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(factory);

        options.ProbeAsync = cancellationToken => ProbeAsync(factory, cancellationToken);
        return options;
    }

    internal static async Task<string?> ProbeAsync(ConnectionFactory factory, CancellationToken cancellationToken)
    {
        var broker = $"the broker at {factory.Endpoint.HostName}:{(factory.Endpoint.Port > 0 ? factory.Endpoint.Port : factory.Ssl.Enabled ? 5671 : 5672)}";
        try
        {
            await using var connection = await factory.CreateConnectionAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Describe(exception, broker, factory.VirtualHost);
        }
    }

    private static string Describe(Exception exception, string broker, string virtualHost)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            switch (current)
            {
                case AuthenticationFailureException:
                    return $"{broker} refused the credentials";
                case OperationInterruptedException { ShutdownReason.ReplyCode: 530 or 402 }:
                    return $"{broker} refused virtual host '{virtualHost}' (it does not exist or the user may not use it)";
                case System.Security.Authentication.AuthenticationException:
                    return $"{broker} failed the TLS handshake";
                case SocketException { SocketErrorCode: SocketError.ConnectionRefused }:
                    return $"{broker} refused the connection";
                case SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain }:
                    return $"the host name of {broker} could not be resolved";
            }
        }

        return $"{broker} could not be connected through AMQP ({exception.GetType().Name})";
    }
}
