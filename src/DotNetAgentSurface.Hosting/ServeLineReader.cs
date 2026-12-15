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
    internal readonly record struct Item(string? Line, bool IsOversize)
    {
        internal bool IsEnd => Line is null && !IsOversize;
    }

    internal ValueTask<Item> ReadAsync(CancellationToken cancellationToken) => _channel.Reader.ReadAsync(cancellationToken);

    public void Dispose()
    {
        _stop.Cancel();
        _channel.Writer.TryComplete();
    }

    private void Pump(TextReader input)
    {
        var buffer = new char[4096];
        var line = new LineBuffer();
        try
        {
            int read;
            while ((read = ReadChunk(input, buffer)) > 0)
            {
                for (var index = 0; index < read; index++)
                {
                    if (line.Append(buffer[index]) is { } completed)
                    {
                        Emit(completed);
                    }
                }
            }

            if (line.Flush() is { } last)
            {
                Emit(last);
            }

            Emit(new Item(null, false));
        }
        catch (Exception exception) when (exception is ChannelClosedException or OperationCanceledException)
        {
        }
        finally
        {
            _channel.Writer.TryComplete();
        }
    }

    private sealed class LineBuffer
    {
        private readonly StringBuilder _line = new();
        private bool _oversize;

        internal Item? Append(char character)
        {
            if (character == '\n')
            {
                var item = _oversize ? new Item(null, true) : new Item(_line.ToString().TrimEnd('\r'), false);
                _line.Clear();
                _oversize = false;
                return item;
            }

            if (!_oversize)
            {
                _line.Append(character);
                if (_line.Length > MaxLineLength)
                {
                    _oversize = true;
                    _line.Clear();
                }
            }

            return null;
        }

        internal Item? Flush()
        {
            if (_oversize)
            {
                return new Item(null, true);
            }

            return _line.Length > 0 ? new Item(_line.ToString(), false) : null;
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
