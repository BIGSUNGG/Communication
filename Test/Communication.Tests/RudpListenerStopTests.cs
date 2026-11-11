using System.Net;
using Communication.Network.RUDP;
using Communication.Shared.Channels;
using Communication.Shared.Connection;
using Communication.Shared.Messages;
using Communication.Shared.Sessions;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// Whether stopping the listener (Stop/Dispose) notifies live server sessions of a local
/// shutdown — once the polling thread stops, NetManager events are never drained, so the host
/// must notify directly.
/// </summary>
[Collection("network-loopback")]
public class RudpListenerStopTests
{
    [Fact]
    public async Task ListenerStop_NotifiesLiveServerSessions_WithLocalReason()
    {
        using var listener = new RudpListener(IPAddress.Loopback, 0);

        RudpSession? serverSession = null;
        var serverDisconnected = new TaskCompletionSource<DisconnectReason>(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.Accepted += channel =>
        {
            serverSession = new RudpSession(channel, new StringConverter(), s =>
            {
                s.Disconnected += (_, e) => serverDisconnected.TrySetResult(e.Reason);
                return new CollectHandlerStub(s);
            });
        };
        listener.Start(new RudpTransportOptions { AllowInsecurePlaintextDefaults = true });
        int port = listener.LocalPort;

        var connector = new RudpConnector();
        Assert.True(await connector.ConnectAsync("127.0.0.1", port));
        using RudpSession clientSession = new(connector.Channel!, new StringConverter(), s => new CollectHandlerStub(s));

        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (serverSession is null && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.NotNull(serverSession);
        Assert.True(serverSession!.IsConnected());

        listener.Stop(); // host stopped — the server session must receive a Local notification

        DisconnectReason reason = await serverDisconnected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DisconnectReason.Local, reason);
        Assert.False(serverSession.IsConnected());
    }

    private sealed class CollectHandlerStub : MessageHandler
    {
        public CollectHandlerStub(ISession session)
            : base(session)
        {
        }
    }
}
