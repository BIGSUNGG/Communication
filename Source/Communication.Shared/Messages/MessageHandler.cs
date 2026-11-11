using System;

using Communication.Shared.Sessions;

namespace Communication.Shared.Messages;

/// <summary>
/// Type-registration based receive dispatcher. Register per-type <see cref="Action{T}"/>s via
/// <c>RegisterMessageType</c>/<see cref="Register{T}"/>; <see cref="HandleMessage"/> routes
/// incoming messages. The registration table is thread-safe — late registration during
/// dispatch is race-free. With no exact type match, the message routes to the most specific
/// registered base type (class inheritance or interface); only when no handler matches at all
/// is the message skipped with a Trace. Handler exceptions are traced and swallowed — they
/// never kill the receive loop.
/// </summary>
public abstract class MessageHandler : IMessageHandler
{
    // Unregistered-type warnings are logged once per type: a peer can flood unknown types and an
    // unthrottled warning per message becomes unbounded log/IO growth (R29).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Type, byte> _warnedTypes = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Action<object>> _handlers = new();

    /// <summary>The session this handler serves.</summary>
    protected ISession Session { get; }

    protected MessageHandler(ISession session)
    {
        Session = session ?? throw new ArgumentNullException(nameof(session));
    }

    /// <summary>Registers a type → handler mapping. Re-registering the same type overwrites.</summary>
    protected void RegisterMessageType(Type messageType, Action<object> handler)
    {
        if (messageType is null) throw new ArgumentNullException(nameof(messageType));
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        _handlers[messageType] = handler;
    }

    /// <summary>Registers a type → handler mapping (generic).</summary>
    protected void Register<T>(Action<T> handler)
    {
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        RegisterMessageType(typeof(T), message => handler((T)message));
    }

    public void HandleMessage(object message)
    {
        if (message is null)
        {
            return;
        }

        Type messageType = message.GetType();
        if (_handlers.TryGetValue(messageType, out Action<object>? exact))
        {
            InvokeHandler(exact, message);
            return;
        }

        // No exact-type registration — route to the most specific registered base type
        // (inheritance or interface). Skipping an unmatched message silently loses it, so as
        // long as any handler matches, the message is not dropped. When a converter uses
        // polymorphic serialization, derived types arrive and this routing is the only receive
        // path if only the base type was registered. Assumes few registrations — linear scan
        // per miss. Ties (interface/class crossing) go to whichever was found first.
        Type? bestKey = null;
        foreach (KeyValuePair<Type, Action<object>> pair in _handlers)
        {
            if (!pair.Key.IsAssignableFrom(messageType))
            {
                continue;
            }

            // A more specific (derived) registered type wins — replace best when best is a base of pair.Key.
            if (bestKey is { } best && best.IsAssignableFrom(pair.Key))
            {
                bestKey = pair.Key;
            }
            else if (bestKey is null)
            {
                bestKey = pair.Key;
            }
        }

        if (bestKey is not null)
        {
            InvokeHandler(_handlers[bestKey], message);
            return;
        }

        // Warn once per type: a peer can flood unregistered types, and an unthrottled warning per
        // message turns that into unbounded log/IO growth (R29).
        if (_warnedTypes.TryAdd(messageType, 0))
        {
            System.Diagnostics.Trace.TraceWarning($"Unregistered message type {messageType.Name} — skipping (further occurrences are not logged)");
        }
    }

    private static void InvokeHandler(Action<object> handler, object message)
    {
        try
        {
            handler(message);
        }
        catch (Exception e)
        {
            System.Diagnostics.Trace.TraceError($"Handler exception ({message.GetType().Name}) — isolated, continuing: {e}");
        }
    }
}
