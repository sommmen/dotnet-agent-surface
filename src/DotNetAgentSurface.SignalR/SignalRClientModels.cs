using System.Text.Json;

namespace DotNetAgentSurface.SignalR;

/// <summary>A caller event the hub raised on the invoking connection while a call was running.</summary>
/// <param name="Name">The client method name the hub invoked.</param>
/// <param name="Arguments">The arguments of that invocation, as JSON.</param>
public sealed record SignalRCallerEvent(string Name, IReadOnlyList<JsonElement> Arguments);

/// <summary>The outcome of calling a registered hub method.</summary>
/// <typeparam name="TResult">The hub method's return type.</typeparam>
/// <param name="Hub">The registered hub name.</param>
/// <param name="Method">The hub method that was invoked.</param>
/// <param name="Result">The value the hub method returned.</param>
/// <param name="Events">The caller events registered for capture, in arrival order; empty when none arrived.</param>
/// <param name="EventsTruncated"><see langword="true"/> when more events arrived than the configured capture limit.</param>
public sealed record SignalRClientInvocationResult<TResult>(
    string Hub,
    string Method,
    TResult? Result,
    IReadOnlyList<SignalRCallerEvent> Events,
    bool EventsTruncated);

/// <summary>Why collecting a hub stream stopped.</summary>
public enum SignalRStreamEnd
{
    /// <summary>The hub completed the stream.</summary>
    Completed,

    /// <summary>The configured item limit was reached and the stream was cancelled.</summary>
    ItemLimit,

    /// <summary>The configured time limit elapsed and the stream was cancelled.</summary>
    TimeLimit
}

/// <summary>The items collected from a registered hub stream method.</summary>
/// <typeparam name="TItem">The stream item type.</typeparam>
/// <param name="Hub">The registered hub name.</param>
/// <param name="Method">The hub method that was streamed.</param>
/// <param name="Items">The items received, in arrival order.</param>
/// <param name="End">Why collection stopped.</param>
public sealed record SignalRClientStreamResult<TItem>(
    string Hub,
    string Method,
    IReadOnlyList<TItem> Items,
    SignalRStreamEnd End);
