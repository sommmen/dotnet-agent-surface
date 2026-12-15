using System.Text;
using System.Threading.Channels;

namespace DotNetAgentSurface.Hosting;

/// <summary>
/// Reads bounded lines on a dedicated background thread, so a caller can stop waiting (for example on idle timeout)
/// while the underlying read stays blocked on an open pipe.
/// </summary>
internal sealed class ServeLineReader : IDisposable
{
    internal const int MaxLineLength = 1 << 20;

    private readonly Channel<Item> _channel = Channel.CreateBounded<Item>(16);
    private readonly CancellationTokenSource _stop = new();

    internal ServeLineReader(TextReader input)
    {
        new Thread(() => Pump(input)) { IsBackground = true, Name = "das-serve-stdin" }.Start();
    }

    /// <summary>One line, an oversized line that was drained, or the end of the input when <see cref="Line"/> is null and <see cref="IsOversize"/> is false.</summary>
    internal readonly record struct Item(string? Line, bool IsOversize);

    internal ValueTask<Item> ReadAsync(CancellationToken cancellationToken) => _channel.Reader.ReadAsync(cancellationToken);

    public void Dispose()
    {
        _stop.Cancel();
        _channel.Writer.TryComplete();
    }

    private void Pump(TextReader input)
    {
        var buffer = new char[4096];
        var line = new StringBuilder();
        var oversize = false;
        try
        {
            while (true)
            {
                var read = ReadChunk(input, buffer);
                if (read == 0)
                {
                    if (oversize || line.Length > 0)
                    {
                        Emit(oversize ? new Item(null, true) : new Item(line.ToString(), false));
                    }

                    Emit(new Item(null, false));
                    return;
                }

                for (var index = 0; index < read; index++)
                {
                    var character = buffer[index];
                    if (character == '\n')
                    {
                        Emit(oversize ? new Item(null, true) : new Item(line.ToString().TrimEnd('\r'), false));
                        line.Clear();
                        oversize = false;
                    }
                    else if (!oversize)
                    {
                        line.Append(character);
                        if (line.Length > MaxLineLength)
                        {
                            oversize = true;
                            line.Clear();
                        }
                    }
                }
            }
        }
        catch (Exception exception) when (exception is ChannelClosedException or OperationCanceledException)
        {
        }
        finally
        {
            _channel.Writer.TryComplete();
        }
    }

    private static int ReadChunk(TextReader input, char[] buffer)
    {
        try
        {
            return input.Read(buffer, 0, buffer.Length);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            return 0;
        }
    }

    private void Emit(Item item) => _channel.Writer.WriteAsync(item, _stop.Token).AsTask().GetAwaiter().GetResult();
}
