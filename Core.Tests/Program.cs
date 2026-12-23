namespace TinySteamClient.Tests;

/// <summary>Runs the checks one by one and reports; the exit code is the number of failures, capped at 1.</summary>
internal static class Program
{
    private static int s_passed;
    private static int s_failed;

    private static int Main()
    {
        // Read once, by the static initialisers of the classes under test.
        Environment.SetEnvironmentVariable("TINYSTEAM_APPID", "480");

        Run("CoreApi: struct layout", CoreApiTests.Layout);
        Run("CoreApi: A2S exports", CoreApiTests.Exports);
        Run("CertificateVerifier", CertificateVerifierTests.Run);
        Run("LegacyTicket", LegacyTicketTests.Run);
        Run("Connect blob: refusal", ConnectTests.Refusal);
        Run("Connect blob: verdicts", ConnectTests.Verdicts);
        Run("Connect blob: ticket verdicts", ConnectTests.TicketVerdicts);
        Run("Connect blob: a private server", ConnectTests.Private);
        Run("ServerQuery: info", ServerQueryTests.Info);
        Run("ServerQuery: players and rules", ServerQueryTests.PlayersAndRules);
        Run("ServerQuery: challenge reply", ServerQueryTests.Challenge);
        Run("Connection: the policy response", ConnectionTests.Policy);
        Run("Connection: failed attempts", ConnectionTests.Failures);
        Run("Connection: logoffs", ConnectionTests.Logoffs);
        Run("Connection: results", ConnectionTests.Results);
        Run("PayloadWriter", PayloadWriterTests.Run);
        Run("GameServerSession", SessionTests.Run);
        Run("GameServerSession: the description", SessionTests.Description);
        Run("GameServerSession: server browser queries", SessionTests.Queries);
        Run("Heartbeat: the logon status", HeartbeatTests.Status);
        Run("Heartbeat: the query port", HeartbeatTests.QueryPort);
        Run("Heartbeat: what one tells Steam", HeartbeatTests.Heartbeat);
        Run("Heartbeat: when one goes out", HeartbeatTests.Scheduling);
        Run("Heartbeat: off the list", HeartbeatTests.Removal);
        Run("Concurrency: queries, setters and the pump path", ConcurrencyTests.Queries);
        Run("Concurrency: the reply queue's bound", ConcurrencyTests.ReplyQueueBound);
        Run("Concurrency: the callback queue", ConcurrencyTests.Callbacks);
        Run("Concurrency: shutdown lifecycle", ConcurrencyTests.ShutdownLifecycle);
        Run("CmServerList: parsing and cache persistence", CmServerListTests.Run);
        Run("Components: ReplayTokenCache, HeartbeatScheduler, A2SChallengeGuard", ComponentTests.Run);
        Run("NativeText, CallbackQueue, Runtime, AppIdentity, Utils, ServerMemory", SupportTests.Run);

        Console.WriteLine($"{s_passed} passed, {s_failed} failed");
        return s_failed == 0 ? 0 : 1;
    }

    private static void Run(string name, Action test)
    {
        try
        {
            test();
            s_passed++;
            Console.WriteLine("PASS " + name);
        }
        catch (Exception e)
        {
            s_failed++;
            Console.WriteLine("FAIL " + name + ": " + e.Message);
        }
    }
}
