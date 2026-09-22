using System;
using System.Buffers;

namespace Communication.Shared.Messages;

/// <summary>
/// Message ↔ bytes converter. The app (or a serialization project, e.g. DS_MessageProtocol)
/// supplies the implementation.
/// </summary>
public interface IMessageConverter
{
    /// <summary>Serializes a message into <paramref name="writer"/>. Returns no result array — avoids heap allocation on send.</summary>
    void Serialize(object message, IBufferWriter<byte> writer);

    /// <summary>Deserializes a frame/received payload into a message. The span is valid only for the duration of the call.</summary>
    object Deserialize(ReadOnlySpan<byte> message);
}
