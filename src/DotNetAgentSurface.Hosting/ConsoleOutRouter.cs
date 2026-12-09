using System.Text;

namespace DotNetAgentSurface.Hosting;

/// <summary>
/// A <see cref="Console.Out"/> replacement that sends writes to a per-async-flow target while one is set and to the
/// writer it replaced otherwise, so concurrent CLI commands never swap the process-wide console writer.
/// </summary>
internal sealed class ConsoleOutRouter : TextWriter
{
    private static readonly Lock InstallLock = new();
    private static ConsoleOutRouter? _installed;
    private static TextWriter? _installedOut;
    private readonly TextWriter _fallback;
    private readonly AsyncLocal<TextWriter?> _target = new();

    private ConsoleOutRouter(TextWriter fallback) => _fallback = TextWriter.Synchronized(fallback);

    public override Encoding Encoding => Current.Encoding;

    public override IFormatProvider FormatProvider => Current.FormatProvider;

    private TextWriter Current => _target.Value ?? _fallback;

    /// <summary>Installs a router as <see cref="Console.Out"/> unless one is already installed, and returns it.</summary>
    public static ConsoleOutRouter EnsureInstalled()
    {
        lock (InstallLock)
        {
            if (_installed is not null && ReferenceEquals(Console.Out, _installedOut))
            {
                return _installed;
            }

            var router = new ConsoleOutRouter(Console.Out);
            Console.SetOut(router);
            // Console.SetOut wraps the router in a synchronized writer, so the router is recognised by that wrapper.
            _installedOut = Console.Out;
            _installed = router;
            return router;
        }
    }

    /// <summary>Routes writes from the current async flow, and flows started from it, to <paramref name="target"/>.</summary>
    public void SetTarget(TextWriter? target) => _target.Value = target is null ? null : TextWriter.Synchronized(target);

    public override void Write(char value) => Current.Write(value);

    public override void Write(string? value) => Current.Write(value);

    public override void Write(char[] buffer, int index, int count) => Current.Write(buffer, index, count);

    public override void Write(ReadOnlySpan<char> buffer) => Current.Write(buffer);

    public override void WriteLine() => Current.WriteLine();

    public override void WriteLine(string? value) => Current.WriteLine(value);

    public override void WriteLine(ReadOnlySpan<char> buffer) => Current.WriteLine(buffer);

    public override void Flush() => Current.Flush();

    public override Task FlushAsync() => Current.FlushAsync();

    public override Task WriteAsync(char value) => Current.WriteAsync(value);

    public override Task WriteAsync(string? value) => Current.WriteAsync(value);

    public override Task WriteAsync(char[] buffer, int index, int count) => Current.WriteAsync(buffer, index, count);

    public override Task WriteLineAsync() => Current.WriteLineAsync();

    public override Task WriteLineAsync(char value) => Current.WriteLineAsync(value);

    public override Task WriteLineAsync(string? value) => Current.WriteLineAsync(value);

    public override Task WriteLineAsync(char[] buffer, int index, int count) => Current.WriteLineAsync(buffer, index, count);
}
