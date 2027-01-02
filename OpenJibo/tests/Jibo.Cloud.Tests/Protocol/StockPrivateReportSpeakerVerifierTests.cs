using System.Text.Json;
using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Application.Services;
using Jibo.Cloud.Domain.Models;
using Jibo.Cloud.Infrastructure.Persistence;
using Moq;

namespace Jibo.Cloud.Tests.Protocol;

public sealed class StockPrivateReportSpeakerVerifierTests
{
    [Theory]
    [InlineData("verified", true)]
    [InlineData("hub-token-retired-before-send", true)]
    [InlineData("no-confirmation", false)]
    [InlineData("another-turn", false)]
    [InlineData("unknown-alias", false)]
    [InlineData("other-loop", false)]
    [InlineData("other-device", false)]
    [InlineData("expired-confirmation", false)]
    [InlineData("revoked-access", false)]
    [InlineData("ended-listen-lease", false)]
    [InlineData("confirmation-revoked-during-check", false)]
    [InlineData("unassigned-credential", false)]
    [InlineData("no-dedicated-credentials", false)]
    [InlineData("unrelated-ready-registry", false)]
    public async Task StockHubCredentialAndIndependentConfirmationAreBothRequired(string scenario, bool allowed)
    {
        using var key = RuntimePairingCredentialEvidenceTests.Key();
        var registry = TrustedProtocolCredentialRegistryTests.Registry(key, TrustedProtocolCredentialRegistryTests.A);
        var store = TrustedProtocolCredentialRegistryTests.Store(registry);
        const string device = "study-fixture";
        const string loop = "loop-fixture";
        const string turn = "server-turn-fixture";
        const string alias = "stock-looper-fixture";
        const string member = "canonical-member-fixture";
        var now = DateTimeOffset.UtcNow;
        var credential = TrustedProtocolCredentialRegistryTests.A;
        var request = AwsSigV4RequestVerifierTests.Sign(
            new AccountProfile { AccessKeyId = credential.AccessKeyId, SecretAccessKey = credential.SecretAccessKey },
            JsonSerializer.Serialize(new { deviceId = device }), now,
            ["host", "x-amz-content-sha256", "x-amz-date"], region: "api",
            target: "Account_20151111.CreateHubToken");
        var auth = new CloudAuthProtocolHandler(store,
            awsSigV4Verifier: new(store, trustedCredentials: registry), pairingCredentialKey: key);
        var response = await auth.HandleAccountAsync("CreateHubToken", request);
        Assert.Equal(200, response.StatusCode);
        using var payload = JsonDocument.Parse(response.BodyText);
        var token = payload.RootElement.GetProperty("token").GetString()!;
        var issued = Assert.IsType<CloudSession>(store.FindIssuedToken(token));
        Assert.True(HubTokenCredentialBinding.TryRead(issued.Metadata, out var credentialBinding));
        Assert.False(credentialBinding!.OperationAuthenticated);
        var evidence = Assert.IsType<RuntimePairingCredentialEvidence>(RuntimePairingCredentialEvidence.Read(issued.Metadata));
        var robot = Guid.NewGuid();
        var identity = new RuntimeAccessIdentity(robot, scenario == "unassigned-credential" ? "other-device" : device);
        var access = new Mock<IRuntimeAccessClient>(MockBehavior.Strict);
        access.SetupGet(a => a.Enabled).Returns(true);
        access.SetupGet(a => a.IsReady).Returns(true);
        access.Setup(a => a.ResolveIdentity(evidence)).Returns(identity);
        var binding = Enumerable.Repeat((byte)7, 32).ToArray();
        var confirmation = new InMemoryStockReportConfirmationStore(TimeProvider.System);
        var listenCurrent = true;
        if (scenario != "no-confirmation")
        {
            var recorded = confirmation.RecordConfirmedTurn(token, turn, new StockReportConfirmation(
                robot, device, loop, alias, member, binding,
                now.AddSeconds(scenario == "expired-confirmation" ? -5 : 25)), () => listenCurrent,
                start => listenCurrent ? start() : ValueTask.FromResult(false));
            Assert.Equal(scenario != "expired-confirmation", recorded);
        }

        access.Setup(a => a.AuthorizeAsync(evidence, It.Is<byte[]>(value => value.SequenceEqual(binding)),
                "hub-listen", It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (scenario == "confirmation-revoked-during-check") confirmation.RevokeTurn(token, turn);
                return Task.FromResult<DateTimeOffset?>(scenario == "revoked-access" ? null : now.AddMinutes(1));
            });
        var verificationRegistry = scenario switch
        {
            "no-dedicated-credentials" => TrustedProtocolCredentialRegistryTests.Registry(key),
            "unrelated-ready-registry" => TrustedProtocolCredentialRegistryTests.Registry(key,
                TrustedProtocolCredentialRegistryTests.B),
            _ => registry
        };
        var verifier = new StockPrivateReportSpeakerVerifier(store, verificationRegistry,
            key, access.Object, confirmation, TimeProvider.System);
        if (scenario == "ended-listen-lease") listenCurrent = false;
        var resolved = await verifier.ResolveMemberAsync(token,
            scenario == "other-device" ? "other-device" : device,
            scenario == "other-loop" ? "other-loop" : loop,
            scenario == "unknown-alias" ? "other-alias" : alias,
            scenario == "another-turn" ? "other-turn" : turn);
        Assert.Equal(allowed ? member : null, resolved);
        if (scenario == "hub-token-retired-before-send")
        {
            var approval = await verifier.ResolveApprovalAsync(token, device, loop, alias, turn, default);
            Assert.NotNull(approval);
            Assert.True(await verifier.TryStartApprovedSend(token, turn, approval,
                () => ValueTask.FromResult(true)));
            store.ResetRobotIdentityAssociations();
            Assert.False(await verifier.TryStartApprovedSend(token, turn, approval,
                () => throw new InvalidOperationException("A retired token must not initiate delivery.")));
        }
    }
    [Fact]
    public async Task LeaseGuardAtInitiationCanRefuseAnOtherwiseCurrentConfirmation()
    {
        var source = new InMemoryStockReportConfirmationStore(TimeProvider.System);
        var confirmation = new StockReportConfirmation(Guid.NewGuid(), "robot", "loop", "speaker", "member",
            new byte[32], DateTimeOffset.UtcNow.AddSeconds(25));
        var leaseCurrent = true;
        Assert.True(source.RecordConfirmedTurn("hub-token", "turn", confirmation, () => true,
            start => leaseCurrent ? start() : ValueTask.FromResult(false)));
        var proof = Assert.IsType<StockReportConfirmation>(await source.ReadAsync("hub-token", "turn", default));
        leaseCurrent = false;
        Assert.False(await source.TryStartConfirmedSend("hub-token", "turn", proof,
            () => throw new InvalidOperationException("The ended lease must not initiate delivery.")));
    }

    [Fact]
    public async Task CustomGuardCannotDeferSendInitiationPastTheAuthorityScope()
    {
        var allowDeferredInvocation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var initiated = false;
        var result = PrivateReportSendInitiation.TryStart(async start =>
        {
            await allowDeferredInvocation.Task;
            return await start();
        }, () =>
        {
            initiated = true;
            return ValueTask.FromResult(true);
        });

        allowDeferredInvocation.SetResult();
        Assert.False(await result);
        Assert.False(initiated);
    }

    [Fact]
    public async Task ReplacingAnApprovalWithIdenticalDetailsCannotAuthorizeTheOriginalReply()
    {
        var source = new InMemoryStockReportConfirmationStore(TimeProvider.System);
        var confirmation = new StockReportConfirmation(Guid.NewGuid(), "robot", "loop", "speaker", "member",
            new byte[32], DateTimeOffset.UtcNow.AddSeconds(25));
        Assert.True(source.RecordConfirmedTurn("hub-token", "turn", confirmation, () => true, start => start()));
        var original = Assert.IsType<StockReportConfirmation>(await source.ReadAsync("hub-token", "turn", default));
        source.RevokeTurn("hub-token", "turn");
        Assert.True(source.RecordConfirmedTurn("hub-token", "turn", confirmation, () => true, start => start()));
        var replacement = Assert.IsType<StockReportConfirmation>(await source.ReadAsync("hub-token", "turn", default));

        Assert.NotEqual(original.ApprovalId, replacement.ApprovalId);
        Assert.False(await source.TryStartConfirmedSend("hub-token", "turn", original,
            () => throw new InvalidOperationException("Replaced approval must not send.")));
        Assert.True(await source.TryStartConfirmedSend("hub-token", "turn", replacement, () => ValueTask.FromResult(true)));
    }

}
