using System;
using RmClient.Core.Settings;
using RmClient.Core.State;

namespace RmClient.Transport.MultiClient;

public interface ICoordinationTransport : IDisposable
{
    TeamSyncMode Mode { get; }
    bool IsActive { get; }
    string StatusText { get; }

    void Start();
    void Stop();
    void PublishMacro(TacticalMacroSignal signal);
    void PublishLocalAim(PeerAimSummary summary);
}
