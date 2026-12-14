using DotNetAgentSurface.Cap;
using DotNetAgentSurface.Cap.RabbitMq;

namespace DotNetAgentSurface.Samples.Commands;

internal static class CapRabbitMqProbeCommand
{
    private const string DefaultUri = "amqp://guest:guest@127.0.0.1:5672/";

    public static async Task<int> RunAsync(string[] args)
    {
        var uri = DefaultUri;
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] != "--uri" || i + 1 >= args.Length)
            {
                throw new UsageException($"Unknown or incomplete option '{args[i]}'.");
            }

            uri = args[++i];
        }

        if (!Uri.TryCreate(uri, UriKind.Absolute, out var amqpUri))
        {
            throw new UsageException("The --uri value is not an absolute AMQP URI.");
        }

        var options = new CapPublisherRuntimeOptions().UseRabbitMqProbe(amqpUri);
        using var timeout = new CancellationTokenSource(options.ProbeTimeout);
        string? reason;
        try
        {
            reason = await options.ProbeAsync!(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            reason = $"the broker did not answer within {options.ProbeTimeout.TotalSeconds:0.#} seconds";
        }

        Console.Out.WriteLine(reason is null
            ? "The broker accepted the AMQP handshake, credentials and virtual host."
            : $"Publishing would be skipped: {reason}.");
        return 0;
    }
}