using System.Reflection;
using Communication.Network.RUDP;
using Communication.Shared.Channels;
using Xunit;

namespace Communication.Tests;

/// <summary>
/// COM-ARCH-015: the per-method instances (<see cref="RudpSendOptions.ReliableOrdered"/> and friends) are handed to
/// every caller in the process, so a public setter on the inherited options let one caller retune them for every
/// session. <see cref="SendOptions.Priority"/>/<see cref="SendOptions.Category"/> are <c>init</c>-only instead, which
/// is what makes "immutable, shared per-method instances" true rather than a doc comment.
/// </summary>
public class RudpSendOptionsTests
{
    [Fact]
    public void InheritedQueueOptions_AreInitOnly_SoTheSharedInstancesCannotBeRetuned()
    {
        foreach (string name in new[] { nameof(SendOptions.Priority), nameof(SendOptions.Category) })
        {
            MethodInfo accessor = typeof(SendOptions).GetProperty(name)!.GetSetMethod(nonPublic: false)!;
            Assert.Contains(
                accessor.ReturnParameter.GetRequiredCustomModifiers(),
                modifier => modifier.Name == "IsExternalInit");
        }

        // A caller's own options keep their values; the shared instance keeps the defaults.
        var tuned = new RudpSendOptions(RudpDeliveryMethod.Unreliable) { Priority = 3, Category = "bulk" };
        Assert.Equal(3, tuned.Priority);
        Assert.Equal("bulk", tuned.Category);
        Assert.Equal(0, RudpSendOptions.Unreliable.Priority);
        Assert.Null(RudpSendOptions.Unreliable.Category);
        Assert.NotSame(RudpSendOptions.Unreliable, RudpSendOptions.ReliableOrdered);
    }
}
