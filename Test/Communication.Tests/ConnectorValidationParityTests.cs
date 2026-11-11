using Communication.Network.RUDP;
using Communication.Network.TCP;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// Connector argument validation is identical across stacks: a null host throws
/// <c>ArgumentNullException("host")</c> instead of returning a quiet <c>false</c> (TCP returned false
/// through 2.x; unified 2026-09-13). Both connectors also check the token before the host, so the two
/// stacks cannot drift into "which check wins" differences for callers that pass both.
/// </summary>
public class ConnectorValidationParityTests
{
    public static TheoryData<string> Stacks => new() { "tcp", "rudp" };

    /// <summary>One connect attempt per call on a fresh connector, so no attempt state is shared.</summary>
    private static Func<Task> ConnectWithNullHost(string stack, CancellationToken cancellationToken)
        => stack == "tcp"
            ? () => new TcpConnector().ConnectAsync(null!, 9, cancellationToken: cancellationToken)
            : () => new RudpConnector().ConnectAsync(null!, 9, cancellationToken: cancellationToken);

    [Theory]
    [MemberData(nameof(Stacks))]
    public async Task NullHost_ThrowsArgumentNullException_NamingHost(string stack)
    {
        ArgumentNullException thrown = await Assert.ThrowsAsync<ArgumentNullException>(ConnectWithNullHost(stack, CancellationToken.None));
        Assert.Equal("host", thrown.ParamName);
    }

    /// <summary>
    /// An already-canceled token beats the null host on <b>both</b> stacks — the parity half that the two
    /// per-stack throw tests cannot show: identical validation order, not merely identical exception types.
    /// </summary>
    [Theory]
    [MemberData(nameof(Stacks))]
    public async Task CanceledToken_WinsOverNullHost_OnBothStacks(string stack)
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(ConnectWithNullHost(stack, cts.Token));
    }
}
