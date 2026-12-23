using System.Buffers.Binary;
using System.Collections.Concurrent;
using TinySteamClient.Native;
using TinySteamClient.Steam;
using TinySteamClient.Steam.A2S;

namespace TinySteamClient.Tests;

/// <summary>
/// The locking under load: several threads against one session at once. What is checked is that
/// nothing throws, nothing deadlocks, the reply queue stays inside its bound and every packet that
/// comes out is a whole one. The state a reply describes may be stale by the time it is built -
/// never torn, and never a mixture of two fields that were never set together.
/// </summary>
internal static unsafe class ConcurrencyTests
{
    private const uint Sender = 0x0A000001;
    private const ushort SenderPort = 27015;

    /// <summary>How long every thread gets before the run counts as a deadlock.</summary>
    private static readonly TimeSpan s_budget = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Four threads querying, two draining, one writing the state the queries describe and doing
    /// what the pump thread does. Before the change the reply was built inside the session lock, so
    /// this is the shape that used to serialise the heartbeat and SteamKit's connection thread
    /// behind a server browser scan.
    /// </summary>
    public static void Queries()
    {
        SessionTests.WithSession(session =>
        {
            session.SetServerName("server");
            byte[] info = [0xFF, 0xFF, 0xFF, 0xFF, (byte)'T', .. ServerQuery.InfoRequest, 0];
            byte[] players = [0xFF, 0xFF, 0xFF, 0xFF, (byte)'U', 0, 0, 0, 0];
            byte[] rules = [0xFF, 0xFF, 0xFF, 0xFF, (byte)'V', 0, 0, 0, 0];

            // Both queries have to echo a challenge; A2S_INFO without one is answered with it.
            byte[] echo = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(echo, Challenge(session, players));
            players = [.. players, .. echo];
            rules = [.. rules, .. echo];

            const int Producers = 4;
            const int Consumers = 2;
            const int Rounds = 3000;

            using ManualResetEventSlim start = new(false);
            ConcurrentQueue<Exception> failures = new();
            int producersDone = 0;
            int accepted = 0;
            int received = 0;
            int peak = 0;

            void Producer(byte[] query)
            {
                try
                {
                    start.Wait();
                    for (int i = 0; i < Rounds; i++)
                    {
                        if (session.HandleIncomingPacket(query, Sender, SenderPort))
                        {
                            Interlocked.Increment(ref accepted);
                        }
                    }
                }
                catch (Exception e)
                {
                    failures.Enqueue(e);
                }
                finally
                {
                    // Only after the last query: a consumer that sees this knows nothing is queued
                    // behind it any more.
                    Interlocked.Increment(ref producersDone);
                }
            }

            void Consumer()
            {
                try
                {
                    byte[] buffer = new byte[2048];
                    start.Wait();
                    while (true)
                    {
                        int length = session.GetNextOutgoingPacket(buffer, out _, out _);
                        if (length > 0)
                        {
                            CheckReply(buffer.AsSpan(0, length));
                            Interlocked.Increment(ref received);
                        }
                        else if (Volatile.Read(ref producersDone) == Producers)
                        {
                            break;
                        }
                    }
                }
                catch (Exception e)
                {
                    failures.Enqueue(e);
                }
            }

            void Mutator()
            {
                try
                {
                    start.Wait();
                    for (int i = 0; i < Rounds; i++)
                    {
                        session.SetServerName("server " + i);
                        session.SetMapName("map " + i);
                        session.SetMaxPlayerCount(i % 64);
                        session.SetBotPlayerCount(i % 8);
                        session.SetKeyValue("key" + (i % 16), "value" + i);
                        if (i % 64 == 0)
                        {
                            session.ClearAllKeyValues();
                        }

                        ulong bot = session.CreateUnauthenticatedUserConnection();
                        session.UpdateUserData(bot, "bot", (uint)i);
                        session.SendUserDisconnect(bot);

                        // What the pump thread asks for, and what the engine reads back.
                        session.TakeHeartbeatRequest();
                        _ = session.CaptureStatus();
                        _ = session.Secure;
                        _ = session.PublicIP;
                        _ = session.LoggedOn;
                        _ = session.SteamId;

                        // Only this thread writes peak, so the maximum needs no interlocked.
                        peak = Math.Max(peak, session.QueuedPackets);
                    }
                }
                catch (Exception e)
                {
                    failures.Enqueue(e);
                }
            }

            List<Thread> threads = [];
            for (int i = 0; i < Producers; i++)
            {
                byte[] query = (i % 3) switch { 0 => info, 1 => players, _ => rules };
                threads.Add(Background(() => Producer(query), $"producer {i}"));
            }

            for (int i = 0; i < Consumers; i++)
            {
                threads.Add(Background(Consumer, $"consumer {i}"));
            }

            threads.Add(Background(Mutator, "mutator"));

            foreach (Thread thread in threads)
            {
                thread.Start();
            }

            // Every thread is parked on this: the run starts with all of them in place.
            start.Set();
            foreach (Thread thread in threads)
            {
                Check.True(thread.Join(s_budget), $"{thread.Name} finished: a lock is held too long, or two are taken in opposite orders");
            }

            if (failures.TryPeek(out Exception? failure))
            {
                throw new Exception("a thread failed: " + failure);
            }

            Check.True(accepted > 0, "the producers got their queries in");
            Check.True(received > 0, "and the consumers got replies out");
            Check.True(peak <= GameServerSession.MaxQueuedPackets, $"the queue stayed inside its bound at every instant (peak {peak})");
            Check.Equal(0, session.GetNextOutgoingPacket(new byte[2048], out _, out _), "the queue is empty once every producer is done");
        });
    }

    /// <summary>
    /// The reply queue stops at its bound: a flood with nobody draining is turned away by the
    /// early-out. Every reply is one packet, as the real client's are, so nothing reaches the
    /// enqueue in pieces behind the early-out's back; the bound there is what stands if one ever does.
    /// </summary>
    public static void ReplyQueueBound()
    {
        SessionTests.WithSession(session =>
        {
            session.SetServerName("Tiny");
            byte[] info = [0xFF, 0xFF, 0xFF, 0xFF, (byte)'T', .. ServerQuery.InfoRequest, 0];
            byte[] buffer = new byte[2048];

            for (int i = 0; i < GameServerSession.MaxQueuedPackets * 2; i++)
            {
                session.HandleIncomingPacket(info, Sender, SenderPort);
            }

            Check.Equal(GameServerSession.MaxQueuedPackets, session.QueuedPackets, "a flood fills the queue to its bound and no further");

            int drained = 0;
            while (session.GetNextOutgoingPacket(buffer, out _, out _) > 0)
            {
                drained++;
            }

            Check.Equal(GameServerSession.MaxQueuedPackets, drained, "which is all the engine gets");
        });
    }

    /// <summary>
    /// One producer and one consumer of callbacks, the way the pump thread and SteamKit's connection
    /// thread feed the thread the shim pumps on. Every callback has to arrive exactly once, and the
    /// consumer may never be handed a second one before it released the first.
    /// </summary>
    public static void Callbacks()
    {
        const int Count = 20_000;

        using CallbackQueue queue = new(7, maxQueued: Count);
        ConcurrentQueue<Exception> failures = new();
        int posted = 0;

        Thread producer = Background(() =>
        {
            try
            {
                for (int i = 0; i < Count; i++)
                {
                    queue.Post(CallbackId.GSClientApprove, [1, 2, 3, 4]);
                    Interlocked.Increment(ref posted);
                }
            }
            catch (Exception e)
            {
                failures.Enqueue(e);
            }
        }, "callback producer");

        Thread consumer = Background(() =>
        {
            try
            {
                int got = 0;
                while (true)
                {
                    if (queue.TryGet(out int user, out int id, out nint payload, out int size))
                    {
                        Check.Equal(7, user, "the user");
                        Check.Equal((int)CallbackId.GSClientApprove, id, "the id");
                        Check.Equal(4, size, "the size");
                        Check.Equal((byte)1, *(byte*)payload, "the payload");
                        queue.Release();
                        got++;
                    }
                    else if (Volatile.Read(ref posted) == Count)
                    {
                        // Nothing handed out and nothing left: the producer is done and so are we.
                        break;
                    }
                }

                Check.Equal(Count, got, "every callback arrived exactly once");
            }
            catch (Exception e)
            {
                failures.Enqueue(e);
            }
        }, "callback consumer");

        producer.Start();
        consumer.Start();
        Check.True(producer.Join(s_budget), "the producer finished");
        Check.True(consumer.Join(s_budget), "the consumer finished: a callback is handed out without being released");

        if (failures.TryPeek(out Exception? failure))
        {
            throw new Exception("a thread failed: " + failure);
        }

        // Whatever was queued and dropped is gone, and the queue answers again afterwards.
        queue.PostEmpty(CallbackId.SteamServersConnected);
        queue.Clear();
        Check.False(queue.TryGet(out _, out _, out _, out _), "nothing survives a clear");
    }

    /// <summary>
    /// Concurrent callbacks and shutdown: once Shutdown() closes the session's callback queue,
    /// concurrent posters cannot leak native payloads and Init() cannot revive the session.
    /// </summary>
    public static void ShutdownLifecycle()
    {
        for (int round = 0; round < 32; round++)
        {
            GameServerSession session = new();
            using ManualResetEventSlim start = new(false);
            ConcurrentQueue<Exception> failures = new();

            Thread poster = Background(() =>
            {
                try
                {
                    start.Wait();
                    for (int i = 0; i < 500; i++)
                    {
                        session.OnPolicyResponse((i & 1) == 0);
                        session.Init(0, 27015, 0xFFFF, 0, 480, "1.0");
                    }
                }
                catch (Exception e)
                {
                    failures.Enqueue(e);
                }
            }, "shutdown poster");

            Thread closer = Background(() =>
            {
                try
                {
                    start.Wait();
                    session.Shutdown();
                }
                catch (Exception e)
                {
                    failures.Enqueue(e);
                }
            }, "shutdown closer");

            poster.Start();
            closer.Start();
            start.Set();
            Check.True(poster.Join(s_budget), "poster finished");
            Check.True(closer.Join(s_budget), "closer finished");
            if (failures.TryPeek(out Exception? failure))
            {
                throw new Exception("a thread failed: " + failure);
            }

            Check.False(session.Init(0, 27015, 0xFFFF, 0, 480, "1.0"), "a shut-down session refuses Init");
            session.Callbacks.Dispose();
        }
    }

    /// <summary>A queued reply is whole: the connectionless header, a type we answer with, a body.</summary>
    private static void CheckReply(ReadOnlySpan<byte> packet)
    {
        Check.True(packet.Length > 5, $"a reply of {packet.Length} bytes");
        Check.True(packet[0] == 0xFF && packet[1] == 0xFF && packet[2] == 0xFF && packet[3] == 0xFF, "the connectionless header");
        Check.True(
            packet[4] is ServerQuery.S2A_INFO_SRC or ServerQuery.S2A_INFO_GOLDSRC or ServerQuery.S2A_PLAYER or ServerQuery.S2A_RULES or ServerQuery.S2A_CHALLENGE,
            $"a reply type of 0x{packet[4]:X2}");
    }

    /// <summary>The challenge this sender has to echo for A2S_PLAYER and A2S_RULES.</summary>
    private static uint Challenge(GameServerSession session, byte[] bare)
    {
        Check.True(session.HandleIncomingPacket(bare, Sender, SenderPort), "a request without a challenge is answered with one");
        byte[] reply = new byte[64];
        int length = session.GetNextOutgoingPacket(reply, out _, out _);
        Check.Equal(9, length, "the challenge reply is nine bytes");
        Check.Equal(ServerQuery.S2A_CHALLENGE, reply[4], "and an S2A_CHALLENGE");
        return BinaryPrimitives.ReadUInt32LittleEndian(reply.AsSpan(5));
    }

    /// <summary>A background thread, so that a run that deadlocks cannot keep the process alive.</summary>
    private static Thread Background(ThreadStart body, string name) => new(body) { IsBackground = true, Name = name };
}
