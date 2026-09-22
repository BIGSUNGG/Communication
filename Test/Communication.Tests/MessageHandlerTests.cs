using Communication.Shared.Messages;
using Communication.Shared.Sessions;
using Xunit;

namespace Communication.Tests;

public class MessageHandlerTests
{
    [Fact]
    public void HandleMessage_UnregisteredType_SkipsWithoutThrowing()
    {
        using var session = new UnattachedTestSession(new FakeByteChannel());
        var handler = new TestableMessageHandler(session);

        handler.HandleMessage("unregistered"); // unregistered — traced and skipped, no exception

        Assert.Empty(handler.Handled);
    }

    [Fact]
    public void Register_AfterDispatch_TakesEffect()
    {
        using var session = new UnattachedTestSession(new FakeByteChannel());
        var handler = new TestableMessageHandler(session);
        handler.RegisterRecorded<string>();

        handler.HandleMessage("one");
        handler.HandleMessage(42); // int not yet registered — skipped
        handler.RegisterRecorded<int>(); // late registration
        handler.HandleMessage(7);

        Assert.Equal(new object[] { "one", 7 }, handler.Handled);
    }

    [Fact]
    public void ConcurrentRegisterAndDispatch_DistinctTypes_NoLossNoThrow()
    {
        using var session = new UnattachedTestSession(new FakeByteChannel());
        var handler = new TestableMessageHandler(session);

        Type[] carriers =
        {
            typeof(bool), typeof(byte), typeof(sbyte), typeof(short), typeof(ushort),
            typeof(int), typeof(uint), typeof(long), typeof(ulong), typeof(float),
            typeof(double), typeof(decimal), typeof(char), typeof(string), typeof(object), typeof(Guid),
        };

        // Late registration and dispatch run concurrently — must not throw, and no
        // registration may be lost.
        Parallel.For(0, carriers.Length, i =>
        {
            Type type = typeof(Envelope<>).MakeGenericType(carriers[i]);
            handler.RegisterRecorded(type);
            handler.HandleMessage(CreateEnvelope(type));
        });

        // After joining, re-dispatch all types — if a registration was lost to the race, the
        // count falls short.
        foreach (Type carrier in carriers)
        {
            handler.HandleMessage(CreateEnvelope(typeof(Envelope<>).MakeGenericType(carrier)));
        }

        Assert.Equal(carriers.Length * 2, handler.Handled.Count);
    }

    private static object CreateEnvelope(Type constructedType) => Activator.CreateInstance(constructedType)!;

    /// <summary>Carrier for verifying per-type dispatch.</summary>
    private sealed class Envelope<T>
    {
    }

    // ---- Type hierarchy for validating inheritance-based fallback ----

    private abstract class AnimalBase
    {
    }

    private class Mammal : AnimalBase
    {
    }

    private sealed class Cat : Mammal
    {
    }

    /// <summary>Tags registered handlers with names to observe which one ran.</summary>
    private sealed class MarkingHandler : MessageHandler
    {
        private readonly List<string> _marks = new();

        public MarkingHandler(ISession session)
            : base(session)
        {
        }

        public IReadOnlyList<string> Marks
        {
            get
            {
                lock (_marks)
                {
                    return _marks.ToList();
                }
            }
        }

        public void RegisterMarked<T>(string mark) => Register<T>(_ =>
        {
            lock (_marks)
            {
                _marks.Add(mark);
            }
        });
    }

    [Fact]
    public void DerivedMessage_FallsBackToRegisteredBase()
    {
        using var session = new UnattachedTestSession(new FakeByteChannel());
        var handler = new MarkingHandler(session);
        handler.RegisterMarked<AnimalBase>("animal");

        handler.HandleMessage(new Cat()); // exact type unregistered — routed to the registered base.

        Assert.Equal(new[] { "animal" }, handler.Marks);
    }

    [Fact]
    public void MostDerivedRegisteredBase_Wins()
    {
        using var session = new UnattachedTestSession(new FakeByteChannel());
        var handler = new MarkingHandler(session);
        handler.RegisterMarked<AnimalBase>("animal");
        handler.RegisterMarked<Mammal>("mammal");

        handler.HandleMessage(new Cat()); // both match — the more specific Mammal must receive it.

        Assert.Equal(new[] { "mammal" }, handler.Marks);
    }

    [Fact]
    public void ExactRegisteredType_BeatsBaseFallback()
    {
        using var session = new UnattachedTestSession(new FakeByteChannel());
        var handler = new MarkingHandler(session);
        handler.RegisterMarked<Cat>("cat");
        handler.RegisterMarked<AnimalBase>("animal");

        handler.HandleMessage(new Cat()); // exact-type registration beats the fallback.

        Assert.Equal(new[] { "cat" }, handler.Marks);
    }

    [Fact]
    public void UnrelatedType_StillSkips_WhenOnlyBasesRegistered()
    {
        using var session = new UnattachedTestSession(new FakeByteChannel());
        var handler = new MarkingHandler(session);
        handler.RegisterMarked<AnimalBase>("animal");

        handler.HandleMessage(42); // no inheritance relation — skipped without fallback, no exception.

        Assert.Empty(handler.Marks);
    }

    /// <summary>Test handler exposing registrations.</summary>
    private sealed class TestableMessageHandler : MessageHandler
    {
        private readonly object _lock = new();
        private readonly List<object> _handled = new();

        public TestableMessageHandler(ISession session)
            : base(session)
        {
        }

        public IReadOnlyList<object> Handled
        {
            get
            {
                lock (_lock)
                {
                    return _handled.ToList();
                }
            }
        }

        public void RegisterRecorded<T>() => Register<T>(message => Record(message!));

        public void RegisterRecorded(Type messageType) => RegisterMessageType(messageType, Record);

        private void Record(object message)
        {
            lock (_lock)
            {
                _handled.Add(message);
            }
        }
    }
}
