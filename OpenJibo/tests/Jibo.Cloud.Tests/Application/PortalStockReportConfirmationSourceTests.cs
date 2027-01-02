using System.Text.Json;
using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Application.Services;
using Jibo.Cloud.Api.Hosting;
using Jibo.Cloud.Tests.Api;
using Jibo.Cloud.Domain.Models;
using Jibo.Cloud.Infrastructure.Persistence;
using Jibo.Cloud.Infrastructure.Content;
using Jibo.Runtime.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using Jibo.Cloud.Tests.Protocol;
using Microsoft.Extensions.Configuration;
using Moq;

namespace Jibo.Cloud.Tests.Application;

public sealed class PortalStockReportConfirmationSourceTests
{
    [Fact]
    public async Task StockHubAndSignedOwnerConfirmationResolveTheEnrolledMember()
    {
        using var fixture = new Fixture();
        var challenge = Assert.IsType<string>(await fixture.RequestAsync());
        Assert.Null(await fixture.ResolveMemberAsync());
        Assert.False(await fixture.Source.ConfirmAsync(challenge, fixture.OtherAccountToken));
        Assert.False(await fixture.Source.ConfirmAsync(challenge, fixture.OwnerToken + "x"));
        Assert.False(await fixture.Source.ConfirmAsync(challenge, fixture.Portal.CreateAdministratorSession().Token));
        Assert.False(await fixture.Source.ConfirmAsync(challenge,
            fixture.Portal.CreateSession(fixture.Identity.DeviceId, fixture.Identity.DeviceId).Token));
        Assert.Null(await fixture.ResolveMemberAsync());

        Assert.True(await fixture.Source.ConfirmAsync(challenge, fixture.OwnerToken));
        Assert.False(await fixture.Source.ConfirmAsync(challenge, fixture.OwnerToken));
        Assert.Equal(fixture.Member.Id, await fixture.ResolveMemberAsync());
        Assert.Null(await fixture.Source.ReadAsync(fixture.HubToken, Guid.NewGuid().ToString("N"), default));
        Assert.Null(await fixture.Source.ReadAsync(fixture.HubToken + "x", fixture.TurnId, default));
    }

    [Theory]
    [InlineData("logout")]
    [InlineData("transfer")]
    [InlineData("removed-member")]
    [InlineData("enrollment-removed")]
    [InlineData("new-listen")]
    [InlineData("lost-listen")]
    [InlineData("new-turn")]
    [InlineData("expiry")]
    [InlineData("alias-reauthorized")]
    public async Task PreviouslyConfirmedReportsStopWhenAuthorityChanges(string change)
    {
        using var fixture = new Fixture();
        var challenge = Assert.IsType<string>(await fixture.RequestAsync());
        Assert.True(await fixture.Source.ConfirmAsync(challenge, fixture.OwnerToken));
        Assert.Equal(fixture.Member.Id, await fixture.ResolveMemberAsync());

        switch (change)
        {
            case "logout":
                fixture.Portal.RevokeSession(fixture.OwnerToken);
                break;
            case "transfer":
                fixture.Store.LinkUserToDevice(fixture.Other.Id, fixture.Identity.DeviceId, "test owner transfer");
                break;
            case "removed-member":
                fixture.Store.RemoveLoopMember(fixture.Loop.LoopId, fixture.Member.Id);
                break;
            case "enrollment-removed":
                fixture.Store.SetMemberEnrollment(fixture.Loop.LoopId, fixture.Member.Id, false, false);
                break;
            case "new-listen":
                fixture.ListenBinding = Enumerable.Repeat((byte)8, 32).ToArray();
                break;
            case "lost-listen":
                fixture.ListenBinding = null;
                break;
            case "new-turn":
                fixture.TurnCurrent = false;
                break;
            case "expiry":
                fixture.Clock.Now = fixture.Clock.Now.AddSeconds(31);
                break;
            case "alias-reauthorized":
                Assert.True(fixture.Source.EnrollOwner(fixture.OwnerToken, fixture.Identity, fixture.Loop.LoopId,
                    "different-alias", fixture.Member.Id));
                break;
        }

        Assert.Null(await fixture.ResolveMemberAsync());
    }

    [Fact]
    public async Task WireClaimsAndCompatibilityHubTokensCannotCreateConfirmationRequests()
    {
        using var fixture = new Fixture();
        Assert.False(fixture.Source.EnrollOwner(fixture.OtherAccountToken, fixture.Identity, fixture.Loop.LoopId,
            Fixture.Alias, fixture.Member.Id));
        Assert.Null(await fixture.RequestAsync(alias: "unreviewed-alias"));
        Assert.Null(await fixture.RequestAsync(token: fixture.Store.IssueHubToken(fixture.Identity.DeviceId)));
        Assert.Null(await fixture.RequestAsync(turnId: "client-transaction-id"));
        Assert.Null(await fixture.RequestAsync(loopId: "another-loop"));
        Assert.NotNull(await fixture.RequestAsync());
        Assert.Null(await fixture.RequestAsync());
    }

    [Fact]
    public async Task SupersededTurnsReleaseConfirmationCapacityWithoutWaitingForExpiry()
    {
        using var fixture = new Fixture();
        string? first = null, last = null;
        var activeTurn = string.Empty;
        for (var index = 0; index < 140; index++)
        {
            var turn = Guid.NewGuid().ToString("N");
            activeTurn = turn;
            last = await fixture.RequestAsync(turnId: turn, isTurnCurrent: () => activeTurn == turn);
            Assert.NotNull(last);
            first ??= last;
        }

        Assert.False(await fixture.Source.ConfirmAsync(first!, fixture.OwnerToken));
        Assert.True(await fixture.Source.ConfirmAsync(last!, fixture.OwnerToken));
    }

    [Fact]
    public async Task OwnershipChangeDuringListenValidationPreventsConfirmation()
    {
        using var fixture = new Fixture();
        var challenge = Assert.IsType<string>(await fixture.RequestAsync());
        fixture.OnLeaseRead = () =>
            fixture.Store.LinkUserToDevice(fixture.Other.Id, fixture.Identity.DeviceId, "test owner transfer");

        Assert.False(await fixture.Source.ConfirmAsync(challenge, fixture.OwnerToken));
        Assert.Null(await fixture.Source.ReadAsync(fixture.HubToken, fixture.TurnId, default));
    }

    [Fact]
    public async Task DisposedNativeListenLeaseRetiresAConfirmedTurn()
    {
        using var fixture = new Fixture();
        var store = HubChannelLeasePolicyTests.WorkingStore();
        using var leasePolicy = new HubChannelLeasePolicy(store.Object, Enumerable.Repeat((byte)42, 32).ToArray());
        await using var lease = (await leasePolicy.AcquireAsync(fixture.HubToken, HubChannel.Listen, default))!;
        fixture.ReadBinding = lease.CreatePairingSessionBindingAsync;
        fixture.ListenBinding = await lease.CreatePairingSessionBindingAsync(default);
        Assert.NotNull(fixture.ListenBinding);

        var challenge = Assert.IsType<string>(await fixture.RequestAsync());
        Assert.True(await fixture.Source.ConfirmAsync(challenge, fixture.OwnerToken));
        Assert.Equal(fixture.Member.Id, await fixture.ResolveMemberAsync());

        await lease.DisposeAsync();
        Assert.Null(await fixture.ResolveMemberAsync());
    }

    [Theory]
    [InlineData("none", true)]
    [InlineData("protocol-owned-loop", true)]
    [InlineData("refresh-grant", true)]
    [InlineData("logout", false)]
    [InlineData("transfer-during-transport", false)]
    [InlineData("unenroll-during-transport", false)]
    [InlineData("expire-lease-during-transport", false)]
    public async Task StockReportUsesPortalApprovalAndChecksItAgainAtSend(string revocation, bool expectedSend)
    {
        using var fixture = new Fixture(protocolOwnedLoop: revocation == "protocol-owned-loop");
        var issued = Assert.IsType<CloudSession>(fixture.Store.FindIssuedToken(fixture.HubToken));
        Assert.True(HubTokenCredentialBinding.TryRead(issued.Metadata, out var original));
        fixture.Store.BindAwsCredentialFingerprint(fixture.Identity.DeviceId, original!.CredentialFingerprint,
            "offline explicit device binding");

        var calendar = new Mock<ICalendarReportProvider>(MockBehavior.Strict);
        calendar.Setup(provider => provider.GetReportAsync(
                It.Is<TurnContext>(turn => (string?)turn.Attributes["personId"] == fixture.Member.Id),
                It.IsAny<CancellationToken>())).ReturnsAsync(new CalendarReportSnapshot(
                    ["fixture-only appointment"], ["all day"], []));
        var interaction = new JiboInteractionService(
            new JiboExperienceContentCache(new InMemoryJiboExperienceContentRepository()),
            new DefaultJiboRandomizer(), new InMemoryPersonalMemoryStore(), calendarReportProvider: calendar.Object,
            cloudStateStore: fixture.Store, privateReportSpeakerVerifier: fixture.Verifier);
        var finalizer = new WebSocketTurnFinalizationService(new DemoConversationBroker(interaction),
            new DefaultSttStrategySelector([]), new NullTurnTelemetrySink(),
            NullLogger<WebSocketTurnFinalizationService>.Instance, cloudStateStore: fixture.Store,
            privateReportSpeakerVerifier: fixture.Verifier);
        var service = new JiboWebSocketService(fixture.Store, new NullWebSocketTelemetrySink(), finalizer);
        var prompt = new Mock<IStockReportConfirmationPrompter>(MockBehavior.Strict);
        prompt.Setup(p => p.RequestOwnerConfirmationAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string id, CancellationToken cancellation) =>
                Assert.True(await fixture.Source.ConfirmAsync(id, fixture.OwnerToken, cancellation)));

        using var authority = AmbientStockReportConfirmation.Bind(new StockReportListenAuthority(fixture.Identity,
            _ => Task.FromResult(fixture.ListenBinding), prompt.Object,
            start => fixture.ListenLeaseCurrent ? start() : ValueTask.FromResult(false)));
        Task<IReadOnlyList<WebSocketReply>> SendAsync(string text) => service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            ConnectionId = "offline-stock-listen", HostName = "neohub.openjibo.com",
            Kind = "neo-hub-listen", Path = "/listen", Token = fixture.HubToken, Text = text
        });
        await SendAsync(JsonSerializer.Serialize(new
        {
            type = "CONTEXT", transID = "stock-transaction",
            data = new { runtime = new { perception = new { speaker = Fixture.Alias }, location = new { timeZone = "UTC" } } }
        }));
        var replies = await SendAsync("""
            {"type":"CLIENT_NLU","transID":"stock-transaction","data":{"intent":"requestCalendar","text":""}}
            """);
        var report = Assert.Single(replies, reply => reply.Text?.Contains("fixture-only appointment") == true);
        Assert.NotNull(report.RevalidateBeforeSendAsync);
        if (revocation == "logout") fixture.Portal.RevokeSession(fixture.OwnerToken);
        if (revocation == "refresh-grant") fixture.Clock.Now += TimeSpan.FromSeconds(12);

        Task FinalTransportCheck(CancellationToken _)
        {
            if (revocation == "transfer-during-transport")
                fixture.Store.LinkUserToDevice(fixture.Other.Id, fixture.Identity.DeviceId, "fixture owner transfer");
            if (revocation == "unenroll-during-transport")
                fixture.Store.SetMemberEnrollment(fixture.Loop.LoopId, fixture.Member.Id, false, false);
            if (revocation == "expire-lease-during-transport")
                fixture.ListenLeaseCurrent = false;
            return Task.CompletedTask;
        }

        var sent = false;
        Assert.Equal(expectedSend, await report.SendAsync(() =>
        {
            sent = true;
            return ValueTask.CompletedTask;
        }, recheckTransport: FinalTransportCheck));
        Assert.Equal(expectedSend, sent);
        prompt.Verify(p => p.RequestOwnerConfirmationAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        calendar.VerifyAll();
    }

    [Fact]
    public async Task PortalLogoutWaitsForSendInitiationAndDoesNotWaitForTheSocketWrite()
    {
        using var fixture = new Fixture();
        using var startEntered = new ManualResetEventSlim();
        using var allowStart = new ManualResetEventSlim();
        using var logoutEntered = new ManualResetEventSlim();
        var write = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = fixture.Portal.TryGetSession(fixture.OwnerToken);
        Assert.NotNull(owner);
        var send = Task.Run(async () => await fixture.Portal.TryStartWithAccountSession(fixture.OwnerToken, owner.UserId!, () =>
        {
            startEntered.Set();
            Assert.True(allowStart.Wait(TimeSpan.FromSeconds(5)));
            return new ValueTask<bool>(write.Task);
        }));
        Assert.True(startEntered.Wait(TimeSpan.FromSeconds(5)));

        var logout = Task.Run(() =>
        {
            logoutEntered.Set();
            fixture.Portal.RevokeSession(fixture.OwnerToken);
        });
        try
        {
            Assert.True(logoutEntered.Wait(TimeSpan.FromSeconds(5)));
            Assert.NotSame(logout, await Task.WhenAny(logout, Task.Delay(50)));
        }
        finally
        {
            allowStart.Set();
        }

        await logout.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(send.IsCompleted);
        Assert.False(await fixture.Portal.TryStartWithAccountSession(fixture.OwnerToken, owner.UserId!,
            () => throw new InvalidOperationException("Revoked owner must not send.")));
        write.SetResult(true);
        Assert.True(await send.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private sealed class Fixture : IDisposable
    {
        public const string Alias = "stock-enrolled-alias";
        private readonly RuntimePairingCredentialEvidenceKey _key = RuntimePairingCredentialEvidenceTests.Key();
        internal StockPrivateReportSpeakerVerifier Verifier { get; }
        public TestClock Clock { get; } = new();
        public InMemoryCloudStateStore Store { get; }
        public PortalSessionService Portal { get; }
        public PortalStockReportConfirmationSource Source { get; }
        public RuntimeAccessIdentity Identity { get; } = new(Guid.NewGuid(), "stock-confirmation-fixture");
        public UserRecord Other { get; }
        public LoopRecord Loop { get; }
        public LoopMemberRecord Member { get; }
        public string OwnerToken { get; }
        public string OtherAccountToken { get; }
        public string HubToken { get; }
        public string TurnId { get; } = Guid.NewGuid().ToString("N");
        public bool TurnCurrent { get; set; } = true;
        public bool ListenLeaseCurrent { get; set; } = true;
        public byte[]? ListenBinding { get; set; } = Enumerable.Repeat((byte)7, 32).ToArray();
        public Action? OnLeaseRead { get; set; }
        public Func<CancellationToken, Task<byte[]?>>? ReadBinding { get; set; }

        public Fixture(bool protocolOwnedLoop = false)
        {
            var credential = TrustedProtocolCredentialRegistryTests.A;
            var registry = TrustedProtocolCredentialRegistryTests.Registry(_key, credential);
            Store = TrustedProtocolCredentialRegistryTests.Store(registry);
            Portal = new PortalSessionService(new ConfigurationBuilder().Build(), Clock);
            var owner = Store.CreateUser("owner@example.test", "fixture-owner-passphrase", "Casey", null)!;
            Other = Store.CreateUser("other@example.test", "fixture-other-passphrase", "Jamie", null)!;
            OwnerToken = Portal.CreateAccountSession(owner.Email, owner.Id).Token;
            OtherAccountToken = Portal.CreateAccountSession(Other.Email, Other.Id).Token;
            var device = Store.GetOrCreateDevice(Identity.DeviceId, "1.9.2", null);
            Store.LinkUserToDevice(owner.Id, Identity.DeviceId, "verified fixture claim");
            var loopAccount = protocolOwnedLoop ? Store.GetAccount().AccountId : owner.Id;
            Loop = Store.AddLoop("Home", loopAccount, device.RobotId, device.RobotId);
            Member = Store.AddLoopMember(Loop.LoopId, loopAccount, owner.Email, "Casey", null, null, null, false, "owner");
            Store.SetMemberEnrollment(Loop.LoopId, Member.Id, true, null);

            var request = AwsSigV4RequestVerifierTests.Sign(
                new AccountProfile { AccessKeyId = credential.AccessKeyId, SecretAccessKey = credential.SecretAccessKey },
                JsonSerializer.Serialize(new { deviceId = Identity.DeviceId }), DateTimeOffset.UtcNow,
                ["host", "x-amz-content-sha256", "x-amz-date"], region: "api",
                target: "Account_20151111.CreateHubToken");
            var auth = new CloudAuthProtocolHandler(Store,
                awsSigV4Verifier: new(Store, trustedCredentials: registry), pairingCredentialKey: _key);
            var response = auth.HandleAccount("CreateHubToken", request);
            Assert.Equal(200, response.StatusCode);
            using var payload = JsonDocument.Parse(response.BodyText);
            HubToken = payload.RootElement.GetProperty("token").GetString()!;
            var issued = Assert.IsType<CloudSession>(Store.FindIssuedToken(HubToken));
            Assert.True(HubTokenCredentialBinding.TryRead(issued.Metadata, out var credentialBinding));
            Assert.False(credentialBinding!.OperationAuthenticated);
            var evidence = Assert.IsType<RuntimePairingCredentialEvidence>(RuntimePairingCredentialEvidence.Read(issued.Metadata));
            var access = new Mock<IRuntimeAccessClient>(MockBehavior.Strict);
            access.SetupGet(a => a.Enabled).Returns(true);
            access.SetupGet(a => a.IsReady).Returns(true);
            access.Setup(a => a.ResolveIdentity(evidence)).Returns(Identity);
            access.Setup(a => a.AuthorizeAsync(evidence,
                    It.Is<byte[]>(binding => ListenBinding != null && binding.SequenceEqual(ListenBinding)),
                    "hub-listen", It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Clock.GetUtcNow().AddSeconds(10));
            Source = new PortalStockReportConfirmationSource(Store, Portal, _key, registry, access.Object, Clock);
            Assert.True(Source.EnrollOwner(OwnerToken, Identity, Loop.LoopId, Alias, Member.Id));
            Verifier = new StockPrivateReportSpeakerVerifier(Store, registry, _key, access.Object, Source, Clock);
        }

        public Task<string?> RequestAsync(string? alias = null, string? token = null, string? turnId = null,
            string? loopId = null, Func<bool>? isTurnCurrent = null) =>
            Source.RequestAsync(token ?? HubToken, turnId ?? TurnId, Identity, loopId ?? Loop.LoopId, alias ?? Alias,
                isTurnCurrent ?? (() => TurnCurrent), cancellation =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    OnLeaseRead?.Invoke();
                    return ReadBinding is { } read ? read(cancellation) : Task.FromResult(ListenBinding);
                }, start => ListenLeaseCurrent ? start() : ValueTask.FromResult(false));

        public Task<string?> ResolveMemberAsync() =>
            Verifier.ResolveMemberAsync(HubToken, Identity.DeviceId, Loop.LoopId, Alias, TurnId);

        public void Dispose() => _key.Dispose();
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
