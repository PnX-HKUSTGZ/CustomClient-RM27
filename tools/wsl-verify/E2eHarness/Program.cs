using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using RmClient.Core.Commands;
using RmClient.Core.Events;
using RmClient.Core.Events.Commands;
using RmClient.Core.Events.Match;
using RmClient.Core.Events.Robot;
using RmClient.Core.Events.Tactical;
using RmClient.Core.Settings;
using RmClient.Core.State;
using RmClient.Transport.Abstractions;
using RmClient.Transport.Mqtt;
using RmClient.Transport.MultiClient;
using RmClient.Transport.Protocol.Rm2027;

namespace RmClient.WslVerify.E2eHarness;

/// <summary>
/// Live C# &lt;-&gt; C++ RM2027 protocol end-to-end verification suite.
/// Runs 5 tests against the real rm2027-comm-backend rm_server &amp; mock_match_server.py over localhost TCP/MQTT.
/// </summary>
public static class Program
{
    private sealed class ImmediateDispatcher : IMainThreadDispatcher
    {
        public void Post(Action action) => action();
    }

    private sealed class ManagedProcess : IDisposable
    {
        private readonly Process _process;
        private readonly StreamWriter _outWriter;
        private readonly StreamWriter _errWriter;
        private readonly object _outLock = new();
        private readonly object _errLock = new();
        private bool _disposed;

        private ManagedProcess(Process process, StreamWriter outWriter, StreamWriter errWriter)
        {
            _process = process;
            _outWriter = outWriter;
            _errWriter = errWriter;
        }

        public static ManagedProcess Start(string fileName, string arguments, string stdoutPath, string stderrPath)
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            var proc = new Process { StartInfo = psi };
            var outWriter = new StreamWriter(stdoutPath, append: false);
            var errWriter = new StreamWriter(stderrPath, append: false);
            var managed = new ManagedProcess(proc, outWriter, errWriter);

            proc.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                lock (managed._outLock)
                {
                    if (!managed._disposed)
                    {
                        outWriter.WriteLine(e.Data);
                        outWriter.Flush();
                    }
                }
            };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                lock (managed._errLock)
                {
                    if (!managed._disposed)
                    {
                        errWriter.WriteLine(e.Data);
                        errWriter.Flush();
                    }
                }
            };

            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            return managed;
        }

        public void Stop()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit(3000);
                }
            }
            catch
            {
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            Stop();
            lock (_outLock)
            {
                lock (_errLock)
                {
                    _disposed = true;
                    _outWriter.Dispose();
                    _errWriter.Dispose();
                }
            }
            _process.Dispose();
        }
    }

    private sealed class HarnessArgs
    {
        public string Host { get; init; } = "127.0.0.1";
        public int BasePort { get; init; } = 13500;
        public string ServerBin { get; init; } = string.Empty;
        public string BackendRoot { get; init; } = string.Empty;
        public string MockServerScript { get; init; } = string.Empty;
        public string OutDir { get; init; } = string.Empty;
    }

    public static async Task<int> Main(string[] args)
    {
        var cfg = ParseArgs(args);
        Directory.CreateDirectory(cfg.OutDir);

        if (!File.Exists(cfg.ServerBin))
        {
            Console.Error.WriteLine($"[E2E] rm_server not found: {cfg.ServerBin}");
            return 2;
        }
        if (!File.Exists(cfg.MockServerScript))
        {
            Console.Error.WriteLine($"[E2E] mock_match_server.py not found: {cfg.MockServerScript}");
            return 2;
        }

        var tests = new (string Name, Func<HarnessArgs, Task> Body)[]
        {
            ("1. 23 Downlink Topics E2E (C++ rm_server -> C# Rm2027MqttTelemetrySource)", TestAllDownlink23Async),
            ("2. 9 Uplink Commands E2E (C# TerminalCommands/Source -> C++ rm_server)", TestAllUplink9Async),
            ("3. Radar Dual Wire Format (nested + flat)", TestRadarDualWireFormatAsync),
            ("4. Reconnect & Resubscribe After Server Restart", TestReconnectResubscribeAsync),
            ("5. Multi-Client Concurrency (ID 3 & ID 103)", TestMultiClientConcurrencyAsync),
            ("6. Primary-Replica Local Relay Sync & Idempotency", TestPrimaryReplicaRelayAsync),
        };

        var passed = 0;
        foreach (var (name, body) in tests)
        {
            Console.WriteLine($"--- Running: {name} ---");
            try
            {
                await body(cfg).ConfigureAwait(false);
                Console.WriteLine($"[PASS] {name}");
                passed++;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[FAIL] {name}: {ex}");
            }
        }

        Console.WriteLine($"=== E2eHarness summary: {passed}/{tests.Length} passed ===");
        return passed == tests.Length ? 0 : 1;
    }

    private static async Task TestAllDownlink23Async(HarnessArgs cfg)
    {
        var port = cfg.BasePort;
        var outPath = Path.Combine(cfg.OutDir, "e2e_down23_server.out");
        var errPath = Path.Combine(cfg.OutDir, "e2e_down23_server.err");
        var scenario = Path.Combine(cfg.BackendRoot, "tests", "scenarios", "all_down.json");

        using var server = ManagedProcess.Start(
            cfg.ServerBin,
            $"--host {cfg.Host} --port {port} --scenario \"{scenario}\" --interval 40 --start-after 1 --wait-clients 10000 --linger 500",
            outPath,
            errPath);

        await Task.Delay(500).ConfigureAwait(false);

        var bus = new EventBus();
        var store = new TerminalStore(bus, () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        var gotRune = false;
        var gotSentry = false;
        var gotCustomBytes = false;
        var gotTechCore = false;
        var gotDart = false;
        var radarCount = 0;
        bus.Subscribe<RuneStatusUpdatedEvent>(_ => gotRune = true);
        bus.Subscribe<SentryStatusUpdatedEvent>(_ => gotSentry = true);
        bus.Subscribe<CustomByteBlockReceivedEvent>(_ => gotCustomBytes = true);
        bus.Subscribe<TechCoreMotionUpdatedEvent>(_ => gotTechCore = true);
        bus.Subscribe<DartStatusUpdatedEvent>(_ => gotDart = true);
        bus.Subscribe<RadarPositionsUpdatedEvent>(e => radarCount = e.Targets.Length);

        using var source = new Rm2027MqttTelemetrySource(
            store,
            new ImmediateDispatcher(),
            new MqttTransportOptions
            {
                Host = cfg.Host,
                Port = port,
                ClientId = "3",
                RadarWireFormat = RadarWireFormat.NestedMessage,
                InitialReconnectDelayMs = 200,
                MaxReconnectDelayMs = 1000,
            });

        source.Start();
        await WaitUntilAsync(
            () => source.IsConnected && source.MessagesReceived >= 23 && gotRune && gotSentry && gotCustomBytes && gotTechCore && gotDart && radarCount == 8,
            TimeSpan.FromSeconds(12),
            () => $"connected={source.IsConnected}, rx={source.MessagesReceived}, decErr={source.DecodeErrors}, radar={radarCount}, flags=({gotRune},{gotSentry},{gotCustomBytes},{gotTechCore},{gotDart})").ConfigureAwait(false);

        Assert(source.DecodeErrors == 0, $"Expected 0 decode errors, got {source.DecodeErrors}");
        Assert(radarCount == 8, $"Expected 8 radar targets, got {radarCount}");
        Assert(store.State.Red.Score == 3100 && store.State.Blue.Score == 4100, $"Unexpected scores: R={store.State.Red.Score}, B={store.State.Blue.Score}");

        source.Stop();
        server.Stop();
    }

    private static async Task TestAllUplink9Async(HarnessArgs cfg)
    {
        var port = cfg.BasePort + 1;
        var outPath = Path.Combine(cfg.OutDir, "e2e_up9_server.out");
        var errPath = Path.Combine(cfg.OutDir, "e2e_up9_server.err");
        var scenario = Path.Combine(cfg.BackendRoot, "tests", "scenarios", "all_down.json");

        using var server = ManagedProcess.Start(
            cfg.ServerBin,
            $"--host {cfg.Host} --port {port} --scenario \"{scenario}\" --interval 200 --start-after 1 --wait-clients 10000 --linger 500",
            outPath,
            errPath);

        await Task.Delay(500).ConfigureAwait(false);

        var store = new TerminalStore(new EventBus(), () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        var commands = new TerminalCommands(store);
        using var source = new Rm2027MqttTelemetrySource(
            store,
            new ImmediateDispatcher(),
            new MqttTransportOptions
            {
                Host = cfg.Host,
                Port = port,
                ClientId = "3",
                EnableRateLimiting = false,
            });
        commands.SetTransport(source);
        source.Start();

        await WaitUntilAsync(() => source.IsConnected, TimeSpan.FromSeconds(8), () => "MQTT client failed to connect").ConfigureAwait(false);

        Assert(source.SendKeyboardMouse(120, -40, 2, true, false, 0x0015, false).Accepted, "KeyboardMouseControl rejected");
        Assert(source.SendCustomControl(new byte[] { 1, 2, 3, 4, 5 }).Accepted, "CustomControl rejected");
        Assert(commands.SubmitMapMarker(new NormalizedPoint(0.5f, 0.5f), MapMarkerKind.Attack, TerminalCommands.TeamReceiver), "MapClickCmd rejected");
        Assert(commands.SendAssembly(1, 2), "AssemblyCommand rejected");
        Assert(commands.SendPerformanceSelection(1, 2, 1), "RobotPerformanceSelectionCommand rejected");
        Assert(commands.PurchaseAmmo(20, 17), "CommonCommand (ammo) rejected");
        Assert(commands.TriggerRune(), "RuneActivateCommand rejected");
        Assert(commands.SendDartCommand(2, true, true), "DartCommand rejected");
        Assert(commands.SendSentryControl(3), "SentryCtrlCommand rejected");

        await WaitUntilAsync(() => source.MessagesSent >= 9, TimeSpan.FromSeconds(6), () => $"sent={source.MessagesSent}, pubErr={source.PublishErrors}").ConfigureAwait(false);
        Assert(source.PublishErrors == 0, $"Expected 0 publish errors, got {source.PublishErrors}");

        await Task.Delay(600).ConfigureAwait(false);
        source.Stop();
        server.Stop();

        var receivedTopics = ParseServerTopics(outPath, expectedClientId: "3");
        foreach (var topic in Rm2027Topics.UplinkTopics)
        {
            Assert(receivedTopics.Contains(topic), $"rm_server did not receive uplink topic '{topic}' from clientId='3'. Got: [{string.Join(", ", receivedTopics)}]");
        }
    }

    private static async Task TestRadarDualWireFormatAsync(HarnessArgs cfg)
    {
        await VerifyRadarModeAsync(cfg, cfg.BasePort + 2, "nested", RadarWireFormat.NestedMessage).ConfigureAwait(false);
        await VerifyRadarModeAsync(cfg, cfg.BasePort + 3, "flat", RadarWireFormat.FlatPackedUint32).ConfigureAwait(false);
    }

    private static async Task VerifyRadarModeAsync(HarnessArgs cfg, int port, string modeArg, RadarWireFormat clientFormat)
    {
        var outPath = Path.Combine(cfg.OutDir, $"e2e_radar_{modeArg}.out");
        var errPath = Path.Combine(cfg.OutDir, $"e2e_radar_{modeArg}.err");

        using var server = ManagedProcess.Start(
            "python3",
            $"\"{cfg.MockServerScript}\" --host {cfg.Host} --port {port} --backend-root \"{cfg.BackendRoot}\" --radar-format {modeArg} --duration 8 --quiet",
            outPath,
            errPath);

        await Task.Delay(800).ConfigureAwait(false);

        var bus = new EventBus();
        var store = new TerminalStore(bus, () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        var gotRadar = false;
        bus.Subscribe<RadarPositionsUpdatedEvent>(e =>
        {
            if (e.Targets.Length == 8)
            {
                gotRadar = true;
            }
        });

        using var source = new Rm2027MqttTelemetrySource(
            store,
            new ImmediateDispatcher(),
            new MqttTransportOptions
            {
                Host = cfg.Host,
                Port = port,
                ClientId = "3",
                RadarWireFormat = clientFormat,
            });
        source.Start();

        await WaitUntilAsync(
            () => source.IsConnected && gotRadar && source.MessagesReceived >= 5,
            TimeSpan.FromSeconds(7),
            () => $"mode={modeArg}, connected={source.IsConnected}, gotRadar={gotRadar}, rx={source.MessagesReceived}, decErr={source.DecodeErrors}").ConfigureAwait(false);

        Assert(source.DecodeErrors == 0, $"Expected 0 decode errors in radar mode {modeArg}, got {source.DecodeErrors}");
        source.Stop();
        server.Stop();
    }

    private static async Task TestReconnectResubscribeAsync(HarnessArgs cfg)
    {
        var port = cfg.BasePort + 4;
        var scenario = Path.Combine(cfg.BackendRoot, "tests", "scenarios", "all_down.json");
        var out1 = Path.Combine(cfg.OutDir, "e2e_reconn_1.out");
        var err1 = Path.Combine(cfg.OutDir, "e2e_reconn_1.err");
        var out2 = Path.Combine(cfg.OutDir, "e2e_reconn_2.out");
        var err2 = Path.Combine(cfg.OutDir, "e2e_reconn_2.err");

        var store = new TerminalStore(new EventBus(), () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        using var source = new Rm2027MqttTelemetrySource(
            store,
            new ImmediateDispatcher(),
            new MqttTransportOptions
            {
                Host = cfg.Host,
                Port = port,
                ClientId = "3",
                InitialReconnectDelayMs = 200,
                MaxReconnectDelayMs = 600,
            });

        using (var server1 = ManagedProcess.Start(
            cfg.ServerBin,
            $"--host {cfg.Host} --port {port} --scenario \"{scenario}\" --interval 50 --start-after 1 --wait-clients 10000",
            out1,
            err1))
        {
            await Task.Delay(500).ConfigureAwait(false);
            source.Start();
            await WaitUntilAsync(() => source.IsConnected && source.MessagesReceived >= 10, TimeSpan.FromSeconds(8), () => "Initial connection failed").ConfigureAwait(false);
            server1.Stop();
        }

        await WaitUntilAsync(() => !source.IsConnected, TimeSpan.FromSeconds(6), () => "Client did not detect server shutdown").ConfigureAwait(false);
        var countBeforeRestart = source.MessagesReceived;

        using (var server2 = ManagedProcess.Start(
            cfg.ServerBin,
            $"--host {cfg.Host} --port {port} --scenario \"{scenario}\" --interval 50 --start-after 1 --wait-clients 10000",
            out2,
            err2))
        {
            await WaitUntilAsync(
                () => source.IsConnected && source.MessagesReceived >= countBeforeRestart + 15,
                TimeSpan.FromSeconds(10),
                () => $"Reconnect failed: connected={source.IsConnected}, before={countBeforeRestart}, now={source.MessagesReceived}").ConfigureAwait(false);
            Assert(source.DecodeErrors == 0, $"Decode errors during reconnect: {source.DecodeErrors}");
            source.Stop();
            server2.Stop();
        }
    }

    private static async Task TestMultiClientConcurrencyAsync(HarnessArgs cfg)
    {
        var port = cfg.BasePort + 5;
        var outPath = Path.Combine(cfg.OutDir, "e2e_multi_server.out");
        var errPath = Path.Combine(cfg.OutDir, "e2e_multi_server.err");
        var scenario = Path.Combine(cfg.BackendRoot, "tests", "scenarios", "all_down.json");

        using var server = ManagedProcess.Start(
            cfg.ServerBin,
            $"--host {cfg.Host} --port {port} --scenario \"{scenario}\" --interval 80 --start-after 1 --wait-clients 10000 --linger 500",
            outPath,
            errPath);

        await Task.Delay(500).ConfigureAwait(false);

        var storeA = new TerminalStore(new EventBus(), () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        var storeB = new TerminalStore(new EventBus(), () => LiveScenario.CreateInitialState(TeamSide.Blue, 3));

        using var clientA = new Rm2027MqttTelemetrySource(
            storeA,
            new ImmediateDispatcher(),
            new MqttTransportOptions { Host = cfg.Host, Port = port, ClientId = "3" });
        using var clientB = new Rm2027MqttTelemetrySource(
            storeB,
            new ImmediateDispatcher(),
            new MqttTransportOptions { Host = cfg.Host, Port = port, ClientId = "103" });

        clientA.Start();
        clientB.Start();

        await WaitUntilAsync(
            () => clientA.IsConnected && clientB.IsConnected && clientA.MessagesReceived >= 10 && clientB.MessagesReceived >= 10,
            TimeSpan.FromSeconds(10),
            () => $"A=({clientA.IsConnected},{clientA.MessagesReceived}), B=({clientB.IsConnected},{clientB.MessagesReceived})").ConfigureAwait(false);

        Assert(clientA.SendDartCommand(1, true, false).Accepted, "Client A send failed");
        Assert(clientB.SendSentryControl(4).Accepted, "Client B send failed");

        await WaitUntilAsync(
            () => clientA.MessagesSent >= 1 && clientB.MessagesSent >= 1,
            TimeSpan.FromSeconds(6),
            () => $"sentA={clientA.MessagesSent}, sentB={clientB.MessagesSent}").ConfigureAwait(false);

        await Task.Delay(500).ConfigureAwait(false);
        clientA.Stop();
        clientB.Stop();
        server.Stop();

        var topicsA = ParseServerTopics(outPath, expectedClientId: "3");
        var topicsB = ParseServerTopics(outPath, expectedClientId: "103");
        Assert(topicsA.Contains(Rm2027Topics.DartCommand), "Server missing DartCommand from client 3");
        Assert(topicsB.Contains(Rm2027Topics.SentryCtrlCommand), "Server missing SentryCtrlCommand from client 103");
    }

    private static async Task TestPrimaryReplicaRelayAsync(HarnessArgs cfg)
    {
        var port = cfg.BasePort + 6;
        var outPath = Path.Combine(cfg.OutDir, "e2e_relay_server.out");
        var errPath = Path.Combine(cfg.OutDir, "e2e_relay_server.err");
        var scenario = Path.Combine(cfg.BackendRoot, "tests", "scenarios", "all_down.json");

        using var server = ManagedProcess.Start(
            cfg.ServerBin,
            $"--host {cfg.Host} --port {port} --scenario \"{scenario}\" --interval 40 --start-after 1 --wait-clients 10000 --linger 500",
            outPath,
            errPath);

        await Task.Delay(500).ConfigureAwait(false);

        var primaryStore = new TerminalStore(new EventBus(), () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        var primaryIdentity = ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Primary);
        using var primaryMqtt = new Rm2027MqttTelemetrySource(
            primaryStore,
            new ImmediateDispatcher(),
            new MqttTransportOptions
            {
                Host = cfg.Host,
                Port = port,
                ClientId = "3",
                EnableRateLimiting = false,
            });
        var arbiter = new CommandArbiter(primaryMqtt, primaryIdentity.InstanceId);
        var primaryCommands = new TerminalCommands(primaryStore, new ArbitratedCommandTransport(arbiter, primaryIdentity.InstanceId));
        using var relayServer = new LocalRelayServer(arbiter, port: 0, bindAddress: IPAddress.Loopback);
        primaryMqtt.RawFrameObserved += relayServer.BroadcastDownlink;
        relayServer.Start();
        primaryMqtt.Start();

        await WaitUntilAsync(
            () => primaryMqtt.IsConnected && primaryMqtt.MessagesReceived >= 23,
            TimeSpan.FromSeconds(10),
            () => $"primaryConnected={primaryMqtt.IsConnected}, rx={primaryMqtt.MessagesReceived}").ConfigureAwait(false);

        var replicaStore = new TerminalStore(new EventBus(), () => LiveScenario.CreateInitialState(TeamSide.Red, 3));
        var replicaDupRejected = false;
        using var replicaFeedbackSub = replicaStore.Bus.Subscribe<CommandFeedbackEvent>(e =>
        {
            if (!e.Accepted && e.Message.Contains(CommandArbiter.DuplicateCommandRejectedMessage, StringComparison.Ordinal))
            {
                replicaDupRejected = true;
            }
        });
        var replicaIdentity = ClientSessionIdentity.Create("3", TeamSide.Red, ClientRole.Secondary);
        using var replica = new ReplicaTelemetrySource(
            replicaStore,
            new ImmediateDispatcher(),
            replicaIdentity,
            "127.0.0.1",
            relayServer.BoundPort,
            commandTimeoutMs: 1200);
        var replicaCommands = new TerminalCommands(replicaStore, replica);
        replica.Start();

        await WaitUntilAsync(
            () => replica.IsConnected && replicaStore.State.Red.Score == 3100 && replicaStore.State.Blue.Score == 4100,
            TimeSpan.FromSeconds(8),
            () => $"repConnected={replica.IsConnected}, R={replicaStore.State.Red.Score}, B={replicaStore.State.Blue.Score}").ConfigureAwait(false);

        // Submit identical PurchaseAmmo(20, 17) from Primary and immediately from Secondary -> only 1 uplink published.
        Assert(primaryCommands.PurchaseAmmo(20, 17), "Primary PurchaseAmmo(20, 17) unexpectedly rejected");
        Assert(replicaCommands.PurchaseAmmo(20, 17), "Secondary PurchaseAmmo(20, 17) should be queued non-blockingly");

        await WaitUntilAsync(
            () => replicaDupRejected,
            TimeSpan.FromSeconds(4),
            () => $"replicaDupRejected={replicaDupRejected}").ConfigureAwait(false);

        await WaitUntilAsync(
            () => primaryMqtt.MessagesSent >= 1,
            TimeSpan.FromSeconds(6),
            () => $"primarySent={primaryMqtt.MessagesSent}").ConfigureAwait(false);

        await Task.Delay(500).ConfigureAwait(false);
        replica.Stop();
        primaryMqtt.RawFrameObserved -= relayServer.BroadcastDownlink;
        relayServer.Stop();
        primaryMqtt.Stop();
        server.Stop();

        var commonCmdCount = CountServerTopic(outPath, expectedClientId: "3", Rm2027Topics.CommonCommand);
        Assert(commonCmdCount == 1, $"Expected exactly 1 CommonCommand uplink from clientId='3', got {commonCmdCount}");
    }

    private static int CountServerTopic(string serverOutPath, string expectedClientId, string targetTopic)
    {
        var count = 0;
        if (!File.Exists(serverOutPath))
        {
            return count;
        }
        foreach (var rawLine in File.ReadLines(serverOutPath))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith('{'))
            {
                continue;
            }
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var dir = root.TryGetProperty("dir", out var dirProp) ? dirProp.GetString() : null;
                var topic = root.TryGetProperty("topic", out var topicProp) ? topicProp.GetString() : null;
                var cid = root.TryGetProperty("client_id", out var cidProp) ? cidProp.GetString()
                    : root.TryGetProperty("clientId", out var cidProp2) ? cidProp2.GetString() : null;
                if (dir == "up" && topic == targetTopic && (string.IsNullOrEmpty(expectedClientId) || cid == expectedClientId))
                {
                    count++;
                }
            }
            catch (JsonException)
            {
            }
        }
        return count;
    }

    private static HashSet<string> ParseServerTopics(string serverOutPath, string expectedClientId)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (!File.Exists(serverOutPath))
        {
            return result;
        }
        foreach (var rawLine in File.ReadLines(serverOutPath))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith('{'))
            {
                continue;
            }
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var dir = root.TryGetProperty("dir", out var dirProp) ? dirProp.GetString() : null;
                var topic = root.TryGetProperty("topic", out var topicProp) ? topicProp.GetString() : null;
                var cid = root.TryGetProperty("client_id", out var cidProp) ? cidProp.GetString()
                    : root.TryGetProperty("clientId", out var cidProp2) ? cidProp2.GetString() : null;
                if (dir == "up" && !string.IsNullOrEmpty(topic) && (string.IsNullOrEmpty(expectedClientId) || cid == expectedClientId))
                {
                    result.Add(topic);
                }
            }
            catch (JsonException)
            {
            }
        }
        return result;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, Func<string> diag)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (condition())
            {
                return;
            }
            await Task.Delay(50).ConfigureAwait(false);
        }
        throw new TimeoutException($"Condition not met within {timeout.TotalSeconds:F1}s: {diag()}");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static HarnessArgs ParseArgs(string[] args)
    {
        var host = "127.0.0.1";
        var basePort = 13500;
        var backendRoot = string.Empty;
        var serverBin = string.Empty;
        var mockScript = string.Empty;
        var outDir = Path.GetTempPath();

        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for {a}");
            switch (a)
            {
                case "--host": host = Next(); break;
                case "--base-port": basePort = int.Parse(Next()); break;
                case "--backend-root": backendRoot = Next(); break;
                case "--server-bin": serverBin = Next(); break;
                case "--mock-server": mockScript = Next(); break;
                case "--out-dir": outDir = Next(); break;
            }
        }

        if (string.IsNullOrWhiteSpace(serverBin) && !string.IsNullOrWhiteSpace(backendRoot))
        {
            serverBin = Path.Combine(backendRoot, "build", "rm_server");
        }

        return new HarnessArgs
        {
            Host = host,
            BasePort = basePort,
            BackendRoot = backendRoot,
            ServerBin = serverBin,
            MockServerScript = mockScript,
            OutDir = outDir,
        };
    }
}
