using RouterBalancing.SocketOwner.Handoff;

namespace router_balancing_test.SocketOwner;

/// <summary>Kiểm tra thứ tự seal/activate và rollback của HandoffSession.</summary>
public sealed class HandoffSessionTests
{
    [Fact]
    public void Activation_RequiresCertificateForSameHandoff()
    {
        var session = CreateSession();
        session.MarkReady();
        session.BeginIngressCutover();

        Assert.Throws<ArgumentNullException>(() => session.BeginActivation(null!));

        var certificate = Certificate(session, revision: 1);
        session.BeginActivation(certificate);
        Assert.Equal(HandoffLifecycleState.Activating, session.State);
        Assert.Same(certificate, session.DrainCertificate);
    }

    [Fact]
    public void Activation_RejectsCertificateFromAnotherHandoff()
    {
        var session = CreateSession();
        session.MarkReady();
        session.BeginIngressCutover();
        var wrong = new DrainCertificate(
            Guid.NewGuid(), session.HandoffEpoch, session.OldGenerationId, 1, 1);

        Assert.Throws<InvalidOperationException>(() => session.BeginActivation(wrong));
    }

    [Fact]
    public void RollbackAndActivationCommit_AreMutuallyExclusive()
    {
        var session = CreateSession();
        session.MarkReady();
        session.BeginIngressCutover();
        session.BeginActivation(Certificate(session, revision: 1));
        session.CommitActivation();

        Assert.NotNull(session.ActivationCommittedAt);
        Assert.Equal(HandoffLifecycleState.Completing, session.State);
        Assert.Throws<InvalidOperationException>(() => session.BeginRollback());
    }

    private static HandoffSession CreateSession() => new(
        handoffId: Guid.NewGuid(),
        handoffEpoch: 7,
        oldGenerationId: Guid.NewGuid(),
        newGenerationId: Guid.NewGuid());

    private static DrainCertificate Certificate(HandoffSession session, ulong revision) =>
        new(session.HandoffId, session.HandoffEpoch, session.OldGenerationId, 9, revision);
}
