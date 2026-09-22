using Communication.Shared.Channels;

namespace Communication.Network.RUDP;

/// <summary>
/// Send options for RUDP. Derives from <see cref="SendOptions"/>, so
/// <c>SendAsync(message, options)</c> can specify a different delivery method per message.
/// </summary>
/// <remarks>
/// Immutable, with shared per-method instances (<see cref="ReliableOrdered"/> etc.) so the
/// send path allocates no options. The default is <see cref="RudpDeliveryMethod.ReliableOrdered"/>.
/// </remarks>
public sealed class RudpSendOptions : SendOptions
{
    /// <param name="deliveryMethod">The delivery method for this message.</param>
    public RudpSendOptions(RudpDeliveryMethod deliveryMethod)
    {
        DeliveryMethod = deliveryMethod;
    }

    /// <summary>The packet delivery method for this message.</summary>
    public RudpDeliveryMethod DeliveryMethod { get; }

    /// <summary>Shared instance for <see cref="RudpDeliveryMethod.ReliableOrdered"/>.</summary>
    public static RudpSendOptions ReliableOrdered { get; } = new(RudpDeliveryMethod.ReliableOrdered);

    /// <summary>Shared instance for <see cref="RudpDeliveryMethod.ReliableUnordered"/>.</summary>
    public static RudpSendOptions ReliableUnordered { get; } = new(RudpDeliveryMethod.ReliableUnordered);

    /// <summary>Shared instance for <see cref="RudpDeliveryMethod.Sequenced"/>.</summary>
    public static RudpSendOptions Sequenced { get; } = new(RudpDeliveryMethod.Sequenced);

    /// <summary>Shared instance for <see cref="RudpDeliveryMethod.ReliableSequenced"/>.</summary>
    public static RudpSendOptions ReliableSequenced { get; } = new(RudpDeliveryMethod.ReliableSequenced);

    /// <summary>Shared instance for <see cref="RudpDeliveryMethod.Unreliable"/>.</summary>
    public static RudpSendOptions Unreliable { get; } = new(RudpDeliveryMethod.Unreliable);
}
