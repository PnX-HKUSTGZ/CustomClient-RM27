using System.Collections.Generic;
using RmClient.Core.Commands;
using RmClient.Core.State;
using RmClient.Transport.MultiClient;
using Xunit;

namespace RmClient.Transport.Tests;

public sealed class CommandArbiterTests
{
    private sealed class RecordingTransport : ICommandTransport
    {
        public bool IsLive => true;
        public List<string> Calls { get; } = new();

        public CommandDispatchResult PurchaseAmmo(int amount, int caliber)
        {
            Calls.Add($"PurchaseAmmo:{amount}:{caliber}");
            return new CommandDispatchResult(true, "ok");
        }

        public CommandDispatchResult RemoteExchange(RemoteExchangeKind kind)
        {
            Calls.Add($"RemoteExchange:{kind}");
            return new CommandDispatchResult(true, "ok");
        }

        public CommandDispatchResult SubmitMapMarker(NormalizedPoint position, MapMarkerKind kind, int receiverId, TeamSide activeTeam)
        {
            Calls.Add($"MapMarker:{kind}:{receiverId}");
            return new CommandDispatchResult(true, "ok");
        }

        public CommandDispatchResult TriggerRune()
        {
            Calls.Add("TriggerRune");
            return new CommandDispatchResult(true, "ok");
        }

        public CommandDispatchResult RequestRespawn(bool paid)
        {
            Calls.Add($"Respawn:{paid}");
            return new CommandDispatchResult(true, "ok");
        }

        public CommandDispatchResult SendAssembly(int operation, int difficulty)
        {
            Calls.Add($"Assembly:{operation}:{difficulty}");
            return new CommandDispatchResult(true, "ok");
        }

        public CommandDispatchResult SendPerformanceSelection(int shooter, int chassis, int sentryControl)
        {
            Calls.Add($"Perf:{shooter}:{chassis}:{sentryControl}");
            return new CommandDispatchResult(true, "ok");
        }

        public CommandDispatchResult SendSentryControl(int commandId)
        {
            Calls.Add($"Sentry:{commandId}");
            return new CommandDispatchResult(true, "ok");
        }

        public CommandDispatchResult SendDartCommand(int targetId, bool open, bool launchConfirm)
        {
            Calls.Add($"Dart:{targetId}:{open}:{launchConfirm}");
            return new CommandDispatchResult(true, "ok");
        }

        public CommandDispatchResult SendKeyboardMouse(int mouseX, int mouseY, int mouseZ, bool leftDown, bool rightDown, uint keyboardValue, bool midDown)
        {
            Calls.Add($"Kbd:{mouseX},{mouseY}");
            return new CommandDispatchResult(true, "ok");
        }

        public CommandDispatchResult SendCustomControl(byte[] data)
        {
            Calls.Add($"Custom:{data.Length}");
            return new CommandDispatchResult(true, "ok");
        }
    }

    [Fact]
    public void DeduplicatesHighValueCommandsAcrossPrimaryAndReplicaWithinWindow()
    {
        var now = 10.0;
        var inner = new RecordingTransport();
        var arbiter = new CommandArbiter(inner, "pri-0001", () => now);
        var primaryTransport = new ArbitratedCommandTransport(arbiter, "pri-0001");

        // Primary purchases ammo; Replica sends identical PurchaseAmmo within 1.5s -> deduplicated.
        Assert.True(primaryTransport.PurchaseAmmo(20, 17).Accepted);

        now = 10.6;
        var replicaAmmo = new CommandEnvelope(
            "corr-1",
            CommandArbiter.BuildPurchaseAmmoKey(20, 17),
            "sec-0002",
            RelayCommandKind.PurchaseAmmo,
            RelayProtocol.EncodePurchaseAmmoPayload(20, 17),
            1000);
        var dupResult = arbiter.DispatchEnvelope(replicaAmmo);
        Assert.False(dupResult.Accepted);
        Assert.Equal(CommandArbiter.DuplicateCommandRejectedMessage, dupResult.Message);

        // Different amount or kind is allowed immediately.
        Assert.True(primaryTransport.PurchaseAmmo(30, 17).Accepted);
        Assert.True(primaryTransport.RemoteExchange(RemoteExchangeKind.Ammo).Accepted);

        now = 11.2;
        var replicaExchange = new CommandEnvelope(
            "corr-2",
            CommandArbiter.BuildRemoteExchangeKey(RemoteExchangeKind.Ammo),
            "sec-0002",
            RelayCommandKind.RemoteExchange,
            RelayProtocol.EncodeRemoteExchangePayload(RemoteExchangeKind.Ammo),
            1100);
        var dupExchange = arbiter.DispatchEnvelope(replicaExchange);
        Assert.False(dupExchange.Accepted);
        Assert.Equal(CommandArbiter.DuplicateCommandRejectedMessage, dupExchange.Message);

        // After 1.5 s window expires, identical command is allowed again.
        now = 12.2;
        Assert.True(arbiter.DispatchEnvelope(replicaAmmo).Accepted);
        Assert.Equal(4, inner.Calls.Count);
    }

    [Fact]
    public void ArbitratesKeyboardMouseAndCustomControlLeasesWithTtlExpiry()
    {
        var now = 100.0;
        var inner = new RecordingTransport();
        var arbiter = new CommandArbiter(inner, "pri-0001", () => now);
        var primaryTransport = new ArbitratedCommandTransport(arbiter, "pri-0001");
        var ownerChanges = new List<string>();
        arbiter.OwnerChanged += owner => ownerChanges.Add(owner);

        // Keyboard/mouse strictly restricted to Primary.
        Assert.True(primaryTransport.SendKeyboardMouse(10, -5, 0, true, false, 0, false).Accepted);
        var secKbd = new CommandEnvelope(
            string.Empty,
            string.Empty,
            "sec-0002",
            RelayCommandKind.SendKeyboardMouse,
            RelayProtocol.EncodeKeyboardMousePayload(10, -5, 0, true, false, 0, false),
            100);
        Assert.False(arbiter.DispatchEnvelope(secKbd).Accepted);

        // CustomControl defaults to Primary; Replica cannot send until acquiring lease.
        Assert.True(primaryTransport.SendCustomControl(new byte[] { 1, 2, 3 }).Accepted);
        var secCustom = new CommandEnvelope(
            string.Empty,
            string.Empty,
            "sec-0002",
            RelayCommandKind.SendCustomControl,
            new byte[] { 4, 5, 6 },
            101);
        Assert.False(arbiter.DispatchEnvelope(secCustom).Accepted);

        // Replica acquires lease -> Primary blocked, Replica accepted, OwnerChanged notified.
        Assert.True(arbiter.AcquireCustomControlLease("sec-0002"));
        Assert.Equal("sec-0002", arbiter.CustomControlOwnerId);
        Assert.False(primaryTransport.SendCustomControl(new byte[] { 1, 2, 3 }).Accepted);
        Assert.True(arbiter.DispatchEnvelope(secCustom).Accepted);

        // Advance time by 3.0 s TTL -> automatically reclaims back to Primary.
        now = 103.1;
        Assert.Equal("pri-0001", arbiter.CustomControlOwnerId);
        Assert.False(arbiter.DispatchEnvelope(secCustom).Accepted);
        Assert.True(primaryTransport.SendCustomControl(new byte[] { 7, 8 }).Accepted);

        // Explicit release also returns ownership immediately.
        Assert.True(arbiter.AcquireCustomControlLease("sec-0002"));
        Assert.True(arbiter.ReleaseCustomControlLease("sec-0002"));
        Assert.Equal("pri-0001", arbiter.CustomControlOwnerId);
        Assert.Equal(new[] { "sec-0002", "pri-0001", "sec-0002", "pri-0001" }, ownerChanges);
    }
}
