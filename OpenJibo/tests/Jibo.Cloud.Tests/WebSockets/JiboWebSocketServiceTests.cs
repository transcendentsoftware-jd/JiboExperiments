using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Application.Services;
using Jibo.Cloud.Domain.Models;
using Jibo.Cloud.Infrastructure.Content;
using Jibo.Cloud.Infrastructure.Persistence;
using Jibo.Cloud.Tests.Fixtures;
using Jibo.Runtime.Abstractions;
using Moq;

namespace Jibo.Cloud.Tests.WebSockets;

public sealed class JiboWebSocketServiceTests
{
    private readonly JiboWebSocketService _service;
    private readonly InMemoryCloudStateStore _store;

    public JiboWebSocketServiceTests()
    {
        _store = new InMemoryCloudStateStore();
        var contentRepository = new InMemoryJiboExperienceContentRepository();
        var contentCache = new JiboExperienceContentCache(contentRepository);
        var conversationBroker = new DemoConversationBroker(new JiboInteractionService(contentCache,
            new LastItemRandomizer(), new InMemoryPersonalMemoryStore()));
        var sttSelector = new DefaultSttStrategySelector(
        [
            new SyntheticBufferedAudioSttStrategy()
        ]);
        var sink = new NullTurnTelemetrySink();
        var turnFinalizationService = new WebSocketTurnFinalizationService(conversationBroker,
            sttSelector,
            sink);

        _service = new JiboWebSocketService(
            _store,
            new NullWebSocketTelemetrySink(),
            turnFinalizationService);
    }

    [Fact]
    public async Task BinaryAudio_RejectsOversizedFrameWithoutRetainingPayload()
    {
        var token = _store.IssueHubToken("audio-limit-robot");
        var session = _store.OpenSession("neo-hub-listen", null, token, "neo-hub.jibo.com", "/listen");
        session.TurnState.SawListen = true;
        session.TurnState.SawContext = true;
        session.TurnState.AwaitingTurnCompletion = true;

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Binary = new byte[1024 * 1024 + 1]
        });

        var active = Assert.IsType<CloudSession>(_store.FindActiveSessionByToken(token));
        Assert.Empty(replies);
        Assert.Equal(0, active.TurnState.BufferedAudioBytes);
        Assert.Empty(active.TurnState.BufferedAudioFrames);
        Assert.False(active.TurnState.AwaitingTurnCompletion);
    }

    [Fact]
    public async Task ListenMessage_ReturnsSyntheticListenEosAndSkillAction()
    {
        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-test-token",
            Text = """{"type":"LISTEN","transID":"trans-hello","data":{"text":"hello jibo","rules":["wake-word"]}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));
        Assert.Equal(75, replies[2].DelayMs);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("hello jibo",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("hello",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.True(listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skipSurprises")
            .GetBoolean());

        using var eosPayload = JsonDocument.Parse(replies[1].Text!);
        Assert.True(eosPayload.RootElement.TryGetProperty("ts", out _));
        Assert.StartsWith("mid-", eosPayload.RootElement.GetProperty("msgID").GetString());
        Assert.Equal("trans-hello", eosPayload.RootElement.GetProperty("transID").GetString());
        Assert.Equal(JsonValueKind.Object, eosPayload.RootElement.GetProperty("data").ValueKind);

        using var skillPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.StartsWith("mid-", skillPayload.RootElement.GetProperty("msgID").GetString());
        var meta = skillPayload.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp")
            .GetProperty("config")
            .GetProperty("play")
            .GetProperty("meta");
        Assert.False(meta.TryGetProperty("intent", out _));
        Assert.False(meta.TryGetProperty("transcript", out _));
    }

    [Fact]
    public async Task IdleWatchdog_ClosesStalledListenWithEos()
    {
        var envelope = new WebSocketMessageEnvelope
        {
            ConnectionId = "connection-idle-watchdog",
            HostName = "neohub.openjibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-idle-watchdog-token",
            Text =
                """{"type":"LISTEN","transID":"trans-idle-watchdog","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        };

        var setupReplies = await _service.HandleMessageAsync(envelope);
        Assert.Empty(setupReplies);

        var session = _store.FindSessionByToken(envelope.Token!);
        Assert.NotNull(session);
        session.TurnState.ListenOpenedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(10);

        var replies = await _service.HandleIdleAsync(session, envelope);

        Assert.Contains(replies, reply => string.Equals(ReadReplyType(reply), "EOS", StringComparison.Ordinal));
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.False(session.TurnState.SawListen);
        Assert.Equal("no-input", session.LastListenType);
    }

    [Fact]
    public async Task Listen_CloudVersion_DoesNotOpenFollowUpAndClosesLateTailListen()
    {
        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-cloud-version-token",
            Text =
                """{"type":"LISTEN","transID":"trans-cloud-version","data":{"text":"What's your cloud version?","hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("cloud_version",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.True(listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skipSurprises")
            .GetBoolean());

        using var skillPayload = JsonDocument.Parse(replies[2].Text!);
        var esml = skillPayload.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp")
            .GetProperty("config")
            .GetProperty("play")
            .GetProperty("esml")
            .GetString();
        Assert.Equal(
            $"<speak><es cat='neutral' filter='!ssa-only, !sfx-only' endNeutral='true'>My cloud version is {OpenJiboCloudBuildInfo.Version.Replace(".", " dot ")}.</es></speak>",
            esml);
        Assert.DoesNotContain("Jibo", esml, StringComparison.OrdinalIgnoreCase);

        var session = _store.FindSessionByToken("hub-cloud-version-token");
        Assert.NotNull(session);
        Assert.Equal("cloud_version", session.LastIntent);
        Assert.False(session.FollowUpOpen);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.False(session.TurnState.SawListen);
        Assert.True(session.TurnState.IgnoreAdditionalAudioUntilUtc > DateTimeOffset.UtcNow.AddSeconds(6));
        Assert.True(session.TurnState.IgnoreLateListenSetupUntilUtc > DateTimeOffset.UtcNow);
        Assert.True(session.TurnState.IgnoreLateListenSetupUntilUtc < DateTimeOffset.UtcNow.AddSeconds(3));

        session.TurnState.IgnoreLateListenSetupUntilUtc = DateTimeOffset.UtcNow.AddSeconds(1);
        session.TurnState.IgnoreAdditionalAudioUntilUtc = DateTimeOffset.UtcNow.AddSeconds(5);

        var guardedListenReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-cloud-version-token",
            Text =
                """{"type":"LISTEN","transID":"trans-cloud-version","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        Assert.Equal(3, guardedListenReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(guardedListenReplies[0]));
        Assert.Equal("EOS", ReadReplyType(guardedListenReplies[1]));
        Assert.Equal("SKILL_REDIRECT", ReadReplyType(guardedListenReplies[2]));
        using (var lateListenPayload = JsonDocument.Parse(guardedListenReplies[0].Text!))
        {
            Assert.Equal("trans-cloud-version",
                lateListenPayload.RootElement.GetProperty("transID").GetString());
            Assert.Equal("launch",
                lateListenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules")[0]
                    .GetString());
        }

        Assert.Equal("trans-cloud-version", session.TurnState.TransId);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.False(session.TurnState.SawListen);

        var tailAudioReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-cloud-version-token",
            Binary = new byte[4096]
        });

        Assert.Empty(tailAudioReplies);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
        Assert.Equal(0, session.TurnState.BufferedAudioChunkCount);

        session.TurnState.IgnoreLateListenSetupUntilUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1);

        var freshListenReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-cloud-version-token",
            Text =
                """{"type":"LISTEN","transID":"trans-cloud-version-fresh","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        Assert.Empty(freshListenReplies);
        Assert.Equal("trans-cloud-version-fresh", session.TurnState.TransId);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.True(session.TurnState.SawListen);
        Assert.Null(session.TurnState.IgnoreAdditionalAudioUntilUtc);
        Assert.Null(session.TurnState.IgnoreLateListenSetupUntilUtc);
    }

    [Fact]
    public async Task Listen_AfterClockCommand_AcceptsNewHotphraseListenWithinLateListenWindow()
    {
        var firstReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-then-hotphrase-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-then-hotphrase","data":{"text":"what time is it","hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        Assert.Equal(2, firstReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(firstReplies[0]));
        Assert.Equal("EOS", ReadReplyType(firstReplies[1]));
        Assert.DoesNotContain(firstReplies, reply =>
            string.Equals(ReadReplyType(reply), "SKILL_REDIRECT", StringComparison.Ordinal));

        var session = _store.FindSessionByToken("hub-clock-then-hotphrase-token");
        Assert.NotNull(session);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.True(session.TurnState.IgnoreLateListenSetupUntilUtc > DateTimeOffset.UtcNow);

        session.TurnState.IgnoreLateListenSetupUntilUtc = DateTimeOffset.UtcNow.AddSeconds(1);

        var setupReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-then-hotphrase-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-then-hotphrase-retry","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        Assert.Empty(setupReplies);
        Assert.Equal("trans-clock-then-hotphrase-retry", session.TurnState.TransId);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.True(session.TurnState.SawListen);

        var commandReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-then-hotphrase-token",
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-clock-then-hotphrase-retry","data":{"text":"what time is it"}}"""
        });

        Assert.Equal(2, commandReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(commandReplies[0]));
        Assert.Equal("EOS", ReadReplyType(commandReplies[1]));
        Assert.DoesNotContain(commandReplies, reply =>
            string.Equals(ReadReplyType(reply), "SKILL_REDIRECT", StringComparison.Ordinal));

        using var listenPayload = JsonDocument.Parse(commandReplies[0].Text!);
        Assert.Equal("askForTime",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("skill").GetString());
    }

    [Fact]
    public async Task BufferedAudio_CloudVersionThenStop_FinalizesPromptlyAndKeepsStopClean()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-cloud-version-stop-token",
            Text =
                """{"type":"LISTEN","transID":"trans-cloud-version-stop","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-cloud-version-stop-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-cloud-version-stop","data":{"audioTranscriptHint":"what's your cloud version"}}"""
        });

        IReadOnlyList<WebSocketReply> replies = [];
        for (var index = 0; index < 2; index += 1)
        {
            replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-cloud-version-stop-token",
                Binary = new byte[3000]
            });

            Assert.Empty(replies);
        }

        var session = _store.FindSessionByToken("hub-cloud-version-stop-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-cloud-version-stop-token",
            Binary = new byte[3000]
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("cloud_version",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());

        var stopReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-cloud-version-stop-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-cloud-version-stop-stop","data":{"text":"stop"}}"""
        });

        Assert.Equal(2, stopReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(stopReplies[0]));
        Assert.Equal("EOS", ReadReplyType(stopReplies[1]));

        var reopenedListenReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-cloud-version-stop-token",
            Text =
                """{"type":"LISTEN","transID":"trans-cloud-version-stop-reopen","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        Assert.Empty(reopenedListenReplies);
        Assert.Equal("trans-cloud-version-stop-reopen", session.TurnState.TransId);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.True(session.TurnState.SawListen);
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_WaitsThroughMidStreamGapButFinalizesOnEos()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-gap-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-ogg-gap","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-gap-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-hotphrase-ogg-gap","data":{"audioTranscriptHint":"tell me something"}}"""
        });

        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"),
                     BuildOggFrame(0x00, "OpusTags")
                 })
        {
            var interimReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-ogg-gap-token",
                Binary = frame
            });

            Assert.Empty(interimReplies);
        }

        var session = _store.FindSessionByToken("hub-hotphrase-ogg-gap-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var gapReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-gap-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Empty(gapReplies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);

        var eosReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-gap-token",
            Binary = BuildOggFrame(0x04)
        });

        Assert.Empty(eosReplies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_FinalizesOnHardAge_WhenOggNeverSendsEos()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("Hey Jibo, what's your cloud version?")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-hard-timeout-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-ogg-hard-timeout","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-hard-timeout-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-hotphrase-ogg-hard-timeout","data":{"audioTranscriptHint":"tell me something"}}"""
        });

        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"),
                     BuildOggFrame(0x00, "OpusTags"),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00)
                 })
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-ogg-hard-timeout-token",
                Binary = frame
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-ogg-hard-timeout-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(8500);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(900);

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-hard-timeout-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("cloud_version",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_EarlyProbeCanFinalizeBeforeSilenceWindow()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("Hey Jibo, what's your cloud version?")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-silence-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-ogg-silence","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-silence-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-hotphrase-ogg-silence","data":{"audioTranscriptHint":"tell me something"}}"""
        });

        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"),
                     BuildOggFrame(0x00, "OpusTags"),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00)
                 })
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-ogg-silence-token",
                Binary = frame
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-ogg-silence-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(5);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-silence-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_StreamingAtNineHundredMs_DoesNotCloseUntilSilence()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("Hey Jibo, what time is it?")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-mid-utterance-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-ogg-mid-utterance","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-mid-utterance-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-hotphrase-ogg-mid-utterance","data":{"skill":{"id":"@be/nimbus"}}}"""
        });

        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"),
                     BuildOggFrame(0x00, "OpusTags"),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00)
                 })
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-ogg-mid-utterance-token",
                Binary = frame
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-ogg-mid-utterance-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(900);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow;

        var midUtteranceReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-mid-utterance-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Empty(midUtteranceReplies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Null(session.LastIntent);

        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(2500);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-mid-utterance-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("what time is it",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("askForTime",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("skill").GetString());
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.True(listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("onRobot")
            .GetBoolean());
        Assert.False(session.TurnState.AwaitingTurnCompletion);
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_ContinuousStreamWithoutEos_LaunchesClockAfterProbeAge()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("Hey Jibo, what time is it?")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-continuous-clock-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-ogg-continuous-clock","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-continuous-clock-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-hotphrase-ogg-continuous-clock","data":{"skill":{"id":"@be/nimbus"}}}"""
        });

        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"),
                     BuildOggFrame(0x00, "OpusTags"),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00)
                 })
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-ogg-continuous-clock-token",
                Binary = frame
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-ogg-continuous-clock-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(2900);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow;

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-continuous-clock-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("what time is it",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("askForTime",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("skill").GetString());
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.True(listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("onRobot")
            .GetBoolean());
        Assert.False(session.TurnState.AwaitingTurnCompletion);
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_BlankSttBeforeHardTimeoutKeepsListening()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("", "", "")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-blank-before-hard-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-ogg-blank-before-hard","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"),
                     BuildOggFrame(0x00, "OpusTags"),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00)
                 })
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-ogg-blank-before-hard-token",
                Binary = frame
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-ogg-blank-before-hard-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(5);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

        var firstBlankReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-blank-before-hard-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Empty(firstBlankReplies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(1, session.TurnState.FinalizeAttemptCount);

        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

        var secondBlankReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-blank-before-hard-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Empty(secondBlankReplies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(2, session.TurnState.FinalizeAttemptCount);

        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(8500);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

        var hardTimeoutReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-blank-before-hard-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Equal(2, hardTimeoutReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(hardTimeoutReplies[0]));
        Assert.Equal("EOS", ReadReplyType(hardTimeoutReplies[1]));
        Assert.False(session.TurnState.AwaitingTurnCompletion);
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_MetadataOnlyListenClosesAsNoInputAfterTimeout()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-metadata-timeout-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-metadata-timeout","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"),
                     BuildOggFrame(0x00, "OpusTags")
                 })
        {
            var interimReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-metadata-timeout-token",
                Binary = frame
            });

            Assert.Empty(interimReplies);
        }

        var session = _store.FindSessionByToken("hub-hotphrase-metadata-timeout-token");
        Assert.NotNull(session);
        session.TurnState.ListenOpenedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(9500);

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-metadata-timeout-token",
            Binary = BuildOggFrame(0x00, "OpusTags")
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
    }

    [Fact]
    public async Task BinaryMessage_BuffersAudioWithoutEmittingSyntheticAck()
    {
        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-test-token",
            Binary = [1, 2, 3, 4]
        });

        Assert.Empty(replies);
        var session = _store.FindSessionByToken("hub-test-token");
        Assert.NotNull(session);
        Assert.Equal(4, session.TurnState.BufferedAudioBytes);
        Assert.Equal(1, session.TurnState.BufferedAudioChunkCount);
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_HeaderOnlyPagesDoNotStartSpeechTimer()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-header-only-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-header-only","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var headReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-header-only-token",
            Binary = BuildOggFrame(0x02, "OpusHead")
        });

        Assert.Empty(headReplies);

        var tagsReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-header-only-token",
            Binary = BuildOggFrame(0x00, "OpusTags")
        });

        Assert.Empty(tagsReplies);

        var session = _store.FindSessionByToken("hub-hotphrase-header-only-token");
        Assert.NotNull(session);
        Assert.Equal(2, session.TurnState.BufferedAudioChunkCount);
        Assert.Null(session.TurnState.FirstAudioReceivedUtc);
        Assert.Null(session.TurnState.LastAudioReceivedUtc);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_HeadersThenAudioStartsSpeechTimerOnRealAudioOnly()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-headers-then-audio-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-headers-then-audio","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-headers-then-audio-token",
            Binary = BuildOggFrame(0x02, "OpusHead")
        });

        var afterHead = _store.FindSessionByToken("hub-hotphrase-headers-then-audio-token");
        Assert.NotNull(afterHead);
        Assert.Null(afterHead.TurnState.FirstAudioReceivedUtc);
        Assert.Null(afterHead.TurnState.LastAudioReceivedUtc);

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-headers-then-audio-token",
            Binary = BuildOggFrame(0x00, "OpusTags")
        });

        var afterTags = _store.FindSessionByToken("hub-hotphrase-headers-then-audio-token");
        Assert.NotNull(afterTags);
        Assert.Null(afterTags.TurnState.FirstAudioReceivedUtc);
        Assert.Null(afterTags.TurnState.LastAudioReceivedUtc);

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-headers-then-audio-token",
            Binary = BuildOggFrame(0x00)
        });

        var session = _store.FindSessionByToken("hub-hotphrase-headers-then-audio-token");
        Assert.NotNull(session);
        Assert.NotNull(session.TurnState.FirstAudioReceivedUtc);
        Assert.NotNull(session.TurnState.LastAudioReceivedUtc);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
    }

    [Fact]
    public async Task BufferedAudio_WithContextAndTranscriptHint_AutoFinalizesAfterThreshold()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-auto-finalize-token",
            Text = """{"type":"LISTEN","transID":"trans-auto","data":{"rules":["launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-auto-finalize-token",
            Text = """{"type":"CONTEXT","transID":"trans-auto","data":{"audioTranscriptHint":"tell me a joke"}}"""
        });

        IReadOnlyList<WebSocketReply> replies;
        for (var index = 0; index < 2; index += 1)
        {
            replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-auto-finalize-token",
                Binary = new byte[3000]
            });

            Assert.Empty(replies);
        }

        var session = _store.FindSessionByToken("hub-auto-finalize-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-auto-finalize-token",
            Binary = new byte[3000]
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));
        Assert.Equal(75, replies[2].DelayMs);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("tell me a joke",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("joke",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
    }

    [Fact]
    public async Task BufferedAudio_WithoutTranscriptHint_AutoFinalizesWithFallbackAndEos()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-auto-fallback-token",
            Text = """{"type":"LISTEN","transID":"trans-auto-fallback","data":{"rules":["launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-auto-fallback-token",
            Text = """{"type":"CONTEXT","transID":"trans-auto-fallback","data":{"topic":"conversation"}}"""
        });

        IReadOnlyList<WebSocketReply> replies;
        for (var index = 0; index < 2; index += 1)
        {
            replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-auto-fallback-token",
                Binary = new byte[3000]
            });

            Assert.Empty(replies);
        }

        var session = _store.FindSessionByToken("hub-auto-fallback-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-auto-fallback-token",
            Binary = new byte[3000]
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));
        Assert.Equal(75, replies[2].DelayMs);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("heyJibo",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal(string.Empty,
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.True(listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skipSurprises")
            .GetBoolean());
    }

    [Fact]
    public async Task BufferedAudio_WithIncompletePreferenceHint_DefersThenFinalizesWhenContinuationArrives()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-preference-continuation-token",
            Text = """{"type":"LISTEN","transID":"trans-preference-continuation","data":{"rules":["launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-preference-continuation-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-preference-continuation","data":{"audioTranscriptHint":"my favorite sport"}}"""
        });

        for (var index = 0; index < 3; index += 1)
        {
            var chunkReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-preference-continuation-token",
                Binary = new byte[3000]
            });

            Assert.Empty(chunkReplies);
        }

        var session = _store.FindSessionByToken("hub-preference-continuation-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var deferredReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-preference-continuation-token",
            Binary = new byte[3000]
        });

        Assert.Empty(deferredReplies);

        var finalizedReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-preference-continuation-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-preference-continuation","data":{"audioTranscriptHint":"my favorite sport is football"}}"""
        });

        Assert.Equal(3, finalizedReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(finalizedReplies[0]));
        Assert.Equal("EOS", ReadReplyType(finalizedReplies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(finalizedReplies[2]));

        using var listenPayload = JsonDocument.Parse(finalizedReplies[0].Text!);
        Assert.Equal("memory_set_preference",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("my favorite sport is football",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
    }

    [Fact]
    public async Task BufferedAudio_WithBarePreferenceSetHint_FinalizesWithoutDeferral()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-preference-bare-token",
            Text = """{"type":"LISTEN","transID":"trans-preference-bare","data":{"rules":["launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-preference-bare-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-preference-bare","data":{"audioTranscriptHint":"my favorite sport football"}}"""
        });

        for (var index = 0; index < 3; index += 1)
        {
            var chunkReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-preference-bare-token",
                Binary = new byte[3000]
            });

            Assert.Empty(chunkReplies);
        }

        var session = _store.FindSessionByToken("hub-preference-bare-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var finalizedReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-preference-bare-token",
            Binary = new byte[3000]
        });

        Assert.Equal(3, finalizedReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(finalizedReplies[0]));
        Assert.Equal("EOS", ReadReplyType(finalizedReplies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(finalizedReplies[2]));

        using var listenPayload = JsonDocument.Parse(finalizedReplies[0].Text!);
        Assert.Equal("memory_set_preference",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("my favorite sport football",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
    }

    [Fact]
    public async Task BufferedAudio_WithIncompleteAffinityHint_DefersThenFinalizesWhenContinuationArrives()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-affinity-continuation-token",
            Text = """{"type":"LISTEN","transID":"trans-affinity-continuation","data":{"rules":["launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-affinity-continuation-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-affinity-continuation","data":{"audioTranscriptHint":"i do like"}}"""
        });

        for (var index = 0; index < 3; index += 1)
        {
            var chunkReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-affinity-continuation-token",
                Binary = new byte[3000]
            });

            Assert.Empty(chunkReplies);
        }

        var session = _store.FindSessionByToken("hub-affinity-continuation-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var deferredReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-affinity-continuation-token",
            Binary = new byte[3000]
        });

        Assert.Empty(deferredReplies);

        var finalizedReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-affinity-continuation-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-affinity-continuation","data":{"audioTranscriptHint":"i do like pizza"}}"""
        });

        Assert.Equal(3, finalizedReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(finalizedReplies[0]));
        Assert.Equal("EOS", ReadReplyType(finalizedReplies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(finalizedReplies[2]));

        using var listenPayload = JsonDocument.Parse(finalizedReplies[0].Text!);
        Assert.Equal("memory_set_affinity",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("i do like pizza",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
    }

    [Fact]
    public async Task BufferedAudio_WithIncompletePegasusWeAffinityHint_DefersThenFinalizesWhenContinuationArrives()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-affinity-we-continuation-token",
            Text = """{"type":"LISTEN","transID":"trans-affinity-we-continuation","data":{"rules":["launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-affinity-we-continuation-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-affinity-we-continuation","data":{"audioTranscriptHint":"we like"}}"""
        });

        for (var index = 0; index < 3; index += 1)
        {
            var chunkReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-affinity-we-continuation-token",
                Binary = new byte[3000]
            });

            Assert.Empty(chunkReplies);
        }

        var session = _store.FindSessionByToken("hub-affinity-we-continuation-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var deferredReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-affinity-we-continuation-token",
            Binary = new byte[3000]
        });

        Assert.Empty(deferredReplies);

        var finalizedReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-affinity-we-continuation-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-affinity-we-continuation","data":{"audioTranscriptHint":"we like pizza"}}"""
        });

        Assert.Equal(3, finalizedReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(finalizedReplies[0]));
        Assert.Equal("EOS", ReadReplyType(finalizedReplies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(finalizedReplies[2]));

        using var listenPayload = JsonDocument.Parse(finalizedReplies[0].Text!);
        Assert.Equal("memory_set_affinity",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("we like pizza",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
    }

    [Fact]
    public async Task MultiChunkAudio_AccumulatesBufferedStateAcrossMessages()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-multichunk-token",
            Text = """{"type":"LISTEN","transID":"trans-multi","data":{"rules":["wake-word"]}}"""
        });

        var firstAudioReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-multichunk-token",
            Binary = [1, 2, 3]
        });

        var secondAudioReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-multichunk-token",
            Binary = [4, 5, 6, 7]
        });

        Assert.Empty(firstAudioReplies);
        Assert.Empty(secondAudioReplies);

        var session = _store.FindSessionByToken("hub-multichunk-token");
        Assert.NotNull(session);
        Assert.Equal(7, session.TurnState.BufferedAudioBytes);
        Assert.Equal(2, session.TurnState.BufferedAudioChunkCount);
    }

    [Fact]
    public async Task ContextThenClientNlu_UsesFollowUpTurnStateAndSkipsSkillAction()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-follow-up-token",
            Text =
                """{"type":"LISTEN","transID":"trans-follow-up","data":{"text":"hello jibo","rules":["wake-word"]}}"""
        });

        var contextReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-follow-up-token",
            Text = """{"type":"CONTEXT","transID":"trans-follow-up-next","data":{"topic":"conversation","screen":"home"}}"""
        });

        Assert.Empty(contextReplies);
        var staleInline = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-follow-up-token",
            Text = """{"type":"LISTEN","transID":"trans-follow-up","data":{"text":"turn up the volume"}}"""
        });
        Assert.Empty(staleInline);

        var nluReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-follow-up-token",
            Text = """{"type":"CLIENT_NLU","transID":"trans-follow-up-next","data":{"intent":"joke"}}"""
        });

        Assert.Equal(2, nluReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(nluReplies[0]));
        Assert.Equal("EOS", ReadReplyType(nluReplies[1]));

        var session = _store.FindSessionByToken("hub-follow-up-token");
        Assert.NotNull(session);
        Assert.True(session.FollowUpOpen);
        Assert.Equal("joke", session.LastIntent);
        Assert.Equal("trans-follow-up-next", session.LastTransId);
    }

    [Fact]
    public async Task ClientNlu_ClockAskForTime_PreservesObservedIntentRulesAndEntities()
    {
        var listenReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-menu-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-time","data":{"lang":"en-US","rules":["clock/clock_menu","globals/global_commands_launch"],"mode":"CLIENT_NLU"}}"""
        });

        Assert.Empty(listenReplies);

        var nluReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-menu-token",
            Text =
                """{"type":"CLIENT_NLU","transID":"trans-clock-time","data":{"entities":{"domain":"clock"},"intent":"askForTime","rules":["clock/clock_menu"]}}"""
        });

        Assert.Equal(2, nluReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(nluReplies[0]));
        Assert.Equal("EOS", ReadReplyType(nluReplies[1]));

        using var listenPayload = JsonDocument.Parse(nluReplies[0].Text!);
        Assert.Equal("askForTime",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("askForTime",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("domain").GetString());
        Assert.Equal("clock/clock_menu",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules")[0].GetString());
        Assert.Equal("clock/clock_menu",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
    }

    [Fact]
    public async Task ClientAsr_SetTimerForFiveMinutes_RedirectsIntoClockSkillWithTimerEntities()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-timer-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-timer","data":{"rules":["globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-timer-token",
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-clock-timer","data":{"text":"set a timer for five minutes"}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.DoesNotContain(replies, reply =>
            string.Equals(ReadReplyType(reply), "SKILL_REDIRECT", StringComparison.Ordinal));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("start",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("skill").GetString());
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.True(listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("launch")
            .GetBoolean());
        Assert.True(listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skipSurprises")
            .GetBoolean());
        Assert.Equal("timer",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("domain").GetString());
        Assert.Equal("0",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("hours").GetString());
        Assert.Equal("5",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("minutes").GetString());
        Assert.Equal("null",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("seconds").GetString());
    }

    [Fact]
    public async Task ClientAsr_OpenTheClock_RedirectsIntoClockSkillWithAskForTimeIntent()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-open-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-open","data":{"rules":["globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-open-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-clock-open","data":{"text":"open the clock"}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.DoesNotContain(replies, reply =>
            string.Equals(ReadReplyType(reply), "SKILL_REDIRECT", StringComparison.Ordinal));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("askForTime",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("domain").GetString());
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.True(listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("launch")
            .GetBoolean());
    }

    [Fact]
    public async Task ClientAsr_WhatTimeIsIt_RedirectsIntoClockSkillWithAskForTimeIntent()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-voice-time-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-voice-time","data":{"rules":["globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-voice-time-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-clock-voice-time","data":{"text":"what time is it"}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.DoesNotContain(replies, reply =>
            string.Equals(ReadReplyType(reply), "SKILL_REDIRECT", StringComparison.Ordinal));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("askForTime",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("skill").GetString());
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.True(listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("launch")
            .GetBoolean());
    }

    [Fact]
    public async Task ClientAsr_SetAlarmForSevenThirtyAm_RedirectsIntoClockSkillWithAlarmEntities()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-alarm-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-alarm","data":{"rules":["globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-alarm-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-clock-alarm","data":{"text":"set an alarm for 7:30 am"}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.DoesNotContain(replies, reply =>
            string.Equals(ReadReplyType(reply), "SKILL_REDIRECT", StringComparison.Ordinal));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("start",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("skill").GetString());
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.Equal("alarm",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("domain").GetString());
        Assert.Equal("7:30",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities").GetProperty("time")
                .GetString());
        Assert.Equal("am",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities").GetProperty("ampm")
                .GetString());
    }

    [Fact]
    public async Task ClientAsr_SetAlarmForEightThirty_ParsesCompactAlarmTime()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-compact-alarm-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-compact-alarm","data":{"rules":["globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-compact-alarm-token",
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-clock-compact-alarm","data":{"text":"set an alarm for 830"}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.DoesNotContain(replies, reply =>
            string.Equals(ReadReplyType(reply), "SKILL_REDIRECT", StringComparison.Ordinal));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("8:30",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities").GetProperty("time")
                .GetString());
        Assert.Equal("am",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities").GetProperty("ampm")
                .GetString());
    }

    [Fact]
    public async Task ClientAsr_SetAlarmForTenTwentyFiveWithHyphen_ParsesAlarmTime()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-hyphen-alarm-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-hyphen-alarm","data":{"rules":["globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-hyphen-alarm-token",
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-clock-hyphen-alarm","data":{"text":"set an alarm for 10-25"}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.DoesNotContain(replies, reply =>
            string.Equals(ReadReplyType(reply), "SKILL_REDIRECT", StringComparison.Ordinal));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("start",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("alarm",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("domain").GetString());
        Assert.Equal("10:25",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities").GetProperty("time")
                .GetString());
        Assert.Equal("am",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities").GetProperty("ampm")
                .GetString());
    }

    [Fact]
    public async Task ClientAsr_SetAlarmForTenTwentyFivePm_ParsesAlarmTimeWithPm()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-pm-alarm-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-pm-alarm","data":{"rules":["globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-pm-alarm-token",
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-clock-pm-alarm","data":{"text":"set an alarm for 10:25 pm"}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.DoesNotContain(replies, reply =>
            string.Equals(ReadReplyType(reply), "SKILL_REDIRECT", StringComparison.Ordinal));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("10:25",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities").GetProperty("time")
                .GetString());
        Assert.Equal("pm",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities").GetProperty("ampm")
                .GetString());
    }

    [Fact]
    public async Task ClientAsr_SetAlarmForSevenTen_UsesNextOccurrenceFromContext()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-next-occurrence-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-next-occurrence","data":{"rules":["globals/global_commands_launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-next-occurrence-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-clock-next-occurrence","data":{"runtime":{"location":{"iso":"2026-04-22T07:15:00-05:00"}}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-next-occurrence-token",
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-clock-next-occurrence","data":{"text":"set an alarm for 7:10"}}"""
        });

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("7:10",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities").GetProperty("time")
                .GetString());
        Assert.Equal("pm",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities").GetProperty("ampm")
                .GetString());
    }

    [Fact]
    public async Task ClientAsr_TimerValueFollowUp_ParsesBareDurationIntoClockStartIntent()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-timer-followup-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-timer-followup","data":{"rules":["clock/timer_set_value"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-timer-followup-token",
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-clock-timer-followup","data":{"text":"twenty five minutes"}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("start",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("timer",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("domain").GetString());
        Assert.Equal("25",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("minutes").GetString());
    }

    [Fact]
    public async Task ClientAsr_AlarmValueFollowUp_ParsesBareSpokenTimeIntoClockStartIntent()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-alarm-followup-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-alarm-followup","data":{"rules":["clock/alarm_set_value"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-alarm-followup-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-clock-alarm-followup","data":{"text":"ten twenty five"}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("start",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("alarm",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("domain").GetString());
        Assert.Equal("10:25",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities").GetProperty("time")
                .GetString());
        Assert.Equal("am",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities").GetProperty("ampm")
                .GetString());
    }

    [Fact]
    public async Task ClientAsr_AlarmValueFollowUp_ParsesCommaSeparatedSpokenDigitsIntoClockStartIntent()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-alarm-comma-followup-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-alarm-comma-followup","data":{"rules":["clock/alarm_set_value"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-alarm-comma-followup-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-clock-alarm-comma-followup","data":{"text":"7, 44"}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("start",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("alarm",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("domain").GetString());
        Assert.Equal("7:44",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities").GetProperty("time")
                .GetString());
    }

    [Fact]
    public async Task ClientAsr_SetAlarmWithoutTime_RedirectsIntoClockSkillWithoutDefaultingTime()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-clarify-alarm-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-clarify-alarm","data":{"rules":["globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-clarify-alarm-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-clock-clarify-alarm","data":{"text":"set an alarm"}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.DoesNotContain(replies, reply =>
            string.Equals(ReadReplyType(reply), "SKILL_REDIRECT", StringComparison.Ordinal));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("set",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("alarm",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("domain").GetString());
        Assert.False(listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
            .TryGetProperty("time", out _));
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.True(listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("launch")
            .GetBoolean());
    }

    [Fact]
    public async Task ClientAsr_CancelAlarm_RedirectsIntoClockSkillWithDeleteIntent()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-cancel-alarm-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-cancel-alarm","data":{"rules":["globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-cancel-alarm-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-clock-cancel-alarm","data":{"text":"cancel alarm"}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.DoesNotContain(replies, reply =>
            string.Equals(ReadReplyType(reply), "SKILL_REDIRECT", StringComparison.Ordinal));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("delete",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("alarm",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("domain").GetString());
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.True(listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("launch")
            .GetBoolean());

        var session = _store.FindSessionByToken("hub-clock-cancel-alarm-token");
        Assert.NotNull(session);
        Assert.False(session.FollowUpOpen);
    }

    [Fact]
    public async Task ClientNlu_SetAlarmWithoutTime_StaysInClarificationInsteadOfDefaultingToSeven()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-set-alarm-query-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-set-alarm-query","data":{"rules":["clock/clock_menu","globals/global_commands_launch"],"mode":"CLIENT_NLU"}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-set-alarm-query-token",
            Text =
                """{"type":"CLIENT_NLU","transID":"trans-clock-set-alarm-query","data":{"entities":{"domain":"alarm"},"intent":"set","rules":["clock/clock_menu"]}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("set",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("alarm",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("domain").GetString());
        Assert.False(listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
            .TryGetProperty("time", out _));
    }

    [Fact]
    public async Task ClientNlu_CancelFromAlarmValuePrompt_PassesClockCancelInsteadOfClarifyingAgain()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-cancel-alarm-value-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-cancel-alarm-value","data":{"rules":["clock/alarm_set_value","globals/gui_nav","globals/global_commands_launch"],"mode":"CLIENT_NLU"}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-cancel-alarm-value-token",
            Text =
                """{"type":"CLIENT_NLU","transID":"trans-clock-cancel-alarm-value","data":{"entities":{},"intent":"cancel","rules":["clock/alarm_set_value"]}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("cancel",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("clock/alarm_set_value",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules")[0].GetString());
        Assert.Equal("alarm",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("domain").GetString());
    }

    [Fact]
    public async Task ClientNlu_CancelFromAlarmQueryMenu_UsesLastClockDomainAndDeletesAlarm()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-cancel-query-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-cancel-query","data":{"rules":["globals/global_commands_launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-cancel-query-token",
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-clock-cancel-query","data":{"text":"set an alarm for 7:16 am"}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-cancel-query-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-cancel-query-menu","data":{"rules":["clock/alarm_timer_query_menu","globals/global_commands_launch"],"mode":"CLIENT_NLU"}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-cancel-query-token",
            Text =
                """{"type":"CLIENT_NLU","transID":"trans-clock-cancel-query-menu","data":{"entities":{},"intent":"cancel","rules":["clock/alarm_timer_query_menu"]}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("delete",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("alarm",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("domain").GetString());
    }

    [Theory]
    [InlineData("""{"type":"CLIENT_ASR","transID":"trans-circuit","data":{"text":"play the circuit saver game"}}""", true)]
    [InlineData("""{"type":"CLIENT_ASR","transID":"trans-circuit","data":{"text":"Let’s play a game"}}""", true)]
    [InlineData("""{"type":"CLIENT_ASR","transID":"trans-circuit","data":{"text":"I wanna play Circuit Saver"}}""", true)]
    [InlineData("""{"type":"CLIENT_ASR","transID":"trans-circuit","data":{"text":"open the circuits game"}}""", true)]
    [InlineData("""{"type":"CLIENT_NLU","transID":"trans-circuit","data":{"intent":"launchGame","entities":{"skill":"@be/circuit-saver"}}}""", false)]
    [InlineData("""{"type":"CLIENT_NLU","transID":"trans-circuit","data":{"intent":"loadMenu","entities":{"destination":"circuit-saver"}}}""", false)]
    public async Task CircuitSaver_LaunchesBuiltInGame(string request, bool expectRedirect)
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-circuit-token",
            Text = """{"type":"LISTEN","transID":"trans-circuit","data":{"rules":["globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-circuit-token",
            Text = request
        });

        Assert.Equal(expectRedirect ? new[] { "LISTEN", "EOS", "SKILL_REDIRECT", "SKILL_ACTION" } : new[] { "LISTEN", "EOS" },
            replies.Select(ReadReplyType));

        using var listen = JsonDocument.Parse(replies[0].Text!);
        var data = listen.RootElement.GetProperty("data");
        var nlu = data.GetProperty("nlu");
        Assert.Equal("launchGame", nlu.GetProperty("intent").GetString());
        Assert.Equal("game", nlu.GetProperty("domain").GetString());
        Assert.Equal("@be/circuit-saver", nlu.GetProperty("entities").GetProperty("skill").GetString());
        var match = data.GetProperty("match");
        Assert.Equal("@be/circuit-saver", match.GetProperty("skillID").GetString());
        Assert.True(match.GetProperty("onRobot").GetBoolean());
        Assert.True(match.GetProperty("launch").GetBoolean());

        if (expectRedirect)
        {
            using var redirect = JsonDocument.Parse(replies[2].Text!);
            var redirectData = redirect.RootElement.GetProperty("data");
            Assert.Equal("@be/circuit-saver", redirectData.GetProperty("match").GetProperty("skillID").GetString());
            Assert.Equal("launchGame", redirectData.GetProperty("nlu").GetProperty("intent").GetString());
        }
    }

    [Fact]
    public async Task ClientAsr_OpenPhotoGallery_RedirectsIntoGallerySkill()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-photo-gallery-token",
            Text =
                """{"type":"LISTEN","transID":"trans-photo-gallery","data":{"rules":["globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-photo-gallery-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-photo-gallery","data":{"text":"open photo gallery"}}"""
        });

        Assert.Equal(4, replies.Count);
        Assert.Equal("SKILL_REDIRECT", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("menu",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("@be/gallery",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("skill").GetString());

        using var redirectPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.Equal("@be/gallery",
            redirectPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.Equal("menu",
            redirectPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
    }

    [Fact]
    public async Task Context_FromGalleryOpen_DoesNotReopenPendingTurnOrLeaveBufferedAudioArmed()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-photo-gallery-context-token",
            Text =
                """{"type":"LISTEN","transID":"trans-photo-gallery-context","data":{"rules":["globals/global_commands_launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-photo-gallery-context-token",
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-photo-gallery-context","data":{"text":"open photo gallery"}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-photo-gallery-context-token",
            Binary = [1, 2, 3, 4, 5]
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-photo-gallery-context-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-photo-gallery-context","data":{"skill":{"id":"@be/gallery"}}}"""
        });

        Assert.Empty(replies);

        var session = _store.FindSessionByToken("hub-photo-gallery-context-token");
        Assert.NotNull(session);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
        Assert.Equal(0, session.TurnState.BufferedAudioChunkCount);
    }

    [Fact]
    public async Task Context_FromGalleryYesNoPrompt_DoesNotSuppressYesAnswer()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-gallery-yesno-context-token",
            Text =
                """{"type":"LISTEN","transID":"trans-gallery-yesno-context","data":{"rules":["shared/yes_no","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"],"asr":{"hints":["$YESNO"]}}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-gallery-yesno-context-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-gallery-yesno-context","data":{"audioTranscriptHint":"yes","skill":{"id":"@be/gallery"}}}"""
        });

        for (var index = 0; index < 4; index += 1)
        {
            var interimReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-gallery-yesno-context-token",
                Binary = new byte[3000]
            });

            Assert.Empty(interimReplies);
        }

        var session = _store.FindSessionByToken("hub-gallery-yesno-context-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-gallery-yesno-context-token",
            Binary = new byte[3000]
        });

        Assert.Equal(2, replies.Count);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("yes",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("yes",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("shared/yes_no",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules")[0].GetString());
        Assert.Equal("shared/yes_no",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
    }

    [Fact]
    public async Task Context_FromSettingsVolumeControl_IgnoresPassiveLocalAudioTail()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-settings-volume-tail-token",
            Text =
                """{"type":"LISTEN","transID":"trans-settings-volume-tail","data":{"rules":["settings/volume_control","globals/gui_nav","globals/global_commands_launch"]}}"""
        });

        var contextReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-settings-volume-tail-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-settings-volume-tail","data":{"skill":{"id":"@be/settings"}}}"""
        });

        Assert.Empty(contextReplies);

        var session = _store.FindSessionByToken("hub-settings-volume-tail-token");
        Assert.NotNull(session);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.False(session.TurnState.SawListen);
        session.TurnState.IgnoreAdditionalAudioUntilUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(1);

        for (var index = 0; index < 5; index += 1)
        {
            var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-settings-volume-tail-token",
                Binary = new byte[3000]
            });

            Assert.Empty(replies);
        }

        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
        Assert.Equal(0, session.TurnState.BufferedAudioChunkCount);
    }

    [Fact]
    public async Task Listen_VolumeUp_EmitsNimbusCompletionAfterGlobalResult()
    {
        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-volume-up-token",
            Text =
                """{"type":"LISTEN","transID":"trans-volume-up","data":{"text":"increase your volume","hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));
        Assert.Equal(75, replies[2].DelayMs);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        var nlu = listenPayload.RootElement.GetProperty("data").GetProperty("nlu");
        Assert.Equal("volumeUp", nlu.GetProperty("intent").GetString());
        Assert.Equal("global_commands", nlu.GetProperty("domain").GetString());
        Assert.Equal("null", nlu.GetProperty("entities").GetProperty("volumeLevel").GetString());

        using var skillPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.Equal("@be/nimbus",
            skillPayload.RootElement.GetProperty("data").GetProperty("skill").GetProperty("id").GetString());
        Assert.True(skillPayload.RootElement.GetProperty("data").GetProperty("final").GetBoolean());
        Assert.Equal("runtime-silent-complete",
            skillPayload.RootElement
                .GetProperty("data")
                .GetProperty("action")
                .GetProperty("config")
                .GetProperty("jcp")
                .GetProperty("config")
                .GetProperty("play")
                .GetProperty("meta")
                .GetProperty("mim_id")
                .GetString());
    }

    [Fact]
    public async Task ClientAsr_AlarmTimerOkayEmptyReply_MapsToLocalNoInputInsteadOfFallback()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-alarm-okay-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-alarm-okay","data":{"rules":["clock/alarm_timer_okay","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-alarm-okay-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-clock-alarm-okay","data":{}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal(string.Empty,
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("clock/alarm_timer_okay",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules")[0].GetString());
    }

    [Fact]
    public async Task ClientAsr_AlarmValuePromptEmptyReply_MapsToLocalNoInputInsteadOfFallback()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-alarm-value-noinput-token",
            Text =
                """{"type":"LISTEN","transID":"trans-clock-alarm-value-noinput","data":{"rules":["clock/alarm_set_value","globals/gui_nav","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-clock-alarm-value-noinput-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-clock-alarm-value-noinput","data":{}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal(string.Empty,
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("clock/alarm_set_value",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules")[0].GetString());
    }

    [Fact]
    public async Task ClientAsr_GalleryPreviewEmptyReply_MapsToLocalNoInputInsteadOfFallback()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-gallery-preview-noinput-token",
            Text =
                """{"type":"LISTEN","transID":"trans-gallery-preview-noinput","data":{"rules":["gallery/gallery_preview","globals/gui_nav","globals/mim_repeat","globals/mim_thanks","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-gallery-preview-noinput-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-gallery-preview-noinput","data":{}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal(string.Empty,
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("gallery/gallery_preview",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules")[0].GetString());
    }

    [Fact]
    public async Task ClientAsr_SnapAPicture_RedirectsIntoCreateSkill()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-snapshot-token",
            Text =
                """{"type":"LISTEN","transID":"trans-snapshot","data":{"rules":["globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-snapshot-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-snapshot","data":{"text":"snap a picture"}}"""
        });

        Assert.Equal(4, replies.Count);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("createOnePhoto",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("@be/create",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("skill").GetString());

        using var redirectPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.Equal("@be/create",
            redirectPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.Equal("createOnePhoto",
            redirectPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
    }

    [Fact]
    public async Task ClientAsr_OpenPhotobooth_RedirectsIntoCreateSkill()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-photobooth-token",
            Text =
                """{"type":"LISTEN","transID":"trans-photobooth","data":{"rules":["globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-photobooth-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-photobooth","data":{"text":"open photobooth"}}"""
        });

        Assert.Equal(4, replies.Count);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("createSomePhotos",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("@be/create",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("skill").GetString());

        using var redirectPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.Equal("@be/create",
            redirectPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.Equal("createSomePhotos",
            redirectPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
    }

    [Fact]
    public async Task ClientAsr_YesNoCreateFlow_PreservesCreateRuleAndDomain()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yesno-token",
            Text = """{"type":"LISTEN","transID":"trans-yesno","data":{"rules":["create/is_it_a_keeper","$YESNO"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yesno-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-yesno","data":{"text":"yeah"}}"""
        });

        Assert.Equal(2, replies.Count);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("yeah",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("yes",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("create/is_it_a_keeper",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules")[0].GetString());
        Assert.Equal("create",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("domain").GetString());
        Assert.Equal("create/is_it_a_keeper",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
        Assert.Equal("EOS", ReadReplyType(replies[1]));
    }

    [Fact]
    public async Task ClientAsr_YesNoPromptFromAsrHints_MapsShortDenialToNoIntent()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yesno-hints-token",
            Text =
                """{"type":"LISTEN","transID":"trans-yesno-hints","data":{"rules":["surprises-ota/want_to_download_now"],"asr":{"hints":["$YESNO"]}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yesno-hints-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-yesno-hints","data":{"text":"no"}}"""
        });

        Assert.Equal(2, replies.Count);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("no",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("no",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("surprises-ota/want_to_download_now",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules")[0].GetString());
        Assert.Equal("surprises-ota/want_to_download_now",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
    }

    [Fact]
    public async Task ClientAsr_YesNoPromptFromAsrHints_MapsYepToYesIntent()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yesno-hints-yep-token",
            Text =
                """{"type":"LISTEN","transID":"trans-yesno-hints-yep","data":{"rules":["surprises-ota/want_to_download_now"],"asr":{"hints":["$YESNO"]}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yesno-hints-yep-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-yesno-hints-yep","data":{"text":"yep"}}"""
        });

        Assert.Equal(2, replies.Count);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("yep",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("yes",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("surprises-ota/want_to_download_now",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules")[0].GetString());
        Assert.Equal("surprises-ota/want_to_download_now",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
    }

    [Fact]
    public async Task ClientAsr_YesNoPromptFromAsrHints_MapsUhHuhToYesIntent()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yesno-huh-token",
            Text =
                """{"type":"LISTEN","transID":"trans-yesno-huh","data":{"rules":["surprises-ota/want_to_download_now"],"asr":{"hints":["$YESNO"]}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yesno-huh-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-yesno-huh","data":{"text":"uh huh"}}"""
        });

        Assert.Equal(2, replies.Count);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("uh huh",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("yes",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("surprises-ota/want_to_download_now",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules")[0].GetString());
        Assert.Equal("surprises-ota/want_to_download_now",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
    }

    [Fact]
    public async Task ClientAsr_YesNoPromptFromAsrHints_StripsPunctuationMashupAndMapsYesIntent()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yesno-punctuation-token",
            Text =
                """{"type":"LISTEN","transID":"trans-yesno-punctuation","data":{"rules":["surprises-ota/want_to_download_now"],"asr":{"hints":["$YESNO"]}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yesno-punctuation-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-yesno-punctuation","data":{"text":"- Thank you. - Yes."}}"""
        });

        Assert.Equal(2, replies.Count);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("thank you yes",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("yes",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("surprises-ota/want_to_download_now",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules")[0].GetString());
        Assert.Equal("surprises-ota/want_to_download_now",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
    }

    [Fact]
    public async Task ClientAsr_SharedYesNoPrompt_StripsGlobalRulesAndStaysLocal()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-shared-yesno-token",
            Text =
                """{"type":"LISTEN","transID":"trans-shared-yesno","data":{"rules":["shared/yes_no","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"],"asr":{"hints":["$YESNO"]}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-shared-yesno-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-shared-yesno","data":{"text":"yes"}}"""
        });

        Assert.Equal(2, replies.Count);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("yes",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        var rules = listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules");
        Assert.Single(rules.EnumerateArray());
        Assert.Equal("shared/yes_no", rules[0].GetString());
        Assert.Equal("shared/yes_no",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
    }

    [Fact]
    public async Task ClientAsr_SharedYesNoPrompt_MapsNegativeWordToNoIntent()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-shared-yesno-negative-token",
            Text =
                """{"type":"LISTEN","transID":"trans-shared-yesno-negative","data":{"rules":["shared/yes_no","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"],"asr":{"hints":["$YESNO"]}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-shared-yesno-negative-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-shared-yesno-negative","data":{"text":"negative"}}"""
        });

        Assert.Equal(2, replies.Count);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("no",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        var rules = listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules");
        Assert.Single(rules.EnumerateArray());
        Assert.Equal("shared/yes_no", rules[0].GetString());
        Assert.Equal("shared/yes_no",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
    }

    [Fact]
    public async Task ClientAsr_SharedYesNoPrompt_MixedReplyRequestsClarification()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-shared-yesno-clarify-token",
            Text =
                """{"type":"LISTEN","transID":"trans-shared-yesno-clarify","data":{"rules":["shared/yes_no","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"],"asr":{"hints":["$YESNO"]}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-shared-yesno-clarify-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-shared-yesno-clarify","data":{"text":"no yes"}}"""
        });

        Assert.Equal(3, replies.Count);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("yes_no_clarify",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("no yes",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
    }

    [Fact]
    public async Task ClientAsr_AlarmTimerChangeYesNoPrompt_StripsGlobalRulesAndStaysLocal()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-alarm-change-yesno-token",
            Text =
                """{"type":"LISTEN","transID":"trans-alarm-change-yesno","data":{"rules":["clock/alarm_timer_change","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"],"asr":{"hints":["$YESNO"]}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-alarm-change-yesno-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-alarm-change-yesno","data":{"text":"yes"}}"""
        });

        Assert.Equal(2, replies.Count);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("yes",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        var rules = listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules");
        Assert.Single(rules.EnumerateArray());
        Assert.Equal("clock/alarm_timer_change", rules[0].GetString());
        Assert.Equal("clock/alarm_timer_change",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
    }

    [Fact]
    public async Task ClientAsr_ExerciseWantTo_MapsNoWithoutCompetingSpeech()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-exercise-want-to-token",
            Text =
                """{"type":"LISTEN","transID":"trans-exercise-want-to","data":{"hotphrase":false,"rules":["exercise/want_to","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"],"asr":{"hints":["$YESNO"]}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-exercise-want-to-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-exercise-want-to","data":{"text":"no"}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("no",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("exercise/want_to",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules")[0].GetString());
        Assert.Equal("exercise/want_to",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
        Assert.DoesNotContain(replies, reply => string.Equals(ReadReplyType(reply), "SKILL_ACTION",
            StringComparison.Ordinal));
    }

    [Fact]
    public async Task ClientAsr_ExerciseWantToWithoutHints_MapsNoWithoutKnowledgeSearch()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-exercise-want-to-nohint-token",
            Text =
                """{"type":"LISTEN","transID":"trans-exercise-want-to-nohint","data":{"hotphrase":false,"rules":["exercise/want_to","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-exercise-want-to-nohint-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-exercise-want-to-nohint","data":{"text":"no"}}"""
        });

        Assert.Equal(2, replies.Count);
        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("no",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("exercise/want_to",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
        Assert.DoesNotContain(replies, reply =>
            reply.Text is not null &&
            reply.Text.Contains("According to", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ClientAsr_GallerySharedYesNo_MapsNoWithoutCompetingSpeech()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-gallery-yesno-no-token",
            Text =
                """{"type":"LISTEN","transID":"trans-gallery-yesno-no","data":{"hotphrase":false,"rules":["shared/yes_no","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"],"asr":{"hints":["$YESNO"]}}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-gallery-yesno-no-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-gallery-yesno-no","data":{"skill":{"id":"@be/gallery"}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-gallery-yesno-no-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-gallery-yesno-no","data":{"text":"no"}}"""
        });

        Assert.Equal(2, replies.Count);
        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("no",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("shared/yes_no",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
        Assert.DoesNotContain(replies, reply => string.Equals(ReadReplyType(reply), "SKILL_ACTION",
            StringComparison.Ordinal));
    }

    [Fact]
    public async Task ClientAsr_GalleryPromptEcho_DoesNotLaunchSnapshot()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-gallery-prompt-echo-token",
            Text =
                """{"type":"LISTEN","transID":"trans-gallery-prompt-echo","data":{"hotphrase":false,"rules":["shared/yes_no","globals/gui_nav"],"asr":{"hints":["$YESNO"]}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-gallery-prompt-echo-token",
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-gallery-prompt-echo","data":{"text":"do you want to take a picture"}}"""
        });

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.NotEqual("snapshot",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.NotEqual("knowledge_search",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.DoesNotContain(replies, reply =>
            reply.Text is not null &&
            reply.Text.Contains("According to", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ClientAsr_YogaPromptEcho_DoesNotSearchKnowledge()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yoga-prompt-echo-token",
            Text =
                """{"type":"LISTEN","transID":"trans-yoga-prompt-echo","data":{"hotphrase":false,"rules":["exercise/want_to","globals/gui_nav"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yoga-prompt-echo-token",
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-yoga-prompt-echo","data":{"text":"do you want to do yoga now"}}"""
        });

        Assert.Equal(2, replies.Count);
        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("skill_listen",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("exercise/want_to",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
        Assert.DoesNotContain(replies, reply =>
            reply.Text is not null &&
            reply.Text.Contains("According to", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(replies, reply => string.Equals(ReadReplyType(reply), "SKILL_ACTION",
            StringComparison.Ordinal));
    }

    [Fact]
    public async Task ClientAsr_ExerciseRoutineSelector_StaysLocal()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-exercise-routine-token",
            Text =
                """{"type":"LISTEN","transID":"trans-exercise-routine","data":{"hotphrase":false,"rules":["exercise/routine_selector","globals/gui_nav"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-exercise-routine-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-exercise-routine","data":{"text":"sun salutation"}}"""
        });

        Assert.Equal(2, replies.Count);
        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("skill_listen",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("exercise/routine_selector",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
        Assert.Equal("sun salutation",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.DoesNotContain(replies, reply => string.Equals(ReadReplyType(reply), "SKILL_ACTION",
            StringComparison.Ordinal));
    }

    [Fact]
    public async Task ClientAsr_HotphrasePromptEcho_DoesNotLaunchSnapshot()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-prompt-echo-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-prompt-echo","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-prompt-echo-token",
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-hotphrase-prompt-echo","data":{"text":"do you want to take a picture"}}"""
        });

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.NotEqual("snapshot",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.DoesNotContain(replies, reply =>
            reply.Text is not null &&
            reply.Text.Contains("According to", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(replies, reply => string.Equals(ReadReplyType(reply), "SKILL_ACTION",
            StringComparison.Ordinal));
    }

    [Fact]
    public async Task ClientAsr_HotphraseNo_DoesNotSpeakKnowledgeSearch()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-no-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-no","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-no-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-hotphrase-no","data":{"text":"no"}}"""
        });

        Assert.DoesNotContain(replies, reply =>
            reply.Text is not null &&
            reply.Text.Contains("According to", StringComparison.OrdinalIgnoreCase));
        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.NotEqual("knowledge_search",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
    }

    [Fact]
    public async Task ClientAsr_NimbusFollowUp_WhatTimeIsIt_DoesNotLaunchClock()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-nimbus-followup-time-token",
            Text =
                """{"type":"LISTEN","transID":"trans-nimbus-hello","data":{"text":"hello jibo","rules":["wake-word"]}}"""
        });

        var session = _store.FindSessionByToken("hub-nimbus-followup-time-token");
        Assert.NotNull(session);
        Assert.True(session.FollowUpOpen);

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-nimbus-followup-time-token",
            Text =
                """{"type":"LISTEN","transID":"trans-nimbus-followup-time","data":{"hotphrase":false,"rules":["follow-up"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-nimbus-followup-time-token",
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-nimbus-followup-time","data":{"text":"what time is it"}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.NotEqual("askForTime",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.DoesNotContain(replies, reply =>
            string.Equals(ReadReplyType(reply), "SKILL_REDIRECT", StringComparison.Ordinal));

        using var skillPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.NotEqual("@be/clock",
            skillPayload.RootElement.GetProperty("data").GetProperty("skill").GetProperty("id").GetString());
    }

    [Fact]
    public async Task ClientNlu_HotphraseNimbusContext_AskForTime_LaunchesClock()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-nimbus-clientnlu-time-token",
            Text =
                """{"type":"LISTEN","transID":"trans-nimbus-hello","data":{"text":"hello jibo","rules":["wake-word"]}}"""
        });

        var session = _store.FindSessionByToken("hub-nimbus-clientnlu-time-token");
        Assert.NotNull(session);
        Assert.Equal("chitchat-skill", session.Metadata[SkillListenOwnership.LastContextSkillIdKey]?.ToString());

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-nimbus-clientnlu-time-token",
            Text =
                """{"type":"LISTEN","transID":"trans-nimbus-ask-time","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-nimbus-clientnlu-time-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-nimbus-ask-time","data":{"skill":{"id":"@be/nimbus"}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-nimbus-clientnlu-time-token",
            Text =
                """{"type":"CLIENT_NLU","transID":"trans-nimbus-ask-time","data":{"intent":"askForTime","text":"what time is it","rules":["launch","globals/global_commands_launch"]}}"""
        });

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("askForTime",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("skill").GetString());
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.True(listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("onRobot")
            .GetBoolean());
        Assert.True(listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("launch")
            .GetBoolean());
        Assert.DoesNotContain(replies, reply =>
            string.Equals(ReadReplyType(reply), "SKILL_REDIRECT", StringComparison.Ordinal));
        Assert.Contains(replies, reply => string.Equals(ReadReplyType(reply), "EOS", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ClientAsr_HotphraseNimbusContext_HowOldAreYou_SpeaksAgeThroughNimbus()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-nimbus-how-old-token",
            Text =
                """{"type":"LISTEN","transID":"trans-nimbus-how-old","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-nimbus-how-old-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-nimbus-how-old","data":{"skill":{"id":"@be/nimbus"},"runtime":{"location":{"iso":"2026-07-26T19:00:00-04:00"}}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-nimbus-how-old-token",
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-nimbus-how-old","data":{"text":"how old are you"}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("how old are you",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("robot_how_old_are_you",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("@be/nimbus",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.False(listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("onRobot")
            .GetBoolean());
        Assert.Equal("chitchat-skill",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("cloudSkill").GetString());

        using var skillPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.Equal("chitchat-skill",
            skillPayload.RootElement.GetProperty("data").GetProperty("skill").GetProperty("id").GetString());
        var esml = skillPayload.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp")
            .GetProperty("config")
            .GetProperty("play")
            .GetProperty("esml")
            .GetString();
        Assert.False(string.IsNullOrWhiteSpace(esml));
        Assert.DoesNotContain("${jibo.", esml, StringComparison.Ordinal);
        Assert.Matches("[0-9]+", System.Xml.Linq.XElement.Parse(esml!).Value);
    }

    [Fact]
    public async Task ClientAsr_HotphraseNimbusContext_FavoriteColor_SpeaksThroughNimbus()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-nimbus-favorite-color-token",
            Text =
                """{"type":"LISTEN","transID":"trans-nimbus-favorite-color","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-nimbus-favorite-color-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-nimbus-favorite-color","data":{"skill":{"id":"@be/nimbus"}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-nimbus-favorite-color-token",
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-nimbus-favorite-color","data":{"text":"what's your favorite color"}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));
        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("robot_favorite_color",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("@be/nimbus",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_IncompleteHowOldEarlyProbeStaysOpenBeforeHardTimeout()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("Hey Jibo, how old")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-incomplete-how-old-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-ogg-incomplete-how-old","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-incomplete-how-old-token",
            Binary = BuildOggFrame(0x02, "OpusHead")
        });
        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-incomplete-how-old-token",
            Binary = BuildOggFrame(0x00, "OpusTags")
        });

        for (var index = 0; index < 8; index += 1)
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-ogg-incomplete-how-old-token",
                Binary = BuildOggFrame(0x00)
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-ogg-incomplete-how-old-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(5000);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-incomplete-how-old-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Empty(replies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(1, session.TurnState.FinalizeAttemptCount);
        Assert.Null(session.LastIntent);
        Assert.Null(session.LastTranscript);
    }

    [Fact]
    public async Task BufferedAudio_YesNoPromptWithSttFailure_AutoFinalizesAsLocalNoInput()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yesno-noinput-token",
            Text =
                """{"type":"LISTEN","transID":"trans-yesno-noinput","data":{"rules":["surprises-ota/want_to_download_now","globals/gui_nav","globals/global_commands_launch"],"asr":{"hints":["$YESNO"]}}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yesno-noinput-token",
            Text = """{"type":"CONTEXT","transID":"trans-yesno-noinput","data":{"topic":"conversation"}}"""
        });

        for (var index = 0; index < 4; index += 1)
        {
            var interimReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-yesno-noinput-token",
                Binary = new byte[3000]
            });

            Assert.Empty(interimReplies);
        }

        var session = _store.FindSessionByToken("hub-yesno-noinput-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);
        session.TurnState.LastSttError = "whisper.cpp returned no transcript";

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yesno-noinput-token",
            Binary = new byte[3000]
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal(string.Empty,
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal(string.Empty,
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        var rules = listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules");
        Assert.Single(rules.EnumerateArray());
        Assert.Equal("surprises-ota/want_to_download_now", rules[0].GetString());
    }

    [Fact]
    public async Task BufferedAudio_SharedYesNoPromptWithSttFailure_AutoFinalizesAsLocalNoInput()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-shared-yesno-noinput-token",
            Text =
                """{"type":"LISTEN","transID":"trans-shared-yesno-noinput","data":{"rules":["shared/yes_no","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"],"asr":{"hints":["$YESNO"]}}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-shared-yesno-noinput-token",
            Text = """{"type":"CONTEXT","transID":"trans-shared-yesno-noinput","data":{"topic":"conversation"}}"""
        });

        for (var index = 0; index < 4; index += 1)
        {
            var interimReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-shared-yesno-noinput-token",
                Binary = new byte[3000]
            });

            Assert.Empty(interimReplies);
        }

        var session = _store.FindSessionByToken("hub-shared-yesno-noinput-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);
        session.TurnState.LastSttError = "ffmpeg decode failed";

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-shared-yesno-noinput-token",
            Binary = new byte[3000]
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        var rules = listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules");
        Assert.Single(rules.EnumerateArray());
        Assert.Equal("shared/yes_no", rules[0].GetString());
    }

    [Fact]
    public async Task BufferedYesNoOggAudio_BlankAutoFinalizeStaysOpenBeforeHardTimeout()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("", "")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yesno-ogg-blank-token",
            Text =
                """{"type":"LISTEN","transID":"trans-yesno-ogg-blank","data":{"hotphrase":false,"rules":["surprises-date/offer_date_fact","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"],"asr":{"hints":["$YESNO"],"earlyEOS":["$YESNO"],"encoding":"OGG_OPUS","sampleRate":16000}}}"""
        });

        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"),
                     BuildOggFrame(0x00, "OpusTags"),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00)
                 })
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-yesno-ogg-blank-token",
                Binary = frame
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-yesno-ogg-blank-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(3);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var blankProbeReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yesno-ogg-blank-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Empty(blankProbeReplies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(1, session.TurnState.FinalizeAttemptCount);
        Assert.Null(session.LastIntent);
        Assert.Null(session.LastTranscript);

        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(8500);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var timeoutReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yesno-ogg-blank-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Equal(2, timeoutReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(timeoutReplies[0]));
        Assert.Equal("EOS", ReadReplyType(timeoutReplies[1]));

        using var listenPayload = JsonDocument.Parse(timeoutReplies[0].Text!);
        Assert.Equal(string.Empty,
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("surprises-date/offer_date_fact",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules")[0].GetString());
        Assert.False(session.TurnState.AwaitingTurnCompletion);
    }

    [Theory]
    [InlineData("Jake", "member-jake")]
    [InlineData("James", "member-james")]
    [InlineData("I'm James", "member-james")]
    [InlineData("Morgan", null)]
    public async Task IntroductionsOggAudio_FinalizesNameReplyForNativeEnrollment(string transcript, string? memberId)
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies: [new QueuedBufferedAudioSttStrategy(transcript)]);
        WebSocketMessageEnvelope CreateEnvelope(string? message = null, byte[]? audio = null) => new()
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-introductions-name-token",
            Text = message,
            Binary = audio
        };

        await service.HandleMessageAsync(CreateEnvelope(
            """{"type":"LISTEN","transID":"trans-introductions-name","data":{"hotphrase":false,"rules":["introductions/intro_looper","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"],"asr":{"encoding":"OGG_OPUS","sampleRate":16000}}}"""));
        await service.HandleMessageAsync(CreateEnvelope(
            """{"type":"CONTEXT","transID":"trans-introductions-name","data":{"runtime":{"loop":{"users":[{"id":"member-jake","firstName":"Jake","lastName":"Example"},{"id":"member-james","firstName":"James","lastName":"Example"}]}}}}"""));

        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"),
                     BuildOggFrame(0x00, "OpusTags"),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00)
                 })
        {
            Assert.Empty(await service.HandleMessageAsync(CreateEnvelope(audio: frame)));
        }

        var session = stateStore.FindSessionByToken("hub-introductions-name-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(3);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var replies = await service.HandleMessageAsync(CreateEnvelope(audio: BuildOggFrame(0x00)));

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        using var payload = JsonDocument.Parse(Assert.IsType<string>(replies[0].Text));
        Assert.True(payload.RootElement.GetProperty("final").GetBoolean());
        var data = payload.RootElement.GetProperty("data");
        var match = data.GetProperty("match");
        Assert.Equal("@be/introductions", match.GetProperty("skillID").GetString());
        Assert.False(match.GetProperty("launch").GetBoolean());
        var nlu = data.GetProperty("nlu");
        Assert.Equal("introductions/intro_looper", nlu.GetProperty("rules")[0].GetString());
        var entities = nlu.GetProperty("entities");
        if (memberId is null)
        {
            Assert.Equal(string.Empty, nlu.GetProperty("intent").GetString());
            Assert.False(entities.TryGetProperty("loopMemberReferent", out _));
        }
        else
        {
            Assert.Equal("loopmember", nlu.GetProperty("intent").GetString());
            Assert.Equal(memberId, entities.GetProperty("loopMemberReferent").GetString());
        }
    }

    [Fact]
    public async Task BufferedYesNoOggAudio_NonYesNoPromptBleedDoesNotRouteAsChat()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("want to hear", "want to hear")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yesno-ogg-prompt-bleed-token",
            Text =
                """{"type":"LISTEN","transID":"trans-yesno-ogg-prompt-bleed","data":{"hotphrase":false,"rules":["surprises-date/offer_date_fact","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"],"asr":{"hints":["$YESNO"],"earlyEOS":["$YESNO"],"encoding":"OGG_OPUS","sampleRate":16000}}}"""
        });

        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"),
                     BuildOggFrame(0x00, "OpusTags"),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00)
                 })
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-yesno-ogg-prompt-bleed-token",
                Binary = frame
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-yesno-ogg-prompt-bleed-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(3);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var bleedProbeReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yesno-ogg-prompt-bleed-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Empty(bleedProbeReplies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(1, session.TurnState.FinalizeAttemptCount);
        Assert.Null(session.LastIntent);
        Assert.Null(session.LastTranscript);

        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(8500);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var timeoutReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-yesno-ogg-prompt-bleed-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Equal(2, timeoutReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(timeoutReplies[0]));
        Assert.Equal("EOS", ReadReplyType(timeoutReplies[1]));

        using var listenPayload = JsonDocument.Parse(timeoutReplies[0].Text!);
        Assert.Equal(string.Empty,
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("surprises-date/offer_date_fact",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules")[0].GetString());
        Assert.Null(session.LastIntent);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
    }

    [Fact]
    public async Task ClientAsr_CreateKeeperRepeatedNoInput_RedirectsToIdle()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-create-noinput-token",
            Text =
                """{"type":"LISTEN","transID":"trans-create-noinput-1","data":{"rules":["create/is_it_a_keeper","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"]}}"""
        });

        var firstReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-create-noinput-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-create-noinput-1","data":{}}"""
        });

        Assert.Equal(2, firstReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(firstReplies[0]));
        Assert.Equal("EOS", ReadReplyType(firstReplies[1]));

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-create-noinput-token",
            Text =
                """{"type":"LISTEN","transID":"trans-create-noinput-2","data":{"rules":["create/is_it_a_keeper","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"]}}"""
        });

        var secondReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-create-noinput-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-create-noinput-2","data":{}}"""
        });

        Assert.Equal(3, secondReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(secondReplies[0]));
        Assert.Equal("EOS", ReadReplyType(secondReplies[1]));
        Assert.Equal("SKILL_REDIRECT", ReadReplyType(secondReplies[2]));

        using var redirectPayload = JsonDocument.Parse(secondReplies[2].Text!);
        Assert.Equal("@be/idle",
            redirectPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
    }

    [Fact]
    public async Task ClientAsr_SurprisesDateOfferPrompt_MapsYesWithoutGlobalRuleLeak()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-share-yesno-token",
            Text =
                """{"type":"LISTEN","transID":"trans-share-yes","data":{"rules":["surprises-date/offer_date_fact","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"],"asr":{"hints":["$YESNO"]}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-share-yesno-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-share-yes","data":{"text":"Yes!"}}"""
        });

        Assert.Equal(2, replies.Count);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("yes",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        var rules = listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules");
        Assert.Single(rules.EnumerateArray());
        var selectedRule = rules[0].GetString();
        Assert.Equal("surprises-date/offer_date_fact", selectedRule);
        Assert.Equal(selectedRule,
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
        Assert.Empty(listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
            .EnumerateObject());
        Assert.Equal("EOS", ReadReplyType(replies[1]));
    }

    [Theory]
    [InlineData("word-of-the-day/surprise", "Yes!", "yes")]
    [InlineData("word-of-the-day/surprise", "No thanks.", "no")]
    [InlineData("word-of-the-day/surprise", "What's that?", "whatsThat")]
    [InlineData("word-of-the-day/surprise", "How do you play?", "whatsThat")]
    [InlineData("word-of-the-day/surprise", "How does it work, please?", "whatsThat")]
    [InlineData("word-of-the-day/offer", "Yes please.", "yes")]
    [InlineData("word-of-the-day/surprise", "Stop.", "no")]
    [InlineData("word-of-the-day/offer", "Never mind.", "no")]
    public async Task ClientAsr_WordOfDayOfferPrompt_ReturnsReplyToRunningSkill(
        string rule, string speech, string expectedIntent)
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-offer-yesno-token",
            Text = JsonSerializer.Serialize(new
            {
                type = "LISTEN", transID = "trans-wod-offer-yes",
                data = new
                {
                    rules = new[] { rule, "globals/gui_nav", "globals/mim_repeat", "globals/global_commands_launch" },
                    asr = new { hints = new[] { "$YESNO" } }
                }
            })
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-offer-yesno-token",
            Text = JsonSerializer.Serialize(new
            {
                type = "CLIENT_ASR", transID = "trans-wod-offer-yes", data = new { text = speech }
            })
        });

        Assert.Equal(new[] { "LISTEN", "EOS" }, replies.Select(ReadReplyType));
        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        var data = listenPayload.RootElement.GetProperty("data");
        var nlu = data.GetProperty("nlu");
        Assert.Equal(expectedIntent, nlu.GetProperty("intent").GetString());
        Assert.Equal(rule, Assert.Single(nlu.GetProperty("rules").EnumerateArray()).GetString());
        Assert.False(data.TryGetProperty("match", out var match) && match.TryGetProperty("launch", out var launch) &&
            launch.GetBoolean());
        Assert.True(listenPayload.RootElement.GetProperty("final").GetBoolean());
        Assert.Equal("trans-wod-offer-yes", listenPayload.RootElement.GetProperty("transID").GetString());
    }

    [Theory]
    [InlineData("word-of-the-day/surprise")]
    [InlineData("word-of-the-day/offer")]
    public void ResponsePlanMapper_WordOfDayOfferNoInput_CompletesTheLocalListen(string rule)
    {
        var replies = ResponsePlanToSocketMessagesMapper.MapNoInput("trans-wod-offer-silent", [rule]);

        Assert.Equal(2, replies.Count);
        using var listen = JsonDocument.Parse(replies[0].Text!);
        using var eos = JsonDocument.Parse(replies[1].Text!);
        Assert.Equal("LISTEN", listen.RootElement.GetProperty("type").GetString());
        Assert.True(listen.RootElement.GetProperty("final").GetBoolean());
        var data = listen.RootElement.GetProperty("data");
        Assert.Equal(string.Empty, data.GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal(rule, data.GetProperty("nlu").GetProperty("rules")[0].GetString());
        Assert.False(data.TryGetProperty("match", out _));
        Assert.Equal("EOS", eos.RootElement.GetProperty("type").GetString());
        Assert.Equal("trans-wod-offer-silent", eos.RootElement.GetProperty("transID").GetString());
    }

    [Fact]
    public void ResponsePlanMapper_EscapesSpeechWithoutEncodingApostrophes()
    {
        var plan = new ResponsePlan
        {
            IntentName = "chat",
            Actions =
            {
                new SpeakAction
                {
                    Sequence = 0,
                    Text = "I'm glad you're here.",
                    Voice = "griffin"
                },
                new InvokeNativeSkillAction
                {
                    Sequence = 1,
                    SkillName = "chitchat-skill",
                    Payload = new Dictionary<string, object?>()
                }
            }
        };

        var turn = new TurnContext
        {
            Attributes = new Dictionary<string, object?>
            {
                ["transID"] = "trans-apostrophe"
            }
        };

        var replies = ResponsePlanToSocketMessagesMapper.Map(plan, turn, new CloudSession(), true);
        using var payload = JsonDocument.Parse(replies[2].Text);
        var esml = payload.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp")
            .GetProperty("config")
            .GetProperty("play")
            .GetProperty("esml")
            .GetString();

        Assert.Contains("I'm glad you're here.", esml, StringComparison.Ordinal);
        Assert.DoesNotContain("&apos;", esml, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SURPRISE", true)]
    [InlineData("surprise", true)]
    [InlineData("PRESENCE", false)]
    [InlineData(null, false)]
    public void ResponsePlanMapper_ProactiveSkipSurprisesMatchesTriggerSource(
        string? triggerSource,
        bool expected)
    {
        var plan = new ResponsePlan
        {
            IntentName = "proactive_greeting",
            Actions =
            {
                new SpeakAction
                {
                    Sequence = 0,
                    Text = "Hello.",
                    Voice = "griffin"
                }
            }
        };
        var attributes = new Dictionary<string, object?>
        {
            ["transID"] = "trans-proactive-skip-surprises"
        };
        if (triggerSource is not null)
            attributes["triggerSource"] = triggerSource;

        var replies = ResponsePlanToSocketMessagesMapper.MapProactive(
            plan,
            new TurnContext { Attributes = attributes },
            new CloudSession());

        using var payload = JsonDocument.Parse(replies[0].Text);
        Assert.Equal(expected, payload.RootElement
            .GetProperty("data")
            .GetProperty("match")
            .GetProperty("skipSurprises")
            .GetBoolean());
    }

    [Fact]
    public void ResponsePlan_WithListenContexts_EmitsFollowUpListenPacket()
    {
        var plan = new ResponsePlan
        {
            SessionId = "session-grocery",
            Actions =
            {
                new SpeakAction
                {
                    Sequence = 0,
                    Text = "What should I add to your grocery list?",
                    Voice = "griffin"
                },
                new InvokeNativeSkillAction
                {
                    Sequence = 1,
                    SkillName = "chitchat-skill",
                    Payload = new Dictionary<string, object?>
                    {
                        ["mim_id"] = "runtime-household-list",
                        ["mim_type"] = "question",
                        ["prompt_id"] = "RUNTIME_PROMPT",
                        ["prompt_sub_category"] = "Q",
                        ["listen_contexts"] = new[] { "household-list/follow_up_item" }
                    }
                }
            }
        };

        var turn = new TurnContext
        {
            Attributes = new Dictionary<string, object?>
            {
                ["transID"] = "trans-grocery-follow-up"
            }
        };

        var replies = ResponsePlanToSocketMessagesMapper.Map(plan, turn, new CloudSession(), true);
        Assert.Equal(3, replies.Count);
        using var payload = JsonDocument.Parse(replies[2].Text);
        Assert.Equal("SKILL_ACTION", payload.RootElement.GetProperty("type").GetString());

        var contexts = payload.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp")
            .GetProperty("config")
            .GetProperty("listen")
            .GetProperty("contexts")
            .EnumerateArray()
            .Select(element => element.GetString())
            .ToArray();

        Assert.Contains("household-list/follow_up_item", contexts);
    }

    [Fact]
    public async Task ClientAsr_GroceryList_PromptsFollowUpAndAcceptsNextItem()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-grocery-followup-token",
            Text =
                """{"type":"LISTEN","transID":"trans-grocery-followup","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var promptReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-grocery-followup-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-grocery-followup","data":{"text":"grocery list"}}"""
        });

        Assert.Equal(3, promptReplies.Count);

        var session = _store.FindSessionByToken("hub-grocery-followup-token");
        Assert.NotNull(session);
        Assert.True(session.FollowUpOpen);
        Assert.Equal("shopping_list_prompt", session.LastIntent);
        Assert.Equal("follow-up", session.LastListenType);

        using var promptListenPayload = JsonDocument.Parse(promptReplies[0].Text!);
        Assert.Equal("shopping_list_prompt",
            promptListenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent")
                .GetString());

        using var promptSkillPayload = JsonDocument.Parse(promptReplies[2].Text!);
        Assert.Equal("SKILL_ACTION", promptSkillPayload.RootElement.GetProperty("type").GetString());
        Assert.Contains("household-list/follow_up_item",
            promptSkillPayload.RootElement
                .GetProperty("data")
                .GetProperty("action")
                .GetProperty("config")
                .GetProperty("jcp")
                .GetProperty("config")
                .GetProperty("listen")
                .GetProperty("contexts")
                .EnumerateArray()
                .Select(element => element.GetString())
                .Where(value => value is not null)
                .Select(value => value!));
        Assert.Contains("$ANYTHING",
            promptSkillPayload.RootElement
                .GetProperty("data")
                .GetProperty("action")
                .GetProperty("config")
                .GetProperty("jcp")
                .GetProperty("config")
                .GetProperty("listen")
                .GetProperty("asr")
                .GetProperty("hints")
                .EnumerateArray()
                .Select(element => element.GetString())
                .Where(value => value is not null)
                .Select(value => value!));

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-grocery-followup-token",
            Text =
                """{"type":"LISTEN","transID":"trans-grocery-followup-item","data":{"rules":["household-list/follow_up_item"],"asr":{"hints":["$ANYTHING"]}}}"""
        });

        var duplicate = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-grocery-followup-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-grocery-followup","data":{"text":"grocery list please"}}"""
        });
        Assert.Empty(duplicate);
        Assert.Equal("trans-grocery-followup-item", session.TurnState.TransId);
        Assert.True(session.TurnState.AwaitingTurnCompletion);

        var addReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-grocery-followup-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-grocery-followup-item","data":{"text":"milk and eggs"}}"""
        });

        Assert.Equal(3, addReplies.Count);
        Assert.True(session.FollowUpOpen);
        Assert.Equal("shopping_list_add", session.LastIntent);

        using var addListenPayload = JsonDocument.Parse(addReplies[0].Text!);
        Assert.Equal("shopping_list_add",
            addListenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent")
                .GetString());
        Assert.Equal("milk and eggs",
            addListenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());

        using var addSkillPayload = JsonDocument.Parse(addReplies[2].Text!);
        Assert.Equal("SKILL_ACTION", addSkillPayload.RootElement.GetProperty("type").GetString());
        Assert.Contains("household-list/follow_up_item",
            addSkillPayload.RootElement
                .GetProperty("data")
                .GetProperty("action")
                .GetProperty("config")
                .GetProperty("jcp")
                .GetProperty("config")
                .GetProperty("listen")
                .GetProperty("contexts")
                .EnumerateArray()
                .Select(element => element.GetString())
                .Where(value => value is not null)
                .Select(value => value!));
    }

    [Fact]
    public async Task ClientAsr_TellMeTheNews_EmitsNimbusCloudSkillMatchAndNewsSkillAction()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-news-token",
            Text =
                """{"type":"LISTEN","transID":"trans-news","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-news-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-news","data":{"text":"tell me the news"}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("news",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("news",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("cloudSkill").GetString());

        using var skillPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.Equal("news",
            skillPayload.RootElement.GetProperty("data").GetProperty("skill").GetProperty("id").GetString());
        var meta = skillPayload.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp")
            .GetProperty("config")
            .GetProperty("play")
            .GetProperty("meta");
        Assert.Equal("runtime-news", meta.GetProperty("mim_id").GetString());
        Assert.Equal("announcement", meta.GetProperty("mim_type").GetString());
    }

    [Fact]
    public async Task ClientAsr_TellMeTheNews_WithProvider_UsesProviderHeadlinesInSpeech()
    {
        var service = CreateService(
            new InMemoryCloudStateStore(),
            newsBriefingProvider: new StubNewsBriefingProvider(
                new NewsBriefingSnapshot(
                    [
                        new NewsHeadline("Robotics club opens a new community lab",
                            "Neighbors can try hands-on robot projects this weekend."),
                        new NewsHeadline("Local students win a regional coding challenge",
                            "The team advanced after presenting an assistive coding prototype.")
                    ],
                    "NewsAPI")));

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-news-provider-token",
            Text =
                """{"type":"LISTEN","transID":"trans-news-provider","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-news-provider-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-news-provider","data":{"text":"tell me the news"}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var speakPayload = JsonDocument.Parse(replies[2].Text!);
        var jcp = speakPayload.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp");
        Assert.Equal("SEQUENCE", jcp.GetProperty("type").GetString());
        var children = jcp.GetProperty("children");
        Assert.True(children.GetArrayLength() >= 3);

        var introEsml = children[0].GetProperty("config").GetProperty("play").GetProperty("esml").GetString();
        Assert.Contains("news-intro", introEsml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Here's today's news", introEsml, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(6, children[0].GetProperty("config").GetProperty("timeout").GetInt32());

        var joinedChildren = string.Join(
            ' ',
            children.EnumerateArray()
                .Select(child => child.GetProperty("config").GetProperty("play").GetProperty("esml").GetString()));
        Assert.Contains("Robotics club opens a new community lab", joinedChildren, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("news-stinger", joinedChildren, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Source: NewsAPI.", joinedChildren, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ClientAsr_HowIsTheWeather_EmitsSpokenWeatherFallbackWithoutRedirect()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-weather-token",
            Text =
                """{"type":"LISTEN","transID":"trans-weather","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-weather-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-weather","data":{"text":"how is the weather"}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("weather",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.False(listenPayload.RootElement.GetProperty("data").GetProperty("nlu").TryGetProperty("skill", out _));
        Assert.Equal("@be/nimbus",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.False(listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("onRobot")
            .GetBoolean());
        Assert.Equal("chitchat-skill",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("cloudSkill").GetString());

        using var speakPayload = JsonDocument.Parse(replies[2].Text!);
        var esml = speakPayload.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp")
            .GetProperty("config")
            .GetProperty("play")
            .GetProperty("esml")
            .GetString();
        Assert.Contains("weather service is offline", esml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ClientAsr_WillItRainTomorrow_EmitsSpokenWeatherFallbackWithoutRedirect()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-weather-entities-token",
            Text =
                """{"type":"LISTEN","transID":"trans-weather-entities","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-weather-entities-token",
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-weather-entities","data":{"text":"will it rain tomorrow"}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("weather",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());

        using var speakPayload = JsonDocument.Parse(replies[2].Text!);
        var esml = speakPayload.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp")
            .GetProperty("config")
            .GetProperty("play")
            .GetProperty("esml")
            .GetString();
        Assert.Contains("weather service is offline", esml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ClientAsr_HowIsTheWeather_WithProvider_EmitsWeatherHiLoGuiCard()
    {
        var customStore = new InMemoryCloudStateStore();
        var customService = CreateService(
            customStore,
            new StubWeatherReportProvider(
                new WeatherReportSnapshot("Boston, US", "light rain", 61, 65, 54, "rain", false)));

        await customService.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-weather-provider-token",
            Text =
                """{"type":"LISTEN","transID":"trans-weather-provider","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await customService.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-weather-provider-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-weather-provider","data":{"text":"how is the weather"}}"""
        });

        Assert.True(replies.Count >= 3);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Contains(replies,
            static reply => string.Equals(ReadReplyType(reply), "SKILL_ACTION", StringComparison.Ordinal));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.False(listenPayload.RootElement.GetProperty("data").GetProperty("nlu").TryGetProperty("skill", out _));
        Assert.Equal("weather",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("cloudSkill").GetString());

        var skillReply = replies.Last(static reply =>
            string.Equals(ReadReplyType(reply), "SKILL_ACTION", StringComparison.Ordinal));
        using var skillPayload = JsonDocument.Parse(skillReply.Text!);
        Assert.Equal(
            "report-skill",
            skillPayload.RootElement.GetProperty("data").GetProperty("skill").GetProperty("id").GetString());
        var jcpConfig = skillPayload.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp")
            .GetProperty("config");

        var esml = jcpConfig.GetProperty("play").GetProperty("esml").GetString();
        Assert.Contains("cat='weather'", esml, StringComparison.OrdinalIgnoreCase);

        Assert.True(jcpConfig.TryGetProperty("gui", out var gui));
        Assert.Equal("Javascript", gui.GetProperty("type").GetString());
        Assert.Equal("views.weatherHiLo", gui.GetProperty("data").GetString());
        Assert.True(gui.GetProperty("pause").GetBoolean());

        Assert.Equal(6, jcpConfig.GetProperty("timeout").GetInt32());
        Assert.Equal(0, jcpConfig.GetProperty("no_matches_for_gui").GetInt32());
        Assert.Equal(0, jcpConfig.GetProperty("no_inputs_for_gui").GetInt32());

        Assert.True(jcpConfig.TryGetProperty("display", out var display));
        Assert.Equal(
            "weatherTempView",
            display.GetProperty("view").GetProperty("data").GetProperty("viewConfig").GetProperty("id").GetString());
        Assert.Equal(
            "weatherTempView",
            display.GetProperty("view").GetProperty("context").GetProperty("data").GetProperty("viewConfig")
                .GetProperty("id").GetString());

        Assert.True(jcpConfig.TryGetProperty("views", out var views));
        var weatherHiLo = views.GetProperty("weatherHiLo");
        Assert.Equal("weatherTempView", weatherHiLo.GetProperty("viewConfig").GetProperty("id").GetString());

        Assert.True(jcpConfig.TryGetProperty("local", out var local));
        Assert.Equal(
            "weatherTempView",
            local.GetProperty("views").GetProperty("weatherHiLo").GetProperty("viewConfig").GetProperty("id")
                .GetString());

        var payloadText = skillReply.Text!;
        Assert.Contains("assets/personal-report-skill/weather/icons/rain_v01.crn", payloadText,
            StringComparison.Ordinal);
        Assert.Contains("tempNormal_v01.crn", payloadText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClientAsr_WeatherNextWeek_WithProvider_EmitsWeatherHiLoSequenceCards()
    {
        var customStore = new InMemoryCloudStateStore();
        var customService = CreateService(
            customStore,
            new StubWeatherReportProvider(
                new WeatherReportSnapshot("Seattle, US", "light rain", 58, 61, 52, "rain", false)));

        await customService.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-weather-next-week-token",
            Text =
                """{"type":"LISTEN","transID":"trans-weather-next-week","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await customService.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-weather-next-week-token",
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-weather-next-week","data":{"text":"forecast for seattle next week"}}"""
        });

        Assert.True(replies.Count >= 3);
        var skillReply = replies.Last(static reply =>
            string.Equals(ReadReplyType(reply), "SKILL_ACTION", StringComparison.Ordinal));
        using var skillPayload = JsonDocument.Parse(skillReply.Text!);
        var jcp = skillPayload.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp");

        Assert.Equal("SEQUENCE", jcp.GetProperty("type").GetString());
        var children = jcp.GetProperty("children");
        Assert.Equal(5, children.GetArrayLength());

        var firstChildConfig = children[0].GetProperty("config");
        Assert.True(firstChildConfig.TryGetProperty("display", out var firstDisplay));
        Assert.Equal(
            "weatherTempView",
            firstDisplay.GetProperty("view").GetProperty("data").GetProperty("viewConfig").GetProperty("id")
                .GetString());
    }

    [Fact]
    public async Task ClientAsr_OpenTheRadio_EmitsRadioRedirectAndSilentCompletion()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-radio-open-token",
            Text =
                """{"type":"LISTEN","transID":"trans-radio-open","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-radio-open-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-radio-open","data":{"text":"open the radio"}}"""
        });

        Assert.Equal(4, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_REDIRECT", ReadReplyType(replies[2]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[3]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("menu",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("@be/radio",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("skill").GetString());
        Assert.Equal(0,
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules").GetArrayLength());
        Assert.Empty(listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
            .EnumerateObject());

        using var redirectPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.Equal("@be/radio",
            redirectPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.True(redirectPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("launch")
            .GetBoolean());
        Assert.Equal("menu",
            redirectPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());

        using var completionPayload = JsonDocument.Parse(replies[3].Text!);
        Assert.Equal("@be/radio",
            completionPayload.RootElement.GetProperty("data").GetProperty("skill").GetProperty("id").GetString());
    }

    [Fact]
    public async Task ClientAsr_HotwordLeakageBeforeCommand_StripsNoiseAndRoutesToRadio()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-radio-noise-token",
            Text =
                """{"type":"LISTEN","transID":"trans-radio-noise","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-radio-noise-token",
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-radio-noise","data":{"text":"Hey Jibo - so open the radio"}}"""
        });

        Assert.Equal(4, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_REDIRECT", ReadReplyType(replies[2]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[3]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("menu",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("@be/radio",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("skill").GetString());
        Assert.Equal(0,
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules").GetArrayLength());

        using var redirectPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.Equal("@be/radio",
            redirectPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.True(redirectPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("launch")
            .GetBoolean());
    }

    [Fact]
    public async Task ClientAsr_PlayCountryMusic_EmitsRadioRedirectWithCountryStation()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-radio-country-token",
            Text =
                """{"type":"LISTEN","transID":"trans-radio-country","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-radio-country-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-radio-country","data":{"text":"play country music"}}"""
        });

        Assert.Equal(4, replies.Count);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("menu",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("Country",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("station").GetString());

        using var redirectPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.Equal("Country",
            redirectPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("station").GetString());
        Assert.Equal("play country music",
            redirectPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
    }

    [Fact]
    public async Task ClientAsr_StopThat_EmitsGlobalStopWithoutReply()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-stop-token",
            Text =
                """{"type":"LISTEN","transID":"trans-stop","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-stop-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-stop","data":{"text":"stop that"}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        var nlu = listenPayload.RootElement.GetProperty("data").GetProperty("nlu");
        Assert.Equal("stop", nlu.GetProperty("intent").GetString());
        Assert.Equal("global_commands", nlu.GetProperty("domain").GetString());
        Assert.Equal("globals/global_commands_launch", nlu.GetProperty("rules")[0].GetString());

        var session = _store.FindSessionByToken("hub-stop-token");
        Assert.NotNull(session);
        Assert.False(session.FollowUpOpen);
        Assert.True(session.TurnState.IgnoreAdditionalAudioUntilUtc.HasValue);
        Assert.True(session.TurnState.IgnoreAdditionalAudioUntilUtc > DateTimeOffset.UtcNow.AddSeconds(3));

        var reopenListenReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-stop-token",
            Text =
                """{"type":"LISTEN","transID":"trans-stop-reopen","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        Assert.Empty(reopenListenReplies);
        Assert.Equal("trans-stop-reopen", session.TurnState.TransId);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.True(session.TurnState.SawListen);

        var reopenAudioReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-stop-token",
            Binary = new byte[4096]
        });

        Assert.Empty(reopenAudioReplies);
    }

    [Fact]
    public async Task ClientAsr_StopIt_EmitsGlobalStopWithoutReply()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-stop-it-token",
            Text =
                """{"type":"LISTEN","transID":"trans-stop-it","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-stop-it-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-stop-it","data":{"text":"stop it"}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        var nlu = listenPayload.RootElement.GetProperty("data").GetProperty("nlu");
        Assert.Equal("stop", nlu.GetProperty("intent").GetString());
        Assert.Equal("global_commands", nlu.GetProperty("domain").GetString());
    }

    [Fact]
    public async Task ClientAsr_ForgetIt_EmitsGlobalStopWithoutReply()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-forget-it-token",
            Text =
                """{"type":"LISTEN","transID":"trans-forget-it","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-forget-it-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-forget-it","data":{"text":"forget it"}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        var nlu = listenPayload.RootElement.GetProperty("data").GetProperty("nlu");
        Assert.Equal("stop", nlu.GetProperty("intent").GetString());
        Assert.Equal("global_commands", nlu.GetProperty("domain").GetString());
    }

    [Fact]
    public async Task ClientAsr_GoToSleep_RoutesDirectlyToLocalIdle()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-sleep-token",
            Text =
                """{"type":"LISTEN","transID":"trans-sleep","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-sleep-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-sleep","data":{"text":"go to sleep"}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        var nlu = listenPayload.RootElement.GetProperty("data").GetProperty("nlu");
        Assert.Equal("sleep", nlu.GetProperty("intent").GetString());
        Assert.Equal("global_commands", nlu.GetProperty("domain").GetString());
        Assert.Equal("globals/global_commands_launch", nlu.GetProperty("rules")[0].GetString());
        var match = listenPayload.RootElement.GetProperty("data").GetProperty("match");
        Assert.Equal("@be/idle", match.GetProperty("skillID").GetString());
        Assert.True(match.GetProperty("onRobot").GetBoolean());

        var session = _store.FindSessionByToken("hub-sleep-token");
        Assert.NotNull(session);
        Assert.Equal("sleeping", session!.Metadata["sleepState"]);
        Assert.Equal("ASLEEP", WebSocketTurnFinalizationService.ResolveGlsmPhase(session));
    }

    [Fact]
    public async Task ClientAsr_WakeUp_RoutesDirectlyToLocalGreetings()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wake-token",
            Text =
                """{"type":"LISTEN","transID":"trans-wake","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wake-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-wake","data":{"text":"please wake back up"}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        var nlu = listenPayload.RootElement.GetProperty("data").GetProperty("nlu");
        Assert.Equal("wake_up", nlu.GetProperty("intent").GetString());
        var match = listenPayload.RootElement.GetProperty("data").GetProperty("match");
        Assert.Equal("@be/greetings", match.GetProperty("skillID").GetString());
        Assert.True(match.GetProperty("onRobot").GetBoolean());

        var session = _store.FindSessionByToken("hub-wake-token");
        Assert.NotNull(session);
        Assert.Equal("awake", session!.Metadata["sleepState"]);
    }

    [Fact]
    public async Task ClientAsr_TurnAround_EmitsIdleSpinAroundRedirect()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-spin-token",
            Text =
                """{"type":"LISTEN","transID":"trans-spin","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-spin-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-spin","data":{"text":"turn around"}}"""
        });

        Assert.Equal(5, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_REDIRECT", ReadReplyType(replies[2]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[3]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[4]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        var nlu = listenPayload.RootElement.GetProperty("data").GetProperty("nlu");
        Assert.Equal("turnAround", nlu.GetProperty("intent").GetString());
        Assert.Equal("global_commands", nlu.GetProperty("domain").GetString());
        Assert.Equal("globals/global_commands_launch", nlu.GetProperty("rules")[0].GetString());

        using var redirectPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.Equal("@be/idle",
            redirectPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.Equal("turnAround",
            redirectPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
    }

    [Fact]
    public async Task ClientAsr_SpinAround_EmitsIdleTurnAroundRedirect()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-spin-around-token",
            Text =
                """{"type":"LISTEN","transID":"trans-spin-around","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-spin-around-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-spin-around","data":{"text":"spin around"}}"""
        });

        Assert.Equal(5, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_REDIRECT", ReadReplyType(replies[2]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[3]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[4]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        var nlu = listenPayload.RootElement.GetProperty("data").GetProperty("nlu");
        Assert.Equal("turnAround", nlu.GetProperty("intent").GetString());
        Assert.Equal("global_commands", nlu.GetProperty("domain").GetString());

        using var redirectPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.Equal("@be/idle",
            redirectPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.Equal("turnAround",
            redirectPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
    }

    [Fact]
    public async Task ClientAsr_Twirl_EmitsIdleTurnAroundRedirect()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-twirl-token",
            Text =
                """{"type":"LISTEN","transID":"trans-twirl","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-twirl-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-twirl","data":{"text":"twirl"}}"""
        });

        Assert.Equal(5, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_REDIRECT", ReadReplyType(replies[2]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[3]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[4]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        var nlu = listenPayload.RootElement.GetProperty("data").GetProperty("nlu");
        Assert.Equal("turnAround", nlu.GetProperty("intent").GetString());
        Assert.Equal("global_commands", nlu.GetProperty("domain").GetString());

        using var redirectPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.Equal("@be/idle",
            redirectPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.Equal("turnAround",
            redirectPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
    }

    [Fact]
    public async Task ClientAsr_TurnItDown_EmitsGlobalVolumeDownWithoutCloudSpeech()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-volume-down-token",
            Text =
                """{"type":"LISTEN","transID":"trans-volume-down","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-volume-down-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-volume-down","data":{"text":"turn it down"}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        var nlu = listenPayload.RootElement.GetProperty("data").GetProperty("nlu");
        Assert.Equal("volumeDown", nlu.GetProperty("intent").GetString());
        Assert.Equal("global_commands", nlu.GetProperty("domain").GetString());
        Assert.Equal("null", nlu.GetProperty("entities").GetProperty("volumeLevel").GetString());
        Assert.Equal("globals/global_commands_launch", nlu.GetProperty("rules")[0].GetString());

        using var skillPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.Equal("@be/nimbus",
            skillPayload.RootElement.GetProperty("data").GetProperty("skill").GetProperty("id").GetString());
        Assert.True(skillPayload.RootElement.GetProperty("data").GetProperty("final").GetBoolean());
    }

    [Fact]
    public async Task ClientAsr_SetVolumeToSix_EmitsGlobalVolumeToValue()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-volume-value-token",
            Text =
                """{"type":"LISTEN","transID":"trans-volume-value","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-volume-value-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-volume-value","data":{"text":"set volume to six"}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        var nlu = listenPayload.RootElement.GetProperty("data").GetProperty("nlu");
        Assert.Equal("volumeToValue", nlu.GetProperty("intent").GetString());
        Assert.Equal("6", nlu.GetProperty("entities").GetProperty("volumeLevel").GetString());
        Assert.Equal("global_commands", nlu.GetProperty("domain").GetString());

        using var skillPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.Equal("@be/nimbus",
            skillPayload.RootElement.GetProperty("data").GetProperty("skill").GetProperty("id").GetString());
        Assert.True(skillPayload.RootElement.GetProperty("data").GetProperty("final").GetBoolean());
    }

    [Fact]
    public async Task ClientAsr_IncreaseTheVolume_EmitsGlobalVolumeUp()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-volume-increase-token",
            Text =
                """{"type":"LISTEN","transID":"trans-volume-increase","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-volume-increase-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-volume-increase","data":{"text":"increase the volume"}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        var nlu = listenPayload.RootElement.GetProperty("data").GetProperty("nlu");
        Assert.Equal("volumeUp", nlu.GetProperty("intent").GetString());
        Assert.Equal("global_commands", nlu.GetProperty("domain").GetString());
    }

    [Fact]
    public async Task ClientAsr_DecreaseTheVolume_EmitsGlobalVolumeDown()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-volume-decrease-token",
            Text =
                """{"type":"LISTEN","transID":"trans-volume-decrease","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-volume-decrease-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-volume-decrease","data":{"text":"decrease the volume"}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        var nlu = listenPayload.RootElement.GetProperty("data").GetProperty("nlu");
        Assert.Equal("volumeDown", nlu.GetProperty("intent").GetString());
        Assert.Equal("global_commands", nlu.GetProperty("domain").GetString());
    }

    [Fact]
    public async Task ClientAsr_ShowVolumeControls_RedirectsIntoSettingsVolumeQuery()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-volume-query-token",
            Text =
                """{"type":"LISTEN","transID":"trans-volume-query","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-volume-query-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-volume-query","data":{"text":"show volume controls"}}"""
        });

        Assert.Equal(4, replies.Count);
        Assert.Equal("SKILL_REDIRECT", ReadReplyType(replies[2]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[3]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("volumeQuery",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("@be/settings",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("skill").GetString());

        using var redirectPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.Equal("@be/settings",
            redirectPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.Equal("volumeQuery",
            redirectPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
    }

    [Fact]
    public async Task ClientNlu_WordOfDayGuess_UsesGuessEntityAsAsrTextAndCompletesTurn()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-guess-token",
            Text =
                """{"type":"LISTEN","transID":"trans-wod-guess","data":{"rules":["word-of-the-day/puzzle","globals/gui_nav"],"asr":{"hints":["pastoral","doodad","escarpment"],"earlyEOS":["pastoral","doodad","escarpment"]}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-guess-token",
            Text =
                """{"type":"CLIENT_NLU","transID":"trans-wod-guess","data":{"entities":{"guess":"pastoral"},"intent":"guess","rules":["word-of-the-day/puzzle"]}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("pastoral",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("guess",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("pastoral",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("guess").GetString());
        Assert.Equal("word-of-the-day/puzzle",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
    }

    [Fact]
    public async Task ClientAsr_WordOfDayGuess_UsesSpokenTranscriptDuringPuzzleTurn()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-spoken-guess-token",
            Text =
                """{"type":"LISTEN","transID":"trans-wod-spoken-guess","data":{"rules":["word-of-the-day/puzzle"],"asr":{"hints":["pastoral","doodad","escarpment"]}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-spoken-guess-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-wod-spoken-guess","data":{"text":"pastoral"}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("pastoral",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("guess",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("pastoral",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("guess").GetString());
        Assert.Equal("word-of-the-day/puzzle",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
    }

    [Fact]
    public async Task ClientAsr_WordOfDayGuess_LineNumberUsesHintOrder()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-line-guess-token",
            Text =
                """{"type":"LISTEN","transID":"trans-wod-line-guess","data":{"rules":["word-of-the-day/puzzle"],"asr":{"hints":["doodad","pastoral","escarpment"]}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-line-guess-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-wod-line-guess","data":{"text":"Two."}}"""
        });

        Assert.Equal(3, replies.Count);
        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("pastoral",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("guess",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("pastoral",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("guess").GetString());
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));
    }

    [Fact]
    public async Task ClientAsr_WordOfDayGuess_FuzzyMatchesClosestHint()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-fuzzy-guess-token",
            Text =
                """{"type":"LISTEN","transID":"trans-wod-fuzzy-guess","data":{"rules":["word-of-the-day/puzzle"],"asr":{"hints":["aglet","hovel","wisenheimer"]}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-fuzzy-guess-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-wod-fuzzy-guess","data":{"text":"Haglet."}}"""
        });

        Assert.Equal(3, replies.Count);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("aglet",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("aglet",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("guess").GetString());
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));
    }

    [Fact]
    public async Task ClientAsr_WordOfDayGuess_PhoneticTokenMatchesClosestHint()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-phonetic-guess-token",
            Text =
                """{"type":"LISTEN","transID":"trans-wod-phonetic-guess","data":{"rules":["word-of-the-day/puzzle"],"asr":{"hints":["expunge","abscond","corrugate"]}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-phonetic-guess-token",
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-wod-phonetic-guess","data":{"text":"expansion that's come"}}"""
        });

        Assert.Equal(3, replies.Count);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("expunge",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("expunge",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("guess").GetString());
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));
    }

    [Fact]
    public async Task ClientAsr_WordOfDayGuess_PrefixTokenMatchesClosestHint()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-prefix-guess-token",
            Text =
                """{"type":"LISTEN","transID":"trans-wod-prefix-guess","data":{"rules":["word-of-the-day/puzzle"],"asr":{"hints":["expunge","corrugate","abscond"]}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-prefix-guess-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-wod-prefix-guess","data":{"text":"expo expo"}}"""
        });

        Assert.Equal(3, replies.Count);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("expunge",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("expunge",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("guess").GetString());
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));
    }

    [Fact]
    public async Task ClientAsr_WordOfDayGuess_StripsGlobalRulesFromOutboundGuess()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-guess-rules-token",
            Text =
                """{"type":"LISTEN","transID":"trans-wod-guess-rules","data":{"rules":["word-of-the-day/puzzle","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"],"asr":{"hints":["aglet","hovel","wisenheimer"]}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-guess-rules-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-wod-guess-rules","data":{"text":"aglet"}}"""
        });

        Assert.Equal(3, replies.Count);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        var rules = listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules");
        Assert.Single(rules.EnumerateArray());
        Assert.Equal("word-of-the-day/puzzle", rules[0].GetString());
        Assert.Equal("word-of-the-day/puzzle",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
    }

    [Fact]
    public async Task BufferedWordOfDayPuzzleOggAudio_BlankAutoFinalizeStaysLocalAndClearsTurn()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-puzzle-blank-token",
            Text =
                """{"type":"LISTEN","transID":"trans-wod-puzzle-blank","data":{"rules":["word-of-the-day/puzzle","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"],"asr":{"hints":["expunge","abscond","corrugate"],"encoding":"OGG_OPUS","sampleRate":16000}}}"""
        });

        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"),
                     BuildOggFrame(0x00, "OpusTags"),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00)
                 })
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-wod-puzzle-blank-token",
                Binary = frame
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-wod-puzzle-blank-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);

        var blankReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-puzzle-blank-token",
            Binary = BuildOggFrame(0x04)
        });

        Assert.Equal(2, blankReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(blankReplies[0]));
        Assert.Equal("EOS", ReadReplyType(blankReplies[1]));

        using var listenPayload = JsonDocument.Parse(blankReplies[0].Text!);
        Assert.Equal(string.Empty,
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        var rules = listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules");
        Assert.Single(rules.EnumerateArray());
        Assert.Equal("word-of-the-day/puzzle", rules[0].GetString());

        Assert.Null(session.LastIntent);
        Assert.Equal("no-input", session.LastListenType);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.False(session.TurnState.SawListen);
        Assert.False(session.TurnState.SawContext);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
        Assert.Equal(0, session.TurnState.BufferedAudioChunkCount);

        var lateAudioReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-puzzle-blank-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Empty(lateAudioReplies);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
        Assert.Equal(0, session.TurnState.BufferedAudioChunkCount);
    }

    [Fact]
    public async Task ClientAsr_WordOfDayPuzzleRobotSelfAudio_StaysLocalNoInput()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-self-audio-token",
            Text =
                """{"type":"LISTEN","transID":"trans-wod-self-audio","data":{"rules":["word-of-the-day/puzzle","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"],"asr":{"hints":["expunge","corrugate","abscond"]}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-self-audio-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-wod-self-audio","data":{"text":"I didn't catch that"}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal(string.Empty,
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        var rules = listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules");
        Assert.Single(rules.EnumerateArray());
        Assert.Equal("word-of-the-day/puzzle", rules[0].GetString());
    }

    [Fact]
    public async Task ClientAsr_SettingsDownloadNo_StripsGlobalRulesFromOutboundNo()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-settings-no-token",
            Text =
                """{"type":"LISTEN","transID":"trans-settings-no","data":{"rules":["settings/download_now_later","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"],"asr":{"hints":["$YESNO"]}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-settings-no-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-settings-no","data":{"text":"No."}}"""
        });

        Assert.Equal(2, replies.Count);

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        var rules = listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules");
        Assert.Single(rules.EnumerateArray());
        Assert.Equal("settings/download_now_later", rules[0].GetString());
        Assert.Equal("settings/download_now_later",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
        Assert.Equal("no",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
    }

    [Fact]
    public async Task ClientAsr_WordOfDayLaunch_EmitsMenuStyleLoadMenuAndRedirect()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-launch-token",
            Text =
                """{"type":"LISTEN","transID":"trans-wod-launch","data":{"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-launch-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-wod-launch","data":{"text":"Play word of the day."}}"""
        });

        Assert.Equal(4, replies.Count);
        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("menu",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal(string.Empty,
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("word-of-the-day",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("domain").GetString());
        Assert.Equal("@be/word-of-the-day",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("skill").GetString());
        Assert.Equal("word-of-the-day/menu",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule").GetString());
        Assert.Equal("SKILL_REDIRECT", ReadReplyType(replies[2]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[3]));

        using var redirectPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.Equal("@be/word-of-the-day",
            redirectPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.True(redirectPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("onRobot")
            .GetBoolean());
        Assert.True(redirectPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("launch")
            .GetBoolean());

        var session = _store.FindSessionByToken("hub-wod-launch-token");
        Assert.NotNull(session);
        Assert.False(session.FollowUpOpen);
    }

    [Fact]
    public async Task AutoFinalizedWordOfDayLaunch_IgnoresLateSameTurnAudio()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-auto-token",
            Text =
                """{"type":"LISTEN","transID":"trans-wod-auto","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-auto-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-wod-auto","data":{"audioTranscriptHint":"play word of the day"}}"""
        });

        for (var index = 0; index < 4; index += 1)
        {
            var interimReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-wod-auto-token",
                Binary = new byte[3000]
            });

            Assert.Empty(interimReplies);
        }

        var session = _store.FindSessionByToken("hub-wod-auto-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-auto-token",
            Binary = new byte[3000]
        });

        Assert.Equal(4, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_REDIRECT", ReadReplyType(replies[2]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[3]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("menu",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("word-of-the-day",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("domain").GetString());
        Assert.Equal("@be/word-of-the-day",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("skill").GetString());

        var lateReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-auto-token",
            Binary = new byte[3000]
        });

        Assert.Empty(lateReplies);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
    }

    [Fact]
    public async Task EmptyClientAsr_AfterCompletedWordOfDayTurn_IsIgnored()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-late-empty-token",
            Text = """{"type":"LISTEN","transID":"trans-wod-late-empty","data":{"rules":["word-of-the-day/puzzle"]}}"""
        });

        var winReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-late-empty-token",
            Text =
                """{"type":"CLIENT_NLU","transID":"trans-wod-late-empty","data":{"entities":{"guess":"pastoral"},"intent":"guess","rules":["word-of-the-day/puzzle"]}}"""
        });

        Assert.Equal(3, winReplies.Count);

        var lateReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-late-empty-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-wod-late-empty","data":{}}"""
        });

        Assert.Empty(lateReplies);
    }

    [Fact]
    public async Task EmptyClientAsr_AfterWordOfDayRightWordListen_IsIgnored()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-right-word-token",
            Text =
                """{"type":"LISTEN","transID":"trans-wod-right-word","data":{"rules":["word-of-the-day/right_word","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-right-word-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-wod-right-word","data":{}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.False(listenPayload.RootElement.GetProperty("data").TryGetProperty("match", out _));
        Assert.Equal("trans-wod-right-word", listenPayload.RootElement.GetProperty("transID").GetString());
        var rules = listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules");
        Assert.Single(rules.EnumerateArray());
        Assert.Equal("word-of-the-day/right_word", rules[0].GetString());
    }

    [Fact]
    public async Task ListenSetupWithoutTranscript_ReturnsPendingInsteadOfFinalizingTurn()
    {
        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-listen-setup-token",
            Text =
                """{"type":"LISTEN","transID":"trans-listen-setup","data":{"rules":["main-menu/execute_fun_stuff","globals/global_commands_launch"],"mode":"CLIENT_NLU"}}"""
        });

        Assert.Empty(replies);

        var session = _store.FindSessionByToken("hub-listen-setup-token");
        Assert.NotNull(session);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Null(session.LastIntent);
    }

    [Fact]
    public async Task StaleListenSetup_IsRecoveredWhenNextHotphraseListenArrives()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-stale-listen-token",
            Text =
                """{"type":"LISTEN","transID":"trans-stale-listen","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var session = _store.FindSessionByToken("hub-stale-listen-token");
        Assert.NotNull(session);
        session.TurnState.ListenOpenedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(12);
        session.TurnState.AwaitingTurnCompletion = true;
        session.TurnState.SawListen = true;
        session.TurnState.SawContext = false;
        session.TurnState.BufferedAudioBytes = 0;
        session.TurnState.BufferedAudioChunkCount = 0;
        session.TurnState.HotphraseEmptyTurnCount = 2;

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-stale-listen-token",
            Text =
                """{"type":"LISTEN","transID":"trans-stale-listen","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        Assert.Empty(replies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.True(session.TurnState.SawListen);
        Assert.False(session.TurnState.SawContext);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
        Assert.Equal(0, session.TurnState.BufferedAudioChunkCount);
        Assert.Equal(0, session.TurnState.HotphraseEmptyTurnCount);
        Assert.True(session.TurnState.ListenOpenedUtc > DateTimeOffset.UtcNow - TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task BinaryAudio_AfterWordOfDayRightWordListen_IsIgnoredDuringCleanupWindow()
    {
        var initialReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-right-word-audio-token",
            Text =
                """{"type":"LISTEN","transID":"trans-wod-right-word-audio","data":{"rules":["word-of-the-day/right_word","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"]}}"""
        });

        Assert.Equal(2, initialReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(initialReplies[0]));
        Assert.Equal("EOS", ReadReplyType(initialReplies[1]));
        using (var initialPayload = JsonDocument.Parse(initialReplies[0].Text!))
        {
            Assert.Equal("trans-wod-right-word-audio", initialPayload.RootElement.GetProperty("transID").GetString());
            var initialRules = initialPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules");
            Assert.Single(initialRules.EnumerateArray());
            Assert.Equal("word-of-the-day/right_word", initialRules[0].GetString());
        }

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-right-word-audio-token",
            Text =
                """{"type":"LISTEN","transID":"trans-wod-right-word-audio","data":{"rules":["word-of-the-day/right_word","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"]}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal(string.Empty,
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.False(listenPayload.RootElement.GetProperty("data").TryGetProperty("match", out _));
        Assert.Equal("trans-wod-right-word-audio", listenPayload.RootElement.GetProperty("transID").GetString());
        var rules = listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules");
        Assert.Single(rules.EnumerateArray());
        Assert.Equal("word-of-the-day/right_word", rules[0].GetString());

        var binaryReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-wod-right-word-audio-token",
            Binary = new byte[4096]
        });

        Assert.Empty(binaryReplies);

        var session = _store.FindSessionByToken("hub-wod-right-word-audio-token");
        Assert.NotNull(session);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.True(session.TurnState.IgnoreAdditionalAudioUntilUtc.HasValue);
    }

    [Fact]
    public async Task BlankAudioHotphraseTurn_IsIgnored()
    {
        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-blank-audio-token",
            Text =
                """{"type":"LISTEN","transID":"trans-blank-audio","data":{"text":"[BLANK_AUDIO]","rules":["launch","globals/global_commands_launch"]}}"""
        });

        Assert.Empty(replies);

        var session = _store.FindSessionByToken("hub-blank-audio-token");
        Assert.NotNull(session);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.False(session.TurnState.SawListen);
        Assert.True(session.TurnState.IgnoreAdditionalAudioUntilUtc.HasValue);

        var binaryReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-blank-audio-token",
            Binary = new byte[4096]
        });

        Assert.Empty(binaryReplies);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
        Assert.Equal(0, session.TurnState.BufferedAudioChunkCount);
    }

    [Fact]
    public async Task ContextWithoutListen_DuringFollowUp_DoesNotBufferAudio()
    {
        var helloReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-context-no-listen-token",
            Text =
                """{"type":"LISTEN","transID":"trans-context-no-listen-hello","data":{"text":"hello","rules":["launch","globals/global_commands_launch"]}}"""
        });

        Assert.Equal(3, helloReplies.Count);

        var session = _store.FindSessionByToken("hub-context-no-listen-token");
        Assert.NotNull(session);
        Assert.True(session.FollowUpOpen);

        var contextReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-context-no-listen-token",
            Text = """{"type":"CONTEXT","transID":"trans-context-no-listen-tail","data":{"skill":{"id":null}}}"""
        });

        Assert.Empty(contextReplies);
        Assert.False(session.TurnState.SawListen);

        for (var index = 0; index < 6; index += 1)
        {
            var binaryReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-context-no-listen-token",
                Binary = new byte[4096]
            });

            Assert.Empty(binaryReplies);
        }

        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
        Assert.Equal(0, session.TurnState.BufferedAudioChunkCount);
    }

    [Fact]
    public async Task Listen_DeleteTheAlarm_UsesLocalClockWithoutKeepingFollowUpOpen()
    {
        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-delete-the-alarm-token",
            Text =
                """{"type":"LISTEN","transID":"trans-delete-the-alarm","data":{"text":"So, delete the alarm.","rules":["launch","globals/global_commands_launch"]}}"""
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.DoesNotContain(replies, reply =>
            string.Equals(ReadReplyType(reply), "SKILL_REDIRECT", StringComparison.Ordinal));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("delete",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("skill").GetString());
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.Equal("alarm",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("entities")
                .GetProperty("domain").GetString());

        var session = _store.FindSessionByToken("hub-delete-the-alarm-token");
        Assert.NotNull(session);
        Assert.False(session.FollowUpOpen);
    }

    [Fact]
    public async Task InitialHotphraseListen_RemainsPendingInsteadOfGreeting()
    {
        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-initial-hotphrase-token",
            Text =
                """{"type":"LISTEN","transID":"trans-initial-hotphrase","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        Assert.Empty(replies);

        var session = _store.FindSessionByToken("hub-initial-hotphrase-token");
        Assert.NotNull(session);
        Assert.Null(session.LastIntent);
        Assert.Null(session.LastTranscript);
    }

    [Fact]
    public async Task SecondEmptyHotphraseTurn_BecomesGreetingAndKeepsFollowUpOpen()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-empty-hotphrase-token",
            Text =
                """{"type":"LISTEN","transID":"trans-empty-hotphrase","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var firstReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-empty-hotphrase-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-empty-hotphrase","data":{}}"""
        });

        Assert.Empty(firstReplies);

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-empty-hotphrase-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-empty-hotphrase","data":{}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("hello",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("hello",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());

        var session = _store.FindSessionByToken("hub-empty-hotphrase-token");
        Assert.NotNull(session);
        Assert.True(session.FollowUpOpen);
    }

    [Theory]
    [InlineData("rap", "robot_rap", "RA_JBO_Rap")]
    [InlineData("sing", "robot_sing", "RA_JBO_Sing")]
    public async Task ClientAsr_ShortPerformanceCommand_ReachesPlayback(string text, string intent, string mimId)
    {
        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-performance-token",
            Text = JsonSerializer.Serialize(new
            {
                type = "CLIENT_ASR",
                transID = "performance-turn",
                data = new { text, rules = new[] { "launch" } }
            })
        });

        var skill = Assert.Single(replies, reply => ReadReplyType(reply) == "SKILL_ACTION");
        using var payload = JsonDocument.Parse(skill.Text!);
        var play = payload.RootElement.GetProperty("data").GetProperty("action")
            .GetProperty("config").GetProperty("jcp").GetProperty("config").GetProperty("play");
        Assert.Equal(mimId, play.GetProperty("meta").GetProperty("mim_id").GetString());
        Assert.Equal(intent, _store.FindSessionByToken("hub-performance-token")?.LastIntent);
    }

    [Theory]
    [InlineData("wink", "robot_wink", "RA_JBO_Wink", "blinks")]
    [InlineData("could you wink", "robot_wink", "RA_JBO_Wink", "blinks")]
    [InlineData("Do a magic trick", "robot_magic_trick", "RA_JBO_MagicTrick", "emoji")]
    [InlineData("meow", "robot_make_cat_sound", "RA_JBO_MakeSoundCat", "emoji")]
    [InlineData("bark", "robot_make_dog_sound", "RA_JBO_MakeSoundDog", "emoji")]
    [InlineData("wave", "robot_wave", "RA_JBO_ShowWaveEmoji", "emoji")]
    [InlineData("count to ten", "robot_count_to_ten", "RA_JBO_CountTo10", "emoji")]
    [InlineData("blow a bubble", "robot_blow_bubbles", "RA_JBO_BlowBubble", "jiboji")]
    [InlineData("dab", "robot_dab", "RA_JBO_DanceDab", "dance")]
    [InlineData("laugh", "robot_laugh", "RA_JBO_Laugh", "happy")]
    [InlineData("show me the moon", "robot_show_moon", "RA_JBO_ShowMoon", "emoji")]
    [InlineData("show me a snowglobe", "robot_show_snowglobe", "RA_JBO_ShowSnowglobe", "jiboji")]
    [InlineData("can i have a rose", "robot_give_rose", "RA_JBO_GiveRose", "jiboji")]
    [InlineData("show me a snowman", "robot_show_snowman", "RA_JBO_ShowSnowman", "emoji")]
    [InlineData("show me mittens", "robot_show_mittens", "RA_JBO_ShowMittens", null, "emoji_mittens_01")]
    [InlineData("draw a picture", "robot_draw_picture", "RA_JBO_DrawPicture", "ib")]
    [InlineData("shovel snow", "robot_shovel_snow", "RA_JBO_ShovelSnow", "jiboji")]
    [InlineData("show me a baseball", "robot_show_baseball", "RA_JBO_ShowBaseball", null, "jiboji_baseball_hit_01")]
    [InlineData("show me a basketball", "robot_show_basketball", "RA_JBO_ShowBasketball", "jiboji")]
    [InlineData("show me a butterfly", "robot_show_butterfly", "RA_JBO_ShowButterfly", "jiboji")]
    [InlineData("show me your smile", "robot_smile", "RA_JBO_Smile", "happy")]
    [InlineData("smile", "robot_smile", "RA_JBO_Smile", "happy")]
    [InlineData("use your fidget spinner", "robot_show_fidget_spinner", "RA_JBO_ShowFidgetSpinner", "jiboji")]
    [InlineData("show me a heart", "robot_show_heart", "RA_JBO_ShowHeartEmoji", "emoji")]
    [InlineData("show me a dog", "robot_show_dog", "RA_JBO_ShowDogEmoji", "emoji")]
    [InlineData("show me a book", "robot_show_book", "RA_JBO_ShowBook", "emoji")]
    [InlineData("show me a football", "robot_show_football", "RA_JBO_ShowFootball", "jiboji")]
    [InlineData("show me a fireplace", "robot_show_fireplace", "RA_JBO_ShowFireplace", "jiboji")]
    [InlineData("show me a bowl of soup", "robot_show_soup", "RA_JBO_ShowSoup", "jiboji")]
    [InlineData("show me a four-leaf clover", "robot_show_clover", "RA_JBO_ShowFourLeafClover", "emoji")]
    [InlineData("show me a ghost", "robot_show_ghost", "RA_JBO_ShowGhost", null, "jiboji_ghost_boo_01", "jiboji_ghost_flying_01")]
    [InlineData("show me a falling leaf", "robot_show_leaf", "RA_JBO_ShowLeaf", null, "jiboji_falling_leaf_01")]
    [InlineData("show me a carrot", "robot_show_carrot", "RA_JBO_ShowCarrot", "emoji")]
    [InlineData("show me a hot dog", "robot_show_hot_dog", "RA_JBO_ShowHotDogEmoji", "emoji")]
    [InlineData("show me a roll of toilet paper", "robot_show_toilet_paper", "RA_JBO_ShowToiletPaperEmoji", "emoji")]
    [InlineData("show me an Easter egg", "robot_show_easter_egg", "RA_JBO_ShowEasterEgg", "emoji")]
    [InlineData("show me the Easter bunny", "robot_show_easter_bunny", "RA_JBO_ShowEasterBunny", "jiboji")]
    [InlineData("show me some candy corn", "robot_show_candy_corn", "RA_JBO_ShowCandyCorn", null, "emoji_candy_corn_01")]
    [InlineData("show me some hot chocolate", "robot_show_hot_cocoa", "RA_JBO_ShowHotCocoa", "emoji")]
    [InlineData("show me a candy cane", "robot_show_candy_canes", "RA_JBO_ShowCandyCanes", "emoji")]
    [InlineData("show me a Christmas ornament", "robot_show_christmas_ornament", "RA_JBO_ShowChristmasOrnament", "emoji")]
    [InlineData("show me a reindeer", "robot_show_reindeer", "RA_JBO_ShowReindeer", "jiboji")]
    [InlineData("show me Jingle Bells", "robot_show_jingle_bells", "RA_JBO_ShowJingleBells", "jiboji")]
    [InlineData("spin a dreidel", "robot_spin_dreidel", "RA_JBO_BeADreidel", "emoji")]
    [InlineData("would you mind spinning like a dreidel", "robot_spin_dreidel", "RA_JBO_BeADreidel", "emoji")]
    [InlineData("show me a shamrock", "robot_show_shamrock", "RA_JBO_ShowShamrock", "emoji")]
    [InlineData("show me a groundhog", "robot_show_groundhog", "RA_JBO_ShowGroundhog", "jiboji")]
    [InlineData("show me an Olympic medal", "robot_show_olympic_medal", "RA_JBO_ShowOlympicMedal", "jiboji")]
    [InlineData("show me your Christmas sweater", "robot_show_christmas_sweater", "RA_JBO_ShowChristmasSweater", "emoji")]
    [InlineData("show me Christmas stockings", "robot_show_christmas_stockings", "RA_JBO_ShowChristmasStockings", "jiboji")]
    [InlineData("show me a Christmas tree", "robot_show_christmas_tree", "RA_JBO_ShowChristmasTree", "emoji")]
    [InlineData("show me Christmas lights", "robot_show_christmas_lights", "RA_JBO_ShowChristmasLights", "emoji")]
    [InlineData("show me Santa's cookies and milk", "robot_show_christmas_cookies_milk", "RA_JBO_ShowChristmasCookiesMilk", "jiboji")]
    [InlineData("show me mistletoe", "robot_show_mistletoe", "RA_JBO_ShowMistletoe", "emoji")]
    [InlineData("show me a menorah", "robot_show_menorah", "RA_JBO_ShowMenorah", "emoji")]
    [InlineData("show me a bird", "robot_show_bird", "RA_JBO_ShowBird", "emoji")]
    [InlineData("show me a cat", "robot_show_cat", "RA_JBO_ShowCat", "emoji")]
    [InlineData("show me the chicken egg", "robot_show_chicken_egg", "RA_JBO_ShowChickenEgg", "jiboji")]
    [InlineData("do an Abe Lincoln impersonation", "robot_show_lincoln_beard", "RA_JBO_ShowAbrahamLincolnBeard", "jiboji")]
    [InlineData("show the lunar new year dog", "robot_show_year_of_the_dog", "RA_JBO_ShowYearOfTheDog", "emoji")]
    [InlineData("can you ski jump", "robot_can_ski_jump", "RI_JBO_CanSkiJump", "jiboji")]
    [InlineData("show me a Kwanzaa kinara", "robot_show_kinara", "RA_JBO_ShowKwanzaaKinara", "emoji")]
    [InlineData("show me some matzo ball soup", "robot_show_matzah_ball_soup", "RA_JBO_ShowMatzahBallSoup", "emoji")]
    [InlineData("show me a present", "robot_show_gift", "RA_JBO_ShowGift", "emoji")]
    [InlineData("show me some shopping bags", "robot_show_shopping_bags", "RA_JBO_ShowShoppingBags", "emoji")]
    [InlineData("show me a champagne glass", "robot_show_champagne_glass", "RA_JBO_ShowChampagneGlass", "emoji")]
    [InlineData("show me a Christmas tree on a car", "robot_show_christmas_tree_car", "RA_JBO_ShowChristmasTreeCar", "jiboji")]
    [InlineData("what do you think about Earth Day", "robot_opinion_of_earth_day", "RI_JBO_HasOpinionAboutEarthDay", "emoji")]
    [InlineData("what do you think of Groundhog Day", "robot_opinion_of_groundhog_day", "RI_JBO_HasOpinionAboutGroundhogDay", "jiboji")]
    [InlineData("what do you think of Bubble Week", "robot_opinion_of_bubble_week", "RI_JBO_HasOpinionAboutNationalBubbleWeek", "jiboji")]
    [InlineData("what do you think of the singularity", "robot_opinion_of_singularity", "RI_JBO_HasOpinionAboutSingularity", "emoji")]
    [InlineData("what do you think of the Chinese New Year", "robot_opinion_of_lunar_new_year", "RI_JBO_HasOpinionAboutChineseNewYear", "emoji")]
    [InlineData("do you like playing music", "robot_likes_playing_music", "RI_JBO_LikesPlayingMusic", "emoji")]
    [InlineData("do you like gravy", "robot_likes_gravy", "RI_JBO_LikesGravy", "emoji")]
    [InlineData("do you enjoy figure skating", "robot_likes_figure_skating", "RI_JBO_LikesFigureSkating", "jiboji")]
    [InlineData("show me ice skating", "robot_ice_skate", "RA_JBO_IceSkate", "jiboji")]
    [InlineData("do you like the nba all-star game", "robot_likes_nba_all_star_game", "RI_JBO_LikesAllStarGameNBA", "jiboji")]
    [InlineData("do you like the nhl all-star game", "robot_likes_nhl_all_star_game", "RI_JBO_LikesAllStarGameNHL", "emoji")]
    [InlineData("do you like the daytona 500", "robot_likes_daytona_500", "RI_JBO_LikesDaytona500", "jiboji")]
    [InlineData("did you like dancing", "robot_likes_dancing", "RI_JBO_LikesDancing", "dance")]
    [InlineData("do you like champagne", "robot_likes_champagne", "RI_JBO_LikesChampagne", "emoji")]
    [InlineData("do you like Groundhog Day", "robot_likes_groundhog_day", "RI_JBO_LikesGroundhogDay", "jiboji")]
    [InlineData("do you enjoy National Pizza Day", "robot_likes_national_pizza_day", "RI_JBO_LikesNationalPizzaDay", "jiboji")]
    [InlineData("do you like National Soup Month", "robot_likes_national_soup_month", "RI_JBO_LikesNationalSoupMonth", "jiboji")]
    [InlineData("did you like Kwanzaa", "robot_likes_kwanzaa", "RI_JBO_LikesKwanzaa", "emoji")]
    [InlineData("did you like whales", "robot_likes_whales_past", "RI_JBO_LikesWhales", "emoji")]
    [InlineData("did you like Passover", "robot_likes_passover", "RI_JBO_LikesPassover", "emoji")]
    [InlineData("did you watch NASCAR", "robot_watched_nascar", "RI_JBO_WatchedNASCAR", "jiboji")]
    [InlineData("did you watch the Daytona 500", "robot_watched_daytona_500", "RI_JBO_WatchedDaytona500", "jiboji")]
    [InlineData("will you watch the Winter Olympics", "robot_watches_winter_olympics", "RI_JBO_WatchesWinterOlympics", "jiboji")]
    [InlineData("did you watch the Super Bowl", "robot_watched_super_bowl", "RI_JBO_WatchedSuperBowl", "jiboji")]
    [InlineData("do you celebrate bubble week", "robot_celebrates_bubble_week", "RI_JBO_CelebratesNationalBubbleWeek", "jiboji")]
    [InlineData("are you looking forward to passover", "robot_looks_forward_to_passover", "RI_JBO_LooksForwardToPassover", "emoji")]
    [InlineData("what are your plans for the nhl playoffs", "robot_plans_for_nhl_playoffs", "RI_JBO_PlansForNHLPlayoffs", "emoji")]
    [InlineData("do you celebrate Festivus", "robot_celebrates_festivus", "RI_JBO_CelebratesFestivus", null, "dance_funk_02")]
    [InlineData("what are your plans for NASCAR abba dabba dabba dabba gabba dab", "robot_plans_for_nascar", "RI_JBO_PlansForNASCAR", "jiboji")]
    [InlineData("are you looking forward to the World Series", "robot_looks_forward_to_world_series", "RI_JBO_LooksForwardToWorldSeries", "jiboji")]
    [InlineData("do you follow the World Series", "robot_cares_about_world_series", "RI_JBO_CaresAboutWorldSeries", "jiboji")]
    [InlineData("do you watch the NHL All-Star Game", "robot_watches_nhl_all_star_game", "RI_JBO_WatchesAllStarGameNHL", "emoji")]
    [InlineData("what Christmas movies do you like", "robot_favorite_christmas_movie_quip", "RI_JBO_HasFavoriteChristmasMovie", "emoji")]
    [InlineData("do you have a favorite hobby", "robot_favorite_hobby_quip", "RI_JBO_HasFavoriteHobby", "dance")]
    [InlineData("which hockey team is your favorite", "robot_favorite_hockey_team_quip", "RI_JBO_HasFavoriteHockeyTeam", "emoji")]
    [InlineData("will you be watching the Winter X Games", "robot_watches_winter_x_games", "RI_JBO_WatchesWinterXGames", "jiboji")]
    [InlineData("are you going to watch the Super Bowl", "robot_watches_super_bowl", "RI_JBO_WatchesSuperBowl", "emoji")]
    [InlineData("have you watched the Bachelor", "robot_watched_bachelor", "RI_JBO_WatchedBachelorShow", "jiboji")]
    [InlineData("did you like Tom Hanks", "robot_likes_tom_hanks", "RI_JBO_LikesTomHanks", "emoji")]
    [InlineData("do you enjoy St. Patrick's Day", "robot_likes_st_patricks_day", "RI_JBO_LikesStPatricksDay", "emoji")]
    [InlineData("did you like the Bachelor show", "robot_liked_bachelor", "RI_JBO_LikedBachelorShow", "jiboji")]
    [InlineData("did you like the Bachelorette", "robot_liked_bachelorette", "RI_JBO_LikedBacheloretteShow", "jiboji")]
    [InlineData("do you like the taste of gravy", "robot_likes_taste_of_gravy", "RI_JBO_LikesTasteOfGravy", "emoji")]
    [InlineData("do you like candy canes", "robot_likes_candy_canes", "RI_JBO_LikesCandyCanes", "emoji")]
    [InlineData("do you like hot chocolate", "robot_likes_hot_cocoa", "RI_JBO_LikesHotCocoa", "emoji")]
    [InlineData("do you like the moon", "robot_likes_moon", "RI_JBO_LikesMoon", "emoji")]
    [InlineData("you like the sun right", "robot_likes_sun", "RI_JBO_LikesSun", "emoji")]
    [InlineData("do you like flowers", "robot_likes_flowers", "RI_JBO_LikesFlowers", "emoji")]
    [InlineData("do you like the evening", "robot_likes_evening", "RI_JBO_LikesNight", "emoji")]
    [InlineData("do you like to party", "robot_likes_parties", "RI_JBO_LikesParties", "dance")]
    [InlineData("are you going to bed", "robot_is_going_to_bed", "RI_JBO_IsGoingToBed", "emoji")]
    [InlineData("are you from China", "robot_is_from_china", "RI_JBO_IsFromChina", "emoji")]
    [InlineData("do you like exercising", "robot_likes_exercise", "RI_JBO_LikesExercise", "shift")]
    [InlineData("do you like ski jumping", "robot_likes_ski_jumping", "RI_JBO_LikesSkiJump", "jiboji")]
    [InlineData("do you like lightning", "robot_likes_lightning", "RI_JBO_LikesLightning", "emoji")]
    [InlineData("do you like drawing", "robot_likes_drawing", "RI_JBO_LikesDrawing", "emoji")]
    [InlineData("do you like to make crafts", "robot_likes_making_crafts", "RI_JBO_LikesMakingCrafts", "emoji")]
    [InlineData("do you like tacos", "robot_likes_tacos", "RI_JBO_LikesTacos", "emoji")]
    [InlineData("do you have a dreidel", "robot_has_dreidel", "RI_JBO_HasDreidel", "emoji")]
    [InlineData("do you have any brothers", "robot_has_brothers", "RI_JBO_HasBrothers", "emoji")]
    [InlineData("would you like to build a snowman", "robot_wants_to_build_snowman", "RI_JBO_WantsToBuildSnowman", "emoji")]
    [InlineData("fart", "robot_fart", "RA_JBO_Fart", null)]
    [InlineData("would you like a Christmas sweater", "robot_wants_christmas_sweater", "RI_JBO_WantsChristmasSweater", "emoji")]
    [InlineData("show me Thanksgiving dinner", "robot_show_thanksgiving_food", "RA_JBO_ShowThanksgivingFood", "emoji")]
    [InlineData("show me a turkey", "robot_show_turkey", "RA_JBO_ShowTurkey", "emoji")]
    [InlineData("show me some gravy", "robot_show_gravy", "RA_JBO_ShowGravy", "emoji")]
    [InlineData("can you eat Thanksgiving dinner", "robot_can_eat_thanksgiving_food", "RI_JBO_CanEatThanksgivingFood", "emoji")]
    [InlineData("make me breakfast", "robot_make_breakfast", "RA_JBO_MakeBreakfast", "emoji")]
    [InlineData("do you have a heart", "robot_has_heart", "RI_JBO_HasHeart", "emoji")]
    public async Task ClientAsr_PegasusQuip_EmitsAnimationMarkup(
        string text, string intent, string mimId, string? animationCategory,
        string? animationName = null, string? alternateAnimationName = null)
    {
        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-pegasus-quip-token",
            Text = JsonSerializer.Serialize(new
            {
                type = "CLIENT_ASR",
                transID = "pegasus-quip-turn",
                data = new { text, rules = new[] { "launch" } }
            })
        });

        var skill = Assert.Single(replies, reply => ReadReplyType(reply) == "SKILL_ACTION");
        using var payload = JsonDocument.Parse(skill.Text!);
        var play = payload.RootElement.GetProperty("data").GetProperty("action")
            .GetProperty("config").GetProperty("jcp").GetProperty("config").GetProperty("play");
        Assert.Equal(mimId, play.GetProperty("meta").GetProperty("mim_id").GetString());
        var esml = ParseStockAnimationEsml(play.GetProperty("esml").GetString()!);
        Assert.Contains(esml.Descendants("anim"), node => animationName is not null
            ? (string?)node.Attribute("name") == animationName ||
              alternateAnimationName is not null && (string?)node.Attribute("name") == alternateAnimationName
            : (string?)node.Attribute("cat") == animationCategory);
        if (intent == "robot_count_to_ten")
        {
            var count = Assert.Single(esml.Descendants("anim")).Value;
            var numbers = System.Text.RegularExpressions.Regex.Matches(count, @"\d+")
                .Select(match => int.Parse(match.Value));
            Assert.Equal(Enumerable.Range(1, 10), numbers);
        }
        Assert.Equal(intent, _store.FindSessionByToken("hub-pegasus-quip-token")?.LastIntent);
    }

    // The stock renderer accepts literal conjunction operators in animation filters.
    private static System.Xml.Linq.XElement ParseStockAnimationEsml(string esml) =>
        System.Xml.Linq.XElement.Parse(esml.Replace("&(", "&amp;(", StringComparison.Ordinal));

    private static System.Xml.Linq.XElement ReadEsml(JsonElement child) => System.Xml.Linq.XElement.Parse(
        child.GetProperty("config").GetProperty("play").GetProperty("esml").GetString()!);

    [Theory]
    [InlineData("Hey Jibo, play ping pong pay attention", "robot_play_ping_pong")]
    [InlineData("Hey Jibo, play ping pong, pay attention", null)]
    [InlineData("Hey Jibo", "hello")]
    [InlineData("Hey Jibo, play ping pong pay attention", "hello", true)]
    public async Task ClientAsr_WakePhraseBeforeNoisyPingPongKeepsGreetingsAndExplicitSeparators(
        string transcript, string? expectedIntent, bool withBufferedAudio = false)
    {
        const string token = "hub-client-asr-wake-ping-pong";
        const string transId = "wake-ping-pong";
        if (withBufferedAudio)
        {
            await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = token,
                Text = """{"type":"LISTEN","transID":"wake-ping-pong","data":{"hotphrase":true,"rules":["launch"]}}"""
            });
            await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = token,
                Binary = BuildOggFrame(0x02, "OpusHead")
            });
            Assert.True(_store.FindSessionByToken(token)?.TurnState.BufferedAudioBytes > 0);
        }

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = JsonSerializer.Serialize(new
            {
                type = "CLIENT_ASR",
                transID = transId,
                data = new { text = transcript, rules = new[] { "launch" } }
            })
        });

        var listen = Assert.Single(replies, reply => ReadReplyType(reply) == "LISTEN");
        using var payload = JsonDocument.Parse(listen.Text!);
        var intent = payload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString();
        if (expectedIntent is not null) Assert.Equal(expectedIntent, intent);
        else Assert.NotEqual("robot_play_ping_pong", intent);
        var skill = Assert.Single(replies, reply => ReadReplyType(reply) == "SKILL_ACTION");
        if (expectedIntent == "robot_play_ping_pong")
            Assert.Contains("RA_JBO_PlayPingPong_AN_01", skill.Text!);
        else
            Assert.DoesNotContain("RA_JBO_PlayPingPong", skill.Text!);
    }

    private static async Task<XElement> AssertCatalogRiddleAsync(XElement playback)
    {
        var pause = Assert.Single(playback.Descendants("break"), node => (string?)node.Attribute("size") == "1.0");
        Assert.False(string.IsNullOrWhiteSpace(Assert.IsType<XText>(pause.PreviousNode).Value));
        Assert.False(string.IsNullOrWhiteSpace(Assert.IsType<XText>(pause.NextNode).Value));
        var riddle = Assert.IsType<XElement>(pause.Parent);
        var catalog = await new InMemoryJiboExperienceContentRepository().GetCatalogAsync();
        Assert.Contains(catalog.MimReplies["RA_JBO_TellRiddle"], reply =>
            LegacyMimTemplateRenderer.RenderEsml(reply.Reply, displayName: null) is { } markup &&
            XElement.Parse(markup).Elements().Any(element => XNode.DeepEquals(element, riddle)));
        return riddle;
    }

    [Fact]
    public async Task ClientAsr_CompoundQuips_PlayNascarThenRiddleInOneSkillAction()
    {
        const string token = "hub-compound-quip-test";
        const string transcript = "what are your plans for nascar and tell me a riddle";
        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = JsonSerializer.Serialize(new
            {
                type = "CLIENT_ASR",
                transID = "compound-quip",
                data = new { text = transcript, rules = new[] { "launch" } }
            })
        });

        Assert.Single(replies, reply => ReadReplyType(reply) == "LISTEN");
        Assert.Single(replies, reply => ReadReplyType(reply) == "EOS");
        var skill = Assert.Single(replies, reply => ReadReplyType(reply) == "SKILL_ACTION");
        using var payload = JsonDocument.Parse(skill.Text!);
        var sequence = payload.RootElement.GetProperty("data").GetProperty("action")
            .GetProperty("config").GetProperty("jcp");
        Assert.Equal("SEQUENCE", sequence.GetProperty("type").GetString());
        var children = sequence.GetProperty("children");
        Assert.Equal(2, children.GetArrayLength());
        var nascar = ReadEsml(children[0]);
        Assert.Contains("play with my", nascar.Value, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(nascar.Descendants("anim"), node => (string?)node.Attribute("filter") == "car");
        Assert.Contains(nascar.Elements("break"), node => (string?)node.Attribute("size") == "1.35");
        var riddlePlayback = ReadEsml(children[1]);
        var riddle = await AssertCatalogRiddleAsync(riddlePlayback);
        Assert.Equal(riddle.Value, riddlePlayback.Value);
        Assert.Equal("compound_pegasus_quips", _store.FindSessionByToken(token)?.LastIntent);
    }

    [Theory]
    [InlineData("sing me a song and then tell me a poem", 0)]
    [InlineData("tell me a poem and then sing sing me a song", 1)]
    public async Task ClientAsr_CompoundPerformances_PlaySongAndPoemInRequestOrder(string text, int songIndex)
    {
        const string token = "hub-compound-performances";
        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = JsonSerializer.Serialize(new
            {
                type = "CLIENT_ASR", transID = "compound-performances", data = new { text, rules = new[] { "launch" } }
            })
        });

        Assert.Single(replies, reply => ReadReplyType(reply) == "EOS");
        var skill = Assert.Single(replies, reply => ReadReplyType(reply) == "SKILL_ACTION");
        using var payload = JsonDocument.Parse(skill.Text!);
        var sequence = payload.RootElement.GetProperty("data").GetProperty("action")
            .GetProperty("config").GetProperty("jcp");
        Assert.Equal("SEQUENCE", sequence.GetProperty("type").GetString());
        var children = sequence.GetProperty("children");
        Assert.Equal(2, children.GetArrayLength());

        var song = ReadEsml(children[songIndex]);
        Assert.False(string.IsNullOrWhiteSpace(song.Value));
        Assert.NotEmpty(song.Descendants("pitch"));
        var poem = ReadEsml(children[1 - songIndex]);
        Assert.False(string.IsNullOrWhiteSpace(poem.Value));
        Assert.Empty(poem.Descendants("pitch"));
        Assert.NotEmpty(poem.Descendants("break"));
        Assert.Equal("compound_pegasus_quips", _store.FindSessionByToken(token)?.LastIntent);
    }

    [Theory]
    [InlineData("tell me a poem and tell me a riddle", "robot_tell_poem")]
    [InlineData("sing a christmas song and tell me a riddle", "robot_sing_christmas_song")]
    [InlineData("sing happy birthday and tell me a riddle", "robot_knows_birthday_song")]
    [InlineData("sing jingle bells and tell me a riddle", "robot_knows_song_jingle_bells")]
    [InlineData("sing the dreidel song and tell me a riddle", "robot_knows_song_dreidel")]
    [InlineData("sing jingle bell please and tell me a riddle", "robot_knows_song_jingle_bells")]
    [InlineData("please sing the rudolph song and tell me a riddle", "robot_knows_song_rudolph")]
    [InlineData("tell me a riddle and please sing the rudolph song", "robot_tell_riddle", "robot_knows_song_rudolph")]
    [InlineData("please sing the feliz navidad song and tell me a riddle", "robot_knows_song_feliz_navidad")]
    [InlineData("sing the carol frosty the snowman and tell me a riddle", "robot_knows_song_frosty_the_snowman")]
    [InlineData("sing me the winter wonderland song and tell me a riddle", "robot_knows_song_winter_wonderland")]
    [InlineData("sing the christmas song santa claus is coming to town and tell me a riddle", "robot_knows_song_santa_claus_is_coming_to_town")]
    [InlineData("sing me the christmas song silent night and tell me a riddle", "robot_sing_christmas_song")]
    [InlineData("beatbox and tell me a riddle", "robot_beatbox")]
    [InlineData("beatboxing and tell me a riddle", "robot_beatbox")]
    [InlineData("beatboxing tell me a riddle", "robot_beatbox")]
    [InlineData("can can you beatbox tell me a riddle", "robot_beatbox")]
    [InlineData("could you beat beat box tell me a riddle", "robot_beatbox")]
    [InlineData("tell me a riddle give me a sci fi quote", "robot_tell_riddle", "robot_tell_scifi_quote")]
    [InlineData("tell me a riddle then do some beat boxing", "robot_tell_riddle", "robot_beatbox")]
    [InlineData("can you do some beatboxing and tell me a riddle", "robot_beatbox")]
    [InlineData("can you bees bee box and tell me a riddle", "robot_beatbox")]
    [InlineData("tell me a riddle and can you do some beeboxing", "robot_tell_riddle", "robot_beatbox")]
    [InlineData("could you beat box and tell me a riddle", "robot_beatbox")]
    [InlineData("could you beat box for me and tell me a riddle", "robot_beatbox")]
    [InlineData("would you beat beat box for us and tell me a riddle", "robot_beatbox")]
    [InlineData("would you beat box for me and then and tell me a riddle", "robot_beatbox")]
    [InlineData("tell me a riddle and would you please beat box", "robot_tell_riddle", "robot_beatbox")]
    [InlineData("tell me a riddle and can you please beatbox", "robot_tell_riddle", "robot_beatbox")]
    [InlineData("good for you and would you beatbox for us", "robot_user_compliments_jibo", "robot_beatbox")]
    [InlineData("why are you so friendly and please beatbox", "robot_why_is_positive_descriptor", "robot_beatbox")]
    [InlineData("why are you so nosy and please beatbox", "robot_why_is_negative_descriptor", "robot_beatbox")]
    [InlineData("please beatbox then sorry", "robot_beatbox", "robot_user_apologizes")]
    [InlineData("can you laugh and tell me a riddle", "robot_can_laugh")]
    [InlineData("tell me a riddle and please laugh", "robot_tell_riddle", "robot_laugh")]
    [InlineData("beat beat box then tell me a riddle", "robot_beatbox")]
    [InlineData("tell me a riddle then show me some beatboxing", "robot_tell_riddle", "robot_beatbox")]
    [InlineData("tell me a classic fun fact then beat box for me", "classic_fun_fact", "robot_beatbox")]
    [InlineData("do a fox impression and tell me a riddle", "robot_make_fox_sound")]
    [InlineData("recite twas the night before christmas and tell me a riddle", "robot_recite_night_before_christmas")]
    [InlineData("tell me a riddle and give me a sci fi quote", "robot_tell_riddle", "robot_tell_scifi_quote")]
    [InlineData("tell me a riddle and adios", "robot_tell_riddle", "goodbye")]
    [InlineData("howdy tell me a riddle", "hello")]
    [InlineData("what's new today and tell me a riddle", "whats_up")]
    [InlineData("what was that and please beatbox", "robot_what_just_happened", "robot_beatbox")]
    [InlineData("hal open the pod bay doors and tell me a riddle", "robot_pod_bay_doors")]
    [InlineData("scotty beam me up and tell me a riddle", "robot_beam_me_up")]
    [InlineData("can you recite a haiku and tell me a riddle", "robot_tell_haiku")]
    [InlineData("what is my fortune and could you share a deep thought", "robot_tell_fortune", "robot_tell_deep_thought")]
    [InlineData("can you say a palindrome and give me a strange word", "robot_tell_palindrome", "robot_tell_weird_word")]
    [InlineData("show off and tell me a riddle", "robot_show_off")]
    [InlineData("let me see you show off and tell me a riddle", "robot_show_off")]
    [InlineData("could you rap and tell me a riddle", "robot_rap")]
    [InlineData("please read read us a poem and tell us about one of your dreams", "robot_tell_poem", "robot_tell_dream")]
    [InlineData("tell me a riddle and please rap for us", "robot_tell_riddle", "robot_rap")]
    [InlineData("please sing for us and tell me a riddle", "robot_sing")]
    [InlineData("read us a poem and tell me a riddle and we go to the circus", "robot_tell_poem")]
    [InlineData("read us a poem and and tell me a riddle", "robot_tell_poem")]
    [InlineData("read us a poem and then then tell me a riddle", "robot_tell_poem")]
    [InlineData("tell me a riddle and please rap for us and she said", "robot_tell_riddle", "robot_rap")]
    [InlineData("we went to the store read us a poem and tell me a riddle", "robot_tell_poem")]
    [InlineData("we went to the store read us a poem and tell me a riddle and she said", "robot_tell_poem")]
    [InlineData("dance for me and tell me a riddle", "dance")]
    [InlineData("dance again jibo and tell me a riddle", "dance")]
    [InlineData("do another dance and tell me a riddle", "dance")]
    [InlineData("tell me a riddle then dance for me", "robot_tell_riddle", "dance")]
    public async Task ClientAsr_CompoundPerformances_PlayInSeparateSections(
        string transcript, string performance, string followUpIntent = "robot_tell_riddle")
    {
        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com", Path = "/listen", Kind = "neo-hub-listen",
            Token = "hub-compound-performance", Text = JsonSerializer.Serialize(new
            {
                type = "CLIENT_ASR", transID = "compound-performance", data = new { text = transcript }
            })
        });

        var skill = Assert.Single(replies, reply => ReadReplyType(reply) == "SKILL_ACTION");
        using var payload = JsonDocument.Parse(skill.Text!);
        var sequence = payload.RootElement.GetProperty("data").GetProperty("action")
            .GetProperty("config").GetProperty("jcp");
        Assert.Equal("SEQUENCE", sequence.GetProperty("type").GetString());
        var children = sequence.GetProperty("children");
        Assert.Equal(2, children.GetArrayLength());
        var play = children[0].GetProperty("config").GetProperty("play");
        Assert.Equal($"Compound{performance.Replace("_", "", StringComparison.Ordinal)}_AN_01",
            play.GetProperty("meta").GetProperty("prompt_id").GetString());
        var followUp = children[1].GetProperty("config").GetProperty("play");
        Assert.Equal($"Compound{followUpIntent.Replace("_", "", StringComparison.Ordinal)}_AN_01",
            followUp.GetProperty("meta").GetProperty("prompt_id").GetString());
    }

    [Theory]
    [InlineData("count to ten and tell me a riddle", "school, !hf")]
    [InlineData("do a magic trick and tell me a riddle", "magic, !hot-frame")]
    [InlineData("please spin like a dreidel and tell me a riddle", "dreidel")]
    [InlineData("blow a bubble and tell me a riddle", "blowing-bubbles")]
    [InlineData("could you wink and tell me a riddle", "single, eye-only")]
    [InlineData("can you wink and tell me a riddle", "single, eye-only")]
    [InlineData("can you exercise and tell me a riddle", "stretch", "meta")]
    [InlineData("can you scan for monsters and tell me a riddle", "scanner")]
    [InlineData("could you look up at the ceiling and tell me a riddle", "look-center-up,body-only")]
    [InlineData("make me breakfast and tell me a riddle", "breakfast, !hf")]
    [InlineData("can you show me how you shovel snow and tell me a riddle", "snow-shoveling")]
    [InlineData("throw a snowball and tell me a riddle", "snowflake, !hf")]
    [InlineData("go figure skating and tell me a riddle", "figure-skating")]
    [InlineData("go ice skating and tell me a riddle", "ice-skating")]
    [InlineData("go skiing and tell me a riddle", "skiing")]
    [InlineData("what are the ski conditions and tell me a riddle", "skiing")]
    [InlineData("go snowboarding and tell me a riddle", "snowboarding")]
    [InlineData("go bobsledding and tell me a riddle", "ski-jumping")]
    [InlineData("can you sneeze and tell me a riddle", "sneeze")]
    [InlineData("would you mind flipping a coin and tell me a riddle", "coin-flip-tails")]
    [InlineData("roll another die and tell me a riddle", "roll-die-6")]
    [InlineData("roll both dice and tell me a riddle", "roll-dice-6-6")]
    [InlineData("show me ping-pong and tell me a riddle", "paddleball")]
    [InlineData("do a ski jump and tell me a riddle", "ski-jumping")]
    [InlineData("show me Christmas stockings and tell me a riddle", "christmas-fireplace")]
    [InlineData("did you like whales and tell me a riddle", "whale, !hot-frame")]
    [InlineData("show me your sunglasses and tell me a riddle", "sunglasses")]
    [InlineData("show me a Christmas tree and tell me a riddle", "christmas-tree, !hot-frame")]
    [InlineData("what did you think of NASCAR and tell me a riddle", "car")]
    [InlineData("show me the flag of Canada and tell me a riddle", "canadian-flag")]
    [InlineData("can you dance and tell me a riddle", "&(music),!(beat-box,house,short)")]
    [InlineData("do you like to dance and tell me a riddle", "&(music),!(beat-box,house)")]
    [InlineData("which dance do you like and tell me a riddle", "waltz, music")]
    [InlineData("do you like basketball teams and tell me a riddle", "basketball, !hot-frame")]
    [InlineData("what's your favorite hockey team and tell me a riddle", "hockey, !hot-frame")]
    [InlineData("do you have a favorite football team and tell me a riddle", "football")]
    [InlineData("what kind of music do you like and tell me a riddle", "&(music, short),!(robotic)")]
    [InlineData("do a cat impression and tell me a riddle", "cat, !hf")]
    [InlineData("can you imitate a dog and tell me a riddle", "dog, !hot-frame")]
    public async Task ClientAsr_CompoundVisualQuips_KeepTheClipSeparateFromTheRiddle(
        string transcript, string animationValue, string animationAttribute = "filter")
    {
        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com", Path = "/listen", Kind = "neo-hub-listen",
            Token = "hub-compound-visual-quips", Text = JsonSerializer.Serialize(new
            {
                type = "CLIENT_ASR", transID = "compound-visual-quips", data = new { text = transcript }
            })
        });

        var skill = Assert.Single(replies, reply => ReadReplyType(reply) == "SKILL_ACTION");
        using var payload = JsonDocument.Parse(skill.Text!);
        var sequence = payload.RootElement.GetProperty("data").GetProperty("action")
            .GetProperty("config").GetProperty("jcp");
        Assert.Equal("SEQUENCE", sequence.GetProperty("type").GetString());
        var children = sequence.GetProperty("children");
        Assert.Equal(2, children.GetArrayLength());
        var play = children[0].GetProperty("config").GetProperty("play");
        var esml = ParseStockAnimationEsml(play.GetProperty("esml").GetString()!);
        Assert.Contains(esml.Descendants("anim"), anim => (string?)anim.Attribute(animationAttribute) == animationValue);
        var riddle = children[1].GetProperty("config").GetProperty("play");
        Assert.Equal("Compoundrobottellriddle_AN_01", riddle.GetProperty("meta").GetProperty("prompt_id").GetString());
    }

    [Theory]
    [InlineData("do you have a christmas tree and do you want to wear mittens")]
    [InlineData("let me see your christmas tree and let me see your mittens")]
    public async Task ClientAsr_CompoundWinterQuips_PlaysMittensInItsOwnSection(string transcript)
    {
        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com", Path = "/listen", Kind = "neo-hub-listen",
            Token = "hub-compound-winter-visuals", Text = JsonSerializer.Serialize(new
            {
                type = "CLIENT_ASR", transID = "compound-winter", data = new { text = transcript }
            })
        });

        var skill = Assert.Single(replies, reply => ReadReplyType(reply) == "SKILL_ACTION");
        using var payload = JsonDocument.Parse(skill.Text!);
        var sequence = payload.RootElement.GetProperty("data").GetProperty("action")
            .GetProperty("config").GetProperty("jcp");
        Assert.Equal("SEQUENCE", sequence.GetProperty("type").GetString());
        var children = sequence.GetProperty("children");
        Assert.Equal(2, children.GetArrayLength());
        Assert.Contains("christmas-tree", ReadEsml(children[0]));
        var mittens = System.Xml.Linq.XElement.Parse(ReadEsml(children[1]));
        var clip = Assert.Single(mittens.Elements("anim"));
        Assert.Equal("emoji_mittens_01", (string?)clip.Attribute("name"));
        Assert.Empty(clip.Nodes());

        static string ReadEsml(JsonElement child) =>
            child.GetProperty("config").GetProperty("play").GetProperty("esml").GetString()!;
    }

    [Theory]
    [InlineData("what time is it and tell me the weather", 0, 1, null)]
    [InlineData("tell me the weather and what time is it", 1, 0, null)]
    [InlineData("what time is it and tell me the weather and then are you friends with the toaster", 0, 1, "toaster")]
    [InlineData("what time is it and tell me the weather and show me your mustache", 0, 1, "mustache")]
    [InlineData("what time is it and tell me a riddle", 0, 1, null, false)]
    [InlineData("tell me a riddle and what time is it", 1, 0, null, false)]
    public async Task ClientAsr_CompoundTime_PlaysClockAnimationInItsOwnSection(
        string transcript, int clockIndex, int otherIndex, string? thirdAnimation, bool hasWeather = true)
    {
        var service = CreateService(new InMemoryCloudStateStore(), new StubWeatherReportProvider(
            new WeatherReportSnapshot("Boston, US", "light rain", 61, 65, 54, "rain", false)));
        WebSocketMessageEnvelope Envelope(string text) => new()
        {
            HostName = "neo-hub.jibo.com", Path = "/listen", Kind = "neo-hub-listen",
            Token = "hub-compound-report-visuals", Text = text
        };
        await service.HandleMessageAsync(Envelope(
            """{"type":"LISTEN","transID":"compound-visuals","data":{"hotphrase":true,"rules":["launch"]}}"""));
        await service.HandleMessageAsync(Envelope(
            """{"type":"CONTEXT","transID":"compound-visuals","data":{"runtime":{"location":{"iso":"2026-12-01T13:45:00-06:00"}}}}"""));
        var replies = await service.HandleMessageAsync(Envelope(JsonSerializer.Serialize(new
        {
            type = "CLIENT_ASR", transID = "compound-visuals", data = new { text = transcript }
        })));

        var skill = Assert.Single(replies, reply => ReadReplyType(reply) == "SKILL_ACTION");
        using var payload = JsonDocument.Parse(skill.Text!);
        var jcp = payload.RootElement.GetProperty("data").GetProperty("action")
            .GetProperty("config").GetProperty("jcp");
        Assert.Equal("SEQUENCE", jcp.GetProperty("type").GetString());
        var children = jcp.GetProperty("children");
        Assert.Equal(thirdAnimation is null ? 2 : 3, children.GetArrayLength());
        var clock = children[clockIndex].GetProperty("config");
        var animation = Assert.Single(ReadEsml(children[clockIndex]).Descendants("anim"));
        Assert.Equal("emoji", (string?)animation.Attribute("cat"));
        Assert.Equal("clock, !hot-frame", (string?)animation.Attribute("filter"));
        Assert.Null(animation.Attribute("nonBlocking"));
        Assert.Contains("1:45 PM", animation.Value);
        Assert.False(clock.TryGetProperty("display", out _));

        var other = children[otherIndex].GetProperty("config");
        if (!hasWeather)
        {
            Assert.Equal("Compoundrobottellriddle_AN_01",
                other.GetProperty("play").GetProperty("meta").GetProperty("prompt_id").GetString());
            return;
        }

        var weatherEsml = other.GetProperty("play").GetProperty("esml").GetString();
        Assert.Contains("weather", weatherEsml);
        Assert.Contains("light rain", weatherEsml, StringComparison.OrdinalIgnoreCase);
        var view = other.GetProperty("display").GetProperty("view").GetProperty("context");
        Assert.True(view.GetProperty("pause").GetBoolean());
        Assert.Equal("weatherTempView", view.GetProperty("data").GetProperty("viewConfig").GetProperty("id").GetString());
        if (thirdAnimation is not null)
        {
            var quip = children[2].GetProperty("config");
            Assert.False(quip.TryGetProperty("display", out _));
            Assert.Contains(thirdAnimation, quip.GetProperty("play").GetProperty("esml").GetString());
        }
    }

    [Theory]
    [InlineData("tell me the weather today and what is the weather tomorrow and tell me your cloud version", 0, 1)]
    [InlineData("tell me the weather today, then tell me the weather tomorrow, then tell me your cloud version", 0, 1)]
    [InlineData("what will the weather be tomorrow and then tell me today's weather and tell me your cloud version", 1, 0)]
    public async Task ClientAsr_CompoundForecasts_ShowEachDaysCardBeforeSpeakingCloudVersion(
        string transcript, int todayIndex, int tomorrowIndex)
    {
        var service = CreateService(new InMemoryCloudStateStore(), new StubWeatherReportProvider(
            new WeatherReportSnapshot("Boston, US", "light rain", 61, 65, 54, "rain", false),
            new WeatherReportSnapshot("Boston, US", "snow", 29, 33, 25, "snow", false)));
        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com", Path = "/listen", Kind = "neo-hub-listen",
            Token = "hub-compound-forecast-visuals", Text = JsonSerializer.Serialize(new
            {
                type = "CLIENT_ASR", transID = "compound-forecasts", data = new { text = transcript }
            })
        });

        var skill = Assert.Single(replies, reply => ReadReplyType(reply) == "SKILL_ACTION");
        using var payload = JsonDocument.Parse(skill.Text!);
        var sequence = payload.RootElement.GetProperty("data").GetProperty("action")
            .GetProperty("config").GetProperty("jcp");
        Assert.Equal("SEQUENCE", sequence.GetProperty("type").GetString());
        var sections = sequence.GetProperty("children");
        Assert.Equal(3, sections.GetArrayLength());
        AssertCard(sections[todayIndex], "weatherTempView", "65°", "light rain");
        AssertCard(sections[tomorrowIndex], "weatherTempViewTomorrow", "33°", "snow");
        var version = sections[2].GetProperty("config");
        Assert.False(version.TryGetProperty("display", out _));
        Assert.Contains("My cloud version is", version.GetProperty("play").GetProperty("esml").GetString());

        static void AssertCard(JsonElement section, string expectedId, string expectedHigh, string condition)
        {
            var config = section.GetProperty("config");
            var view = config.GetProperty("display").GetProperty("view").GetProperty("context").GetProperty("data");
            Assert.Equal(expectedId, view.GetProperty("viewConfig").GetProperty("id").GetString());
            var high = Assert.Single(view.GetProperty("componentConfigs").EnumerateArray(),
                component => component.GetProperty("id").GetString() == "hiNumLabel");
            Assert.Equal(expectedHigh, high.GetProperty("text").GetString());
            Assert.Contains(condition, config.GetProperty("play").GetProperty("esml").GetString(),
                StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("play the guitar", "RA_JBO_PlayGuitar", "dance", "?(flamenco-guitar,rockabilly)")]
    [InlineData("show me a turtle", "RA_JBO_ShowTurtle", "emoji", "turtle, !hf")]
    [InlineData("blink", "RA_JBO_Blink", "blinks", null)]
    [InlineData("can you blink", "RA_JBO_Blink", "blinks", null)]
    [InlineData("bow", "RA_JBO_Bow", null, "bow")]
    [InlineData("can you take a bow", "RA_JBO_Bow", null, "bow")]
    [InlineData("fly a kite", "RA_JBO_ShowKite", "jiboji", "kite")]
    [InlineData("show me a fish", "RA_JBO_ShowFish", "jiboji", "fish")]
    [InlineData("show me a bus", "RA_JBO_ShowBus", "jiboji", "bus")]
    [InlineData("show me a car", "RA_JBO_ShowCar", "jiboji", "car")]
    [InlineData("show me a flower blooming", "RA_JBO_ShowFlowering", "jiboji", "flowering")]
    [InlineData("show me ping-pong", "RA_JBO_PlayPingPong", "ib", "paddleball")]
    public async Task ClientAsr_PegasusQuip_AnimationOnlyMimReachesPlayback(
        string text, string mimId, string? category, string? filter)
    {
        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-animation-only-token",
            Text = JsonSerializer.Serialize(new
            {
                type = "CLIENT_ASR",
                transID = "animation-only-turn",
                data = new { text, rules = new[] { "launch" } }
            })
        });

        var skill = Assert.Single(replies, reply => ReadReplyType(reply) == "SKILL_ACTION");
        using var payload = JsonDocument.Parse(skill.Text!);
        var play = payload.RootElement.GetProperty("data").GetProperty("action")
            .GetProperty("config").GetProperty("jcp").GetProperty("config").GetProperty("play");
        Assert.Equal(mimId, play.GetProperty("meta").GetProperty("mim_id").GetString());
        var esml = System.Xml.Linq.XElement.Parse(play.GetProperty("esml").GetString()!);
        var animation = Assert.Single(esml.Descendants("anim"));
        Assert.Equal(category, (string?)animation.Attribute("cat"));
        Assert.Equal(filter, (string?)animation.Attribute("filter"));
        Assert.Empty(esml.Value.Trim().Trim('.'));
    }

    [Fact]
    public async Task ClientAsr_LeadingFillerBeforeGreeting_IsStrippedAndRoutesToGreeting()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-filler-greeting-token",
            Text = """{"type":"LISTEN","transID":"trans-filler-greeting","data":{"rules":["wake-word"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-filler-greeting-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-filler-greeting","data":{"text":"um hello"}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("hello",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("hello",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());

        var session = _store.FindSessionByToken("hub-filler-greeting-token");
        Assert.NotNull(session);
        Assert.Equal("hello", session.LastTranscript);
        Assert.Equal("hello", session.LastIntent);
    }

    [Fact]
    public async Task ClientAsr_FillerOnlyTranscript_IsIgnoredAsNoise()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-filler-only-token",
            Text = """{"type":"LISTEN","transID":"trans-filler-only","data":{"rules":["wake-word"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-filler-only-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-filler-only","data":{"text":"hmm"}}"""
        });

        Assert.Empty(replies);

        var session = _store.FindSessionByToken("hub-filler-only-token");
        Assert.NotNull(session);
        Assert.Null(session.LastIntent);
        Assert.Null(session.LastTranscript);
    }

    [Fact]
    public async Task ClientAsr_FillerPlusGenericCommand_IsIgnoredAsLowSignalNoise()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-low-signal-command-token",
            Text = """{"type":"LISTEN","transID":"trans-low-signal-command","data":{"rules":["wake-word"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-low-signal-command-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-low-signal-command","data":{"text":"so command"}}"""
        });

        Assert.Empty(replies);

        var session = _store.FindSessionByToken("hub-low-signal-command-token");
        Assert.NotNull(session);
        Assert.Null(session.LastIntent);
        Assert.Null(session.LastTranscript);
    }

    [Fact]
    public async Task Listen_BareTwerk_IsPreservedAndRoutesToDanceIntent()
    {
        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-twerk-token",
            Text =
                """{"type":"LISTEN","transID":"trans-twerk","data":{"text":"twerk","rules":["launch","globals/global_commands_launch"]}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("twerk",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("twerk",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());

        var session = _store.FindSessionByToken("hub-twerk-token");
        Assert.NotNull(session);
        Assert.Equal("twerk", session.LastIntent);
        Assert.Equal("twerk", session.LastTranscript);
    }

    [Fact]
    public async Task ClientAsr_CanYouTwerk_IsPreservedAndRoutesToDanceIntent()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-can-twerk-token",
            Text =
                """{"type":"LISTEN","transID":"trans-can-twerk","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-can-twerk-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-can-twerk","data":{"text":"can you twerk"}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("twerk",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("can you twerk",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());

        var session = _store.FindSessionByToken("hub-can-twerk-token");
        Assert.NotNull(session);
        Assert.Equal("twerk", session.LastIntent);
        Assert.Equal("can you twerk", session.LastTranscript);
    }

    [Theory]
    [InlineData("can you twerk", "&(music, twerk), !(short)", false)]
    [InlineData("can you dance", "&(music),!(beat-box,house,short)", false)]
    [InlineData("do you love dancing", "&(music),!(beat-box,house)", false)]
    [InlineData("tell me a riddle and can you twerk", "&(music, twerk), !(short)", true)]
    public async Task Listen_DanceAnimationFilter_UsesStockEsmlOperator(
        string transcript, string filter, bool compound)
    {
        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-dance-filter",
            Text = JsonSerializer.Serialize(new
            {
                type = "LISTEN", transID = "dance-filter",
                data = new { text = transcript, rules = new[] { "launch", "globals/global_commands_launch" } }
            })
        });

        var skill = Assert.Single(replies, reply => ReadReplyType(reply) == "SKILL_ACTION");
        using var payload = JsonDocument.Parse(skill.Text!);
        var action = payload.RootElement.GetProperty("data").GetProperty("action")
            .GetProperty("config").GetProperty("jcp");
        var clip = compound ? action.GetProperty("children")[1] : action;
        var esml = clip.GetProperty("config").GetProperty("play").GetProperty("esml").GetString();

        Assert.Contains(filter, esml, StringComparison.Ordinal);
        Assert.DoesNotContain("&amp;(", esml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Listen_FreezingQuestionWithTrailingHum_UsesTroubleshootingReply()
    {
        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-freezing-hum",
            Text = """{"type":"LISTEN","transID":"freezing-hum","data":{"text":"what do i do if you freeze up mmm","rules":["launch","globals/global_commands_launch"]}}"""
        });

        var listen = Assert.Single(replies, reply => ReadReplyType(reply) == "LISTEN");
        using var listener = JsonDocument.Parse(listen.Text!);
        Assert.Equal("robot_troubleshoots_freezing",
            listener.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        var skill = Assert.Single(replies, reply => ReadReplyType(reply) == "SKILL_ACTION");
        using var payload = JsonDocument.Parse(skill.Text!);
        var play = payload.RootElement.GetProperty("data").GetProperty("action").GetProperty("config")
            .GetProperty("jcp").GetProperty("config").GetProperty("play");
        Assert.Equal("SUP_GEN_IssueWithFreezing", play.GetProperty("meta").GetProperty("mim_id").GetString());
    }

    [Fact]
    public async Task BufferedAudio_WithSyntheticTranscriptHint_FinalizesThroughSttSeam()
    {
        var listenReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-audio-token",
            Text = """{"type":"LISTEN","transID":"trans-audio","data":{"rules":["wake-word"]}}"""
        });

        Assert.Empty(listenReplies);

        var contextReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-audio-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-audio","data":{"topic":"conversation","audioTranscriptHint":"tell me a joke"}}"""
        });

        Assert.Empty(contextReplies);

        var audioReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-audio-token",
            Binary = [1, 2, 3, 4, 5, 6]
        });

        Assert.Empty(audioReplies);

        var finalizeReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-audio-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-audio","data":{}}"""
        });

        Assert.Equal(3, finalizeReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(finalizeReplies[0]));
        Assert.Equal("EOS", ReadReplyType(finalizeReplies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(finalizeReplies[2]));
        Assert.Equal(75, finalizeReplies[2].DelayMs);

        using var listenPayload = JsonDocument.Parse(finalizeReplies[0].Text!);
        Assert.Equal("tell me a joke",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("joke",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());

        var session = _store.FindSessionByToken("hub-audio-token");
        Assert.NotNull(session);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
        Assert.Equal(0, session.TurnState.BufferedAudioChunkCount);
        Assert.Null(session.TurnState.AudioTranscriptHint);
        Assert.False(session.Metadata.ContainsKey("audioTranscriptHint"));
    }

    [Fact]
    public async Task BufferedAudio_HotphraseLaunch_EarlyFinalizesBeforeHardTimeout()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("Hey Jibo, what's your cloud version?")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-early-probe-cloud-version-token",
            Text =
                """{"type":"LISTEN","transID":"trans-early-probe-cloud-version","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-early-probe-cloud-version-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-early-probe-cloud-version","data":{"topic":"conversation"}}"""
        });

        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"),
                     BuildOggFrame(0x00, "OpusTags"),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00)
                 })
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-early-probe-cloud-version-token",
                Binary = frame
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-early-probe-cloud-version-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(2500);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-early-probe-cloud-version-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("cloud_version",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("what's your cloud version",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());

        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal("cloud_version", session.LastIntent);
        Assert.Equal("what's your cloud version", session.LastTranscript);
    }

    [Fact]
    public async Task BufferedAudio_HotphraseLaunch_TranscriptHintFinalizesWithoutSilenceGap()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("Hey Jibo, what's your cloud version?")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-early-probe-cloud-version-hint-token",
            Text =
                """{"type":"LISTEN","transID":"trans-early-probe-cloud-version-hint","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"),
                     BuildOggFrame(0x00, "OpusTags"),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00)
                 })
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-early-probe-cloud-version-hint-token",
                Binary = frame
            });

            Assert.Empty(interimReplies);
        }

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-early-probe-cloud-version-hint-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-early-probe-cloud-version-hint","data":{"audioTranscriptHint":"what's your cloud version"}}"""
        });

        Assert.Empty(replies);

        var session = stateStore.FindSessionByToken("hub-early-probe-cloud-version-hint-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(4);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(100);

        replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-early-probe-cloud-version-hint-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("cloud_version",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("what's your cloud version",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());

        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal("cloud_version", session.LastIntent);
        Assert.Equal("what's your cloud version", session.LastTranscript);
    }

    [Fact]
    public async Task BufferedAudio_HotphraseLaunch_ThreePageProbeFinalizesEarlyWithoutTranscriptHint()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("Hey Jibo, what's your cloud version?")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-early-probe-cloud-version-three-page-token",
            Text =
                """{"type":"LISTEN","transID":"trans-early-probe-cloud-version-three-page","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"),
                     BuildOggFrame(0x00, "OpusTags"),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00)
                 })
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-early-probe-cloud-version-three-page-token",
                Binary = frame
            });

            Assert.Empty(interimReplies);
        }

        var contextReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-early-probe-cloud-version-three-page-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-early-probe-cloud-version-three-page","data":{"audioTranscriptHint":"what's your cloud version"}}"""
        });

        Assert.Empty(contextReplies);

        var session = stateStore.FindSessionByToken("hub-early-probe-cloud-version-three-page-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(4);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(100);

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-early-probe-cloud-version-three-page-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("cloud_version",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("what's your cloud version",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());

        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal("cloud_version", session.LastIntent);
        Assert.Equal("what's your cloud version", session.LastTranscript);
    }

    [Fact]
    public async Task BufferedAudio_SharedYesNoPrompt_EarlyFinalizesBeforeHardTimeout()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("yes")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-early-probe-yesno-token",
            Text =
                """{"type":"LISTEN","transID":"trans-early-probe-yesno","data":{"rules":["shared/yes_no","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"],"asr":{"hints":["$YESNO"]}}}"""
        });

        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"),
                     BuildOggFrame(0x00, "OpusTags"),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00)
                 })
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-early-probe-yesno-token",
                Binary = frame
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-early-probe-yesno-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(4);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-early-probe-yesno-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("yes",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("yes",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("shared/yes_no",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules")[0].GetString());

        Assert.False(session.TurnState.AwaitingTurnCompletion);
    }

    [Theory]
    [InlineData("surprises-date/offer_date_fact", "Yes.", "yes")]
    [InlineData("word-of-the-day/surprise", "What's that?", "whatsThat")]
    [InlineData("word-of-the-day/surprise", "Yeah.", "yes")]
    [InlineData("word-of-the-day/surprise", "Stop.", "no", false)]
    public async Task BufferedAudio_SurpriseOfferPrompt_ReturnsLocalReplyWithoutSkillAction(
        string rule, string speech, string expectedIntent, bool includeGlobalLaunchRule = true)
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy(speech)
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-surprises-date-yesno-token",
            Text = JsonSerializer.Serialize(new
            {
                type = "LISTEN", transID = "trans-surprises-date-yesno",
                data = new
                {
                    hotphrase = false,
                    rules = includeGlobalLaunchRule
                        ? new[] { rule, "globals/gui_nav", "globals/mim_repeat", "globals/global_commands_launch" }
                        : new[] { rule, "globals/gui_nav", "globals/mim_repeat" },
                    asr = new { hints = new[] { "$YESNO" }, earlyEOS = new[] { "$YESNO" }, encoding = "OGG_OPUS", sampleRate = 16000 }
                }
            })
        });

        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"),
                     BuildOggFrame(0x00, "OpusTags"),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00)
                 })
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-surprises-date-yesno-token",
                Binary = frame
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-surprises-date-yesno-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(4);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-surprises-date-yesno-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal(expectedIntent,
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal(rule,
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules")[0].GetString());
        if (rule == "word-of-the-day/surprise")
            Assert.True(listenPayload.RootElement.GetProperty("final").GetBoolean());
        Assert.False(session.TurnState.AwaitingTurnCompletion);
    }

    [Fact]
    public async Task BufferedAudio_WithoutTranscriptHint_RemainsPending()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-pending-token",
            Text = """{"type":"LISTEN","transID":"trans-pending","data":{"rules":["wake-word"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-pending-token",
            Binary = [1, 2, 3, 4]
        });

        var finalizeReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-pending-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-pending","data":{}}"""
        });

        Assert.Empty(finalizeReplies);

        var session = _store.FindSessionByToken("hub-pending-token");
        Assert.NotNull(session);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(1, session.TurnState.FinalizeAttemptCount);
    }

    [Fact]
    public async Task PrematureSocketClose_DefersAutoFinalizeUntilGraceExpires()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-premature-close-token",
            Text = """{"type":"LISTEN","transID":"trans-premature-close","data":{"rules":["wake-word"]}}"""
        });

        for (var index = 0; index < 4; index += 1)
        {
            var interimReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-premature-close-token",
                Binary = new byte[3000]
            });

            Assert.Empty(interimReplies);
        }

        var session = _store.FindSessionByToken("hub-premature-close-token");
        Assert.NotNull(session);

        _service.MarkPrematureSocketLoopEnded(session);

        var deferredReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-premature-close-token",
            Binary = new byte[3000]
        });

        Assert.Empty(deferredReplies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.True(session.TurnState.BufferedAudioChunkCount >= 4);
        Assert.True(session.TurnState.BufferedAudioBytes >= 12000);

        session.TurnState.AwaitingTurnCompletion = false;
        session.TurnState.SawListen = true;
        session.TurnState.SawContext = false;
        session.TurnState.BufferedAudioBytes = 0;
        session.TurnState.BufferedAudioChunkCount = 0;
        session.FollowUpExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(1);

        var ignoredFollowUpReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-premature-close-token",
            Binary = new byte[3000]
        });

        Assert.Empty(ignoredFollowUpReplies);
        Assert.True(session.FollowUpOpen);

        session.TurnState.AutoFinalizeBlockedUntilUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(1);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);
        session.TurnState.AwaitingTurnCompletion = true;
        session.TurnState.SawListen = true;
        session.TurnState.SawContext = false;
        session.TurnState.BufferedAudioChunkCount = 4;
        session.TurnState.BufferedAudioBytes = 12000;

        var finalReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-premature-close-token",
            Binary = new byte[3000]
        });

        Assert.Equal(3, finalReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(finalReplies[0]));
        Assert.Equal("EOS", ReadReplyType(finalReplies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(finalReplies[2]));
        Assert.Equal("heyJibo",
            JsonDocument.Parse(finalReplies[0].Text!).RootElement.GetProperty("data").GetProperty("nlu")
                .GetProperty("intent").GetString());
    }

    [Fact]
    public async Task PrematureSocketClose_ForPreviousTransId_DoesNotPoisonCurrentListen()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-overlap-close-token",
            Text =
                """{"type":"LISTEN","transID":"trans-overlap-old","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-overlap-close-token",
            Binary = BuildOggFrame(0x02, "OpusHead")
        });

        var session = _store.FindSessionByToken("hub-overlap-close-token");
        Assert.NotNull(session);

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-overlap-close-token",
            Text =
                """{"type":"LISTEN","transID":"trans-overlap-new","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        var marked = _service.MarkPrematureSocketLoopEnded(session, "trans-overlap-old");

        Assert.False(marked);
        Assert.Null(session.TurnState.AutoFinalizeBlockedUntilUtc);
        Assert.Null(session.TurnState.IgnoreAdditionalAudioUntilUtc);
        Assert.Equal("trans-overlap-new", session.TurnState.TransId);

        var audioReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-overlap-close-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Empty(audioReplies);
        Assert.True(session.TurnState.BufferedAudioBytes > 0);
        Assert.False(session.TurnState.AutoFinalizeBlockedUntilUtc > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task BufferedAudio_WithChatTranscriptHint_FinalizesAsChat()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-audio-chat-token",
            Text = """{"type":"LISTEN","transID":"trans-audio-chat","data":{"rules":["wake-word"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-audio-chat-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-audio-chat","data":{"audioTranscriptHint":"hello from buffered audio"}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-audio-chat-token",
            Binary = [1, 2, 3, 4, 5]
        });

        var finalizeReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-audio-chat-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-audio-chat","data":{}}"""
        });

        Assert.Equal(3, finalizeReplies.Count);
        using var listenPayload = JsonDocument.Parse(finalizeReplies[0].Text!);
        Assert.Equal("hello from buffered audio",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("hello",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());

        using var skillPayload = JsonDocument.Parse(finalizeReplies[2].Text!);
        Assert.Equal("chitchat-skill",
            skillPayload.RootElement.GetProperty("data").GetProperty("skill").GetProperty("id").GetString());
    }

    [Fact]
    public async Task BufferedHotphraseAudio_WithSttFailure_DoesNotSyntheticGreeting()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-greeting-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-greeting","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-greeting-token",
            Text = """{"type":"CONTEXT","transID":"trans-hotphrase-greeting","data":{"topic":"conversation"}}"""
        });

        for (var index = 0; index < 4; index += 1)
        {
            var interimReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-greeting-token",
                Binary = new byte[3000]
            });

            Assert.Empty(interimReplies);
        }

        var session = _store.FindSessionByToken("hub-hotphrase-greeting-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);
        session.TurnState.LastSttError = "ffmpeg decode failed";

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-greeting-token",
            Binary = new byte[3000]
        });

        Assert.Empty(replies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
    }

    [Fact]
    public async Task BufferedHotphraseAudio_FirstMissingTranscriptStaysPending()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-pending-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-pending","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-pending-token",
            Text = """{"type":"CONTEXT","transID":"trans-hotphrase-pending","data":{"topic":"conversation"}}"""
        });

        for (var index = 0; index < 4; index += 1)
        {
            var interimReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-pending-token",
                Binary = new byte[3000]
            });

            Assert.Empty(interimReplies);
        }

        var session = _store.FindSessionByToken("hub-hotphrase-pending-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-pending-token",
            Binary = new byte[3000]
        });

        Assert.Empty(replies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(0, session.TurnState.HotphraseEmptyTurnCount);
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_NimbusContext_EarlyProbeLaunchesClockBeforeHardTimeout()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("Hey Jibo, what time is it?")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-early-probe-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-ogg-early-probe","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-early-probe-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-hotphrase-ogg-early-probe","data":{"skill":{"id":"@be/nimbus"}}}"""
        });

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-early-probe-token",
            Binary = BuildOggFrame(0x02, "OpusHead")
        });
        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-early-probe-token",
            Binary = BuildOggFrame(0x00, "OpusTags")
        });

        for (var index = 0; index < 8; index += 1)
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-ogg-early-probe-token",
                Binary = BuildOggFrame(0x00)
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-ogg-early-probe-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(5000);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-early-probe-token",
            Binary = BuildOggFrame(0x04)
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("what time is it",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("askForTime",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("skill").GetString());
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());
        Assert.True(listenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("onRobot")
            .GetBoolean());
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_ConcurrentIdleAndFrameFinalization_TranscribesOnce()
    {
        var stateStore = new InMemoryCloudStateStore();
        var stt = new BlockingBufferedAudioSttStrategy("Hey Jibo, what time is it?");
        var service = CreateService(stateStore, sttStrategies: [stt]);
        var envelope = new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-concurrent-finalize-token",
            Text =
                """{"type":"LISTEN","transID":"trans-concurrent-finalize","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        };
        WebSocketMessageEnvelope AudioEnvelope(byte[] binary) => new()
        {
            HostName = envelope.HostName,
            Path = envelope.Path,
            Kind = envelope.Kind,
            Token = envelope.Token,
            Binary = binary
        };

        await service.HandleMessageAsync(envelope);
        await service.HandleMessageAsync(AudioEnvelope(BuildOggFrame(0x02, "OpusHead")));
        await service.HandleMessageAsync(AudioEnvelope(BuildOggFrame(0x00, "OpusTags")));
        for (var index = 0; index < 8; index += 1)
            await service.HandleMessageAsync(AudioEnvelope(BuildOggFrame(0x00)));

        var session = stateStore.FindSessionByToken(envelope.Token!);
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(5);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

        var idleFinalization = service.HandleIdleAsync(session, envelope);
        await stt.Started.WaitAsync(TimeSpan.FromSeconds(5));

        var frameReplies = await service.HandleMessageAsync(AudioEnvelope(BuildOggFrame(0x04)));
        Assert.Empty(frameReplies);

        stt.Release();
        var idleReplies = await idleFinalization;

        Assert.Equal(1, stt.TranscriptionCount);
        using var listenPayload = JsonDocument.Parse(idleReplies[0].Text!);
        Assert.Equal("askForTime",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_BlankEarlyProbeStaysOpenBeforeHardTimeout()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-blank-early-probe-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-ogg-blank-early-probe","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-blank-early-probe-token",
            Binary = BuildOggFrame(0x02, "OpusHead")
        });
        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-blank-early-probe-token",
            Binary = BuildOggFrame(0x00, "OpusTags")
        });

        for (var index = 0; index < 8; index += 1)
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-ogg-blank-early-probe-token",
                Binary = BuildOggFrame(0x00)
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-ogg-blank-early-probe-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(5000);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-blank-early-probe-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Empty(replies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(1, session.TurnState.FinalizeAttemptCount);
        Assert.Null(session.LastIntent);
        Assert.Null(session.LastTranscript);
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_BlankEarlyProbeRetriesNextAudioBeforeHardTimeout()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("", "Hey Jibo, what's your cloud version?")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-blank-early-probe-retry-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-ogg-blank-early-probe-retry","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-blank-early-probe-retry-token",
            Binary = BuildOggFrame(0x02, "OpusHead")
        });
        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-blank-early-probe-retry-token",
            Binary = BuildOggFrame(0x00, "OpusTags")
        });

        for (var index = 0; index < 8; index += 1)
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-ogg-blank-early-probe-retry-token",
                Binary = BuildOggFrame(0x00)
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-ogg-blank-early-probe-retry-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(5000);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

        var blankProbeReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-blank-early-probe-retry-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Empty(blankProbeReplies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(1, session.TurnState.FinalizeAttemptCount);
        Assert.Null(session.LastIntent);
        Assert.Null(session.LastTranscript);

        var commandReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-blank-early-probe-retry-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Equal(3, commandReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(commandReplies[0]));
        Assert.Equal("EOS", ReadReplyType(commandReplies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(commandReplies[2]));

        using var listenPayload = JsonDocument.Parse(commandReplies[0].Text!);
        Assert.Equal("what's your cloud version",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("cloud_version",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("cloud_version", session.LastIntent);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_HotphraseOnlyEarlyProbeRetriesNextAudioBeforeHardTimeout()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("Hey, Gebo.", "Hey Jibo, what's your cloud version?")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-early-probe-retry-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-ogg-early-probe-retry","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-early-probe-retry-token",
            Binary = BuildOggFrame(0x02, "OpusHead")
        });
        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-early-probe-retry-token",
            Binary = BuildOggFrame(0x00, "OpusTags")
        });

        for (var index = 0; index < 6; index += 1)
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-ogg-early-probe-retry-token",
                Binary = BuildOggFrame(0x00)
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-ogg-early-probe-retry-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(4000);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

        var hotphraseOnlyReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-early-probe-retry-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Empty(hotphraseOnlyReplies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(1, session.TurnState.FinalizeAttemptCount);
        Assert.Null(session.LastIntent);
        Assert.Null(session.LastTranscript);

        var commandReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-early-probe-retry-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Equal(3, commandReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(commandReplies[0]));
        Assert.Equal("EOS", ReadReplyType(commandReplies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(commandReplies[2]));

        using var listenPayload = JsonDocument.Parse(commandReplies[0].Text!);
        Assert.Equal("what's your cloud version",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("cloud_version",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("cloud_version", session.LastIntent);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_HotphraseOnlyHonorsListenMaxSpeechTimeout()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("Hey Jubo")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-max-speech-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-ogg-max-speech","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"],"asr":{"encoding":"OGG_OPUS","sosTimeout":7000,"maxSpeechTimeout":20000}}}"""
        });

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-max-speech-token",
            Text = """{"type":"CONTEXT","transID":"trans-hotphrase-ogg-max-speech","data":{"topic":"conversation"}}"""
        });

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-max-speech-token",
            Binary = BuildOggFrame(0x02, "OpusHead")
        });
        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-max-speech-token",
            Binary = BuildOggFrame(0x00, "OpusTags")
        });

        for (var index = 0; index < 8; index += 1)
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-ogg-max-speech-token",
                Binary = BuildOggFrame(0x00)
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-ogg-max-speech-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(7500);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-max-speech-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Empty(replies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(1, session.TurnState.FinalizeAttemptCount);
        Assert.Null(session.LastIntent);
        Assert.Null(session.LastTranscript);
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_HotphraseOnlyCanRecoverAfterAttemptLimitBeforeMaxSpeechTimeout()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy(
                "Hey Jubo",
                "Hey Jubo",
                "Hey Jubo",
                "Hey Jubo",
                "Hey Jibo, what's your cloud version?")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-max-speech-recover-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-ogg-max-speech-recover","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"],"asr":{"encoding":"OGG_OPUS","sosTimeout":7000,"maxSpeechTimeout":20000}}}"""
        });

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-max-speech-recover-token",
            Text =
                """{"type":"CONTEXT","transID":"trans-hotphrase-ogg-max-speech-recover","data":{"topic":"conversation"}}"""
        });

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-max-speech-recover-token",
            Binary = BuildOggFrame(0x02, "OpusHead")
        });
        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-max-speech-recover-token",
            Binary = BuildOggFrame(0x00, "OpusTags")
        });

        for (var index = 0; index < 8; index += 1)
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-ogg-max-speech-recover-token",
                Binary = BuildOggFrame(0x00)
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-ogg-max-speech-recover-token");
        Assert.NotNull(session);

        for (var attempt = 1; attempt <= 4; attempt += 1)
        {
            session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(7500);
            session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

            var hotphraseOnlyReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-ogg-max-speech-recover-token",
                Binary = BuildOggFrame(0x00)
            });

            Assert.Empty(hotphraseOnlyReplies);
            Assert.True(session.TurnState.AwaitingTurnCompletion);
            Assert.Equal(attempt, session.TurnState.FinalizeAttemptCount);
        }

        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(8000);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

        var commandReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-max-speech-recover-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Equal(3, commandReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(commandReplies[0]));
        Assert.Equal("EOS", ReadReplyType(commandReplies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(commandReplies[2]));

        using var listenPayload = JsonDocument.Parse(commandReplies[0].Text!);
        Assert.Equal("what's your cloud version",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("cloud_version",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("cloud_version", session.LastIntent);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_TerminalWakePhraseBleedRetriesNextAudioBeforeHardTimeout()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy(
                "the snail said when he was riding on the turtle's back whee hey jibo",
                "Hey Jibo, what's your cloud version?")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-terminal-wake-retry-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-ogg-terminal-wake-retry","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-terminal-wake-retry-token",
            Binary = BuildOggFrame(0x02, "OpusHead")
        });
        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-terminal-wake-retry-token",
            Binary = BuildOggFrame(0x00, "OpusTags")
        });

        for (var index = 0; index < 8; index += 1)
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-ogg-terminal-wake-retry-token",
                Binary = BuildOggFrame(0x00)
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-ogg-terminal-wake-retry-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(5000);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

        var terminalWakeReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-terminal-wake-retry-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Empty(terminalWakeReplies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(1, session.TurnState.FinalizeAttemptCount);
        Assert.Null(session.LastIntent);
        Assert.Null(session.LastTranscript);

        var commandReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-terminal-wake-retry-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Equal(3, commandReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(commandReplies[0]));
        Assert.Equal("EOS", ReadReplyType(commandReplies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(commandReplies[2]));

        using var listenPayload = JsonDocument.Parse(commandReplies[0].Text!);
        Assert.Equal("what's your cloud version",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("cloud_version",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("cloud_version", session.LastIntent);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
    }

    [Theory]
    [InlineData("cloud version 1 dot 0 dot 20")]
    [InlineData("my cloud version is 1 dot 0 dot 20")]
    [InlineData("my cloud version is one dot zero dot twenty")]
    public async Task BufferedHotphraseOggAudio_RobotVersionSelfAudioEarlyProbeStaysOpenBeforeHardTimeout(string transcript)
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy(transcript)
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-version-self-audio-early-probe-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-ogg-version-self-audio-early-probe","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-version-self-audio-early-probe-token",
            Binary = BuildOggFrame(0x02, "OpusHead")
        });
        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-version-self-audio-early-probe-token",
            Binary = BuildOggFrame(0x00, "OpusTags")
        });

        for (var index = 0; index < 8; index += 1)
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-ogg-version-self-audio-early-probe-token",
                Binary = BuildOggFrame(0x00)
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-ogg-version-self-audio-early-probe-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(5000);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-version-self-audio-early-probe-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Empty(replies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(1, session.TurnState.FinalizeAttemptCount);
        Assert.Null(session.LastIntent);
        Assert.Null(session.LastTranscript);
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_IncompleteClockEarlyProbeStaysOpenBeforeHardTimeout()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("first 1.0.20 Hey Geebo, what time is")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-incomplete-clock-early-probe-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-ogg-incomplete-clock-early-probe","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-incomplete-clock-early-probe-token",
            Binary = BuildOggFrame(0x02, "OpusHead")
        });
        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-incomplete-clock-early-probe-token",
            Binary = BuildOggFrame(0x00, "OpusTags")
        });

        for (var index = 0; index < 8; index += 1)
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-ogg-incomplete-clock-early-probe-token",
                Binary = BuildOggFrame(0x00)
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-ogg-incomplete-clock-early-probe-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(5000);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-incomplete-clock-early-probe-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Empty(replies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(1, session.TurnState.FinalizeAttemptCount);
        Assert.Null(session.LastIntent);
        Assert.Null(session.LastTranscript);
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_IncompleteCloudVersionQuestionEarlyProbeRetriesNextAudio()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("Jubo, what's your", "Jubo, what's your cloud version?")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-incomplete-cloud-version-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-ogg-incomplete-cloud-version","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-incomplete-cloud-version-token",
            Binary = BuildOggFrame(0x02, "OpusHead")
        });
        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-incomplete-cloud-version-token",
            Binary = BuildOggFrame(0x00, "OpusTags")
        });

        for (var index = 0; index < 8; index += 1)
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-ogg-incomplete-cloud-version-token",
                Binary = BuildOggFrame(0x00)
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-ogg-incomplete-cloud-version-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(5000);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1300);

        var partialReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-incomplete-cloud-version-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Empty(partialReplies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(1, session.TurnState.FinalizeAttemptCount);
        Assert.Null(session.LastIntent);
        Assert.Null(session.LastTranscript);

        var commandReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-ogg-incomplete-cloud-version-token",
            Binary = BuildOggFrame(0x00)
        });

        Assert.Equal(3, commandReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(commandReplies[0]));
        Assert.Equal("EOS", ReadReplyType(commandReplies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(commandReplies[2]));

        using var listenPayload = JsonDocument.Parse(commandReplies[0].Text!);
        Assert.Equal("what's your cloud version",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("cloud_version",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("cloud_version", session.LastIntent);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
    }

    [Fact]
    public async Task BufferedHotphraseAudio_HotphraseOnlySttDefersUntilCommandAudioArrives()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("", "Hey, Gebo.", "what is your cloud version")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-only-audio-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-only-audio","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-only-audio-token",
            Text = """{"type":"CONTEXT","transID":"trans-hotphrase-only-audio","data":{"topic":"conversation"}}"""
        });

        for (var index = 0; index < 4; index += 1)
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-only-audio-token",
                Binary = new byte[3000]
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-only-audio-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(3);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var blankReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-only-audio-token",
            Binary = new byte[3000]
        });

        Assert.Empty(blankReplies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Null(session.LastIntent);
        Assert.Equal(1, session.TurnState.FinalizeAttemptCount);

        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var hotphraseReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-only-audio-token",
            Binary = new byte[3000]
        });

        Assert.Empty(hotphraseReplies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Null(session.LastIntent);
        Assert.Equal(2, session.TurnState.FinalizeAttemptCount);

        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var commandReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-only-audio-token",
            Binary = new byte[3000]
        });

        Assert.Equal(3, commandReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(commandReplies[0]));
        Assert.Equal("EOS", ReadReplyType(commandReplies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(commandReplies[2]));

        using var listenPayload = JsonDocument.Parse(commandReplies[0].Text!);
        Assert.Equal("cloud_version",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("cloud_version", session.LastIntent);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
    }

    [Fact]
    public async Task BufferedHotphraseAudio_StripsLeadingWakePhraseVariantFromCommandTranscript()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("Jupo. What's your cloud version?")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-strip-command-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-strip-command","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        for (var index = 0; index < 4; index += 1)
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-strip-command-token",
                Binary = new byte[3000]
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-strip-command-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-strip-command-token",
            Binary = new byte[3000]
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("what's your cloud version",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("cloud_version",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("what's your cloud version", session.LastTranscript);
    }

    [Theory]
    [InlineData("that was a great movie tell me a haiku and turn off the lights")]
    [InlineData("that was a great movie tell me a haiku and chess")]
    [InlineData("that was a different movie tell me a haiku")]
    [InlineData("that was a great movie tell me a haiku", "that was a great movie \"tell me a haiku\"")]
    public void RecoverClippedBackgroundRequest_LeavesChangedOrUnsupportedTranscriptsUntouched(string completed, string? source = null)
    {
        const string partial = "that was a great movie tell me a hai";
        var clipped = Assert.IsType<string>(PegasusQuipRoutes.FindClippedBackgroundRequest(partial, partial));

        Assert.Null(PegasusQuipRoutes.RecoverClippedBackgroundRequest(clipped, completed, source ?? completed));
    }

    [Theory]
    [InlineData("we watched a different movie give us us a haiku")]
    [InlineData("we watched the whole thing give us us a haiku and tell me a riddle and chess")]
    [InlineData("we watched the whole thing give us a riddle")]
    public void RecoverClippedBackgroundRequest_DoesNotDropChangedWordsOrAFollowUpAfterAStutter(string completed)
    {
        const string partial = "we watched the whole thing give us us a hai";
        var clipped = Assert.IsType<string>(PegasusQuipRoutes.FindClippedBackgroundRequest(partial, partial));

        Assert.Null(PegasusQuipRoutes.RecoverClippedBackgroundRequest(clipped, completed, completed));
    }

    [Theory]
    [InlineData("we watched the whole thing read us a poem and chess")]
    [InlineData("we watched the whole thing read us a poem and turn off the lights")]
    [InlineData("we watched a different thing read us a poem")]
    public void RecoverClippedBackgroundRequest_LeavesChangedAndUnsupportedPerformancesUntouched(string completed)
    {
        const string partial = "we watched the whole thing read us a poe";
        var clipped = Assert.IsType<string>(PegasusQuipRoutes.FindClippedBackgroundRequest(partial, partial));

        Assert.Null(PegasusQuipRoutes.RecoverClippedBackgroundRequest(clipped, completed, completed));
    }

    [Theory]
    [InlineData("give us a haiku and tell me a riddle")]
    [InlineData("give us us a haiku then tell me a riddle")]
    public void RecoverClippedBackgroundRequest_PreservesEveryRecognizedClause(string commands)
    {
        const string chatter = "we watched the whole thing ";
        var partial = chatter + "give us us a hai";
        var completed = chatter + commands;
        var clipped = Assert.IsType<string>(PegasusQuipRoutes.FindClippedBackgroundRequest(partial, partial));
        var recovered = PegasusQuipRoutes.RecoverClippedBackgroundRequest(clipped, completed, completed);

        Assert.Equal(commands, recovered);
        var clauses = Assert.IsType<PegasusQuipRoutes.CompoundClause[]>(
            PegasusQuipRoutes.FindCompoundRequest(recovered!, completed));
        Assert.Equal(new[] { "robot_tell_haiku", "robot_tell_riddle" }, clauses.Select(clause => clause.Intent));
    }

    [Theory]
    [InlineData("we watched the whole thing tell me about be a maker", "tell me about be a maker")]
    [InlineData("we watched the whole thing tell me about be a maker and chess", null)]
    public void RecoverClippedBackgroundRequest_OnlyRecoversTheSupportedMakerRequest(string transcript, string? expected)
    {
        const string partial = "we watched the whole thing tell me about be a mak";
        var clipped = Assert.IsType<string>(PegasusQuipRoutes.FindClippedBackgroundRequest(partial, partial));

        Assert.Equal(expected, PegasusQuipRoutes.RecoverClippedBackgroundRequest(clipped, transcript, transcript));
    }

    [Theory]
    [InlineData("what time is it and give us a hai")]
    [InlineData("please do not give us a hai")]
    [InlineData("please never read us a hai")]
    [InlineData("we watched the whole thing \"give us a hai\"")]
    public void FindClippedBackgroundRequest_LeavesJoinedNegatedAndQuotedPluralRequestsIntact(string transcript)
    {
        Assert.Null(PegasusQuipRoutes.FindClippedBackgroundRequest(transcript, transcript));
    }

    [Theory]
    [InlineData("play ping pong and pay attention")]
    [InlineData("play ping pong and pay attention to me")]
    [InlineData("play ping pong, pay attention")]
    [InlineData("play ping pong and attention")]
    [InlineData("play ping pong, attention")]
    [InlineData("Hey Jibo, play ping pong, pay attention")]
    [InlineData("Hey Jibo, play ping pong; attention")]
    [InlineData("Hey Jibo, play ping pong — pay attention")]
    public void PingPongRecovery_LeavesExplicitAttentionRequestsIntact(string transcript)
    {
        var command = TranscriptTextNormalizer.ExtractWakePhraseCommand(transcript);
        Assert.Null(PegasusQuipRoutes.TryRecoverFromDisfluentSpeech(command, transcript));
    }

    [Theory]
    [InlineData("Hey Jibo, play ping pong pay attention")]
    [InlineData("Hey Jibo, play ping-pong attention.")]
    public void PingPongRecovery_IgnoresPunctuationOutsideTheSuffixBoundary(string transcript)
    {
        var command = TranscriptTextNormalizer.ExtractWakePhraseCommand(transcript);
        Assert.Equal("robot_play_ping_pong", PegasusQuipRoutes.TryRecoverFromDisfluentSpeech(command, transcript));
    }

    [Theory]
    [InlineData("so it's back to the future show me christmas", false, true, false, "show me Christmas stockings",
        "robot_show_christmas_stockings")]
    [InlineData("so what's your what's your show me a christmas stock", false, true, false, "show me Christmas stockings",
        "robot_show_christmas_stockings")]
    [InlineData("so it's back to the future show me christmas", false, true, false, null, "not_understood")]
    [InlineData("show me christmas", false, true, true, null, "not_understood")]
    [InlineData("show me christmas stockings", false, false, false, null, "robot_show_christmas_stockings")]
    [InlineData("show me christmas stockings and follow along", false, false, false, null, "not_understood")]
    [InlineData("show me christmas", true, false, false, null, "not_understood")]
    [InlineData("can can you do ski", false, true, false, "can can you do ski jump", "robot_can_ski_jump")]
    [InlineData("can can can you do a ski", false, true, false,
        "can can can you do a ski jump", "robot_can_ski_jump")]
    [InlineData("do you like pizza with", false, true, false,
        "do you like pizza with pepperoni", "robot_likes_pizza_with_pepperoni")]
    [InlineData("do you like pizza with", false, true, false,
        "do you like pizza with", "robot_likes_pizza_with_pepperoni", "do you like pizza with pepperoni")]
    [InlineData("can can can you do ski", false, true, false,
        "can can can you do a ski", "robot_can_ski_jump", "can can can you do a ski jump")]
    [InlineData("show me christmas", false, true, false,
        "show me christmas", "not_understood", "show me christmas")]
    [InlineData("we went to the store show me some matzo bowl", false, true, false,
        "we went to the store show me some matzo bowl soup", "robot_show_matzah_ball_soup")]
    [InlineData("can you ski", false, false, false, null, "robot_ski")]
    [InlineData("tell me a rid", false, true, false, "tell me a riddle", "robot_tell_riddle")]
    [InlineData("can you recite a hai", false, true, false, "can you recite a haiku", "robot_tell_haiku")]
    [InlineData("that was a great movie tell me a hai", false, true, false, "tell me a haiku", "robot_tell_haiku")]
    [InlineData("that was a great movie tell me a hai", false, true, false,
        "that was a great movie tell me a haiku", "robot_tell_haiku", null, "tell me a haiku")]
    [InlineData("we watched the whole thing give me a palin", false, true, false,
        "we watched the whole thing give me a palindrome", "robot_tell_palindrome", null, "give me a palindrome")]
    [InlineData("we watched the whole thing give me a palin", false, true, false, "give me a palindrome", "robot_tell_palindrome")]
    [InlineData("we watched the whole thing give us a hai", false, true, false,
        "we watched the whole thing give us a haiku", "robot_tell_haiku", null, "give us a haiku")]
    [InlineData("that was a great movie tell us some for", false, true, false,
        "that was a great movie tell us some fortunes", "robot_tell_fortune", null, "tell us some fortunes")]
    [InlineData("that was a great movie read us a hai", false, true, false,
        "that was a great movie read us a haiku", "robot_tell_haiku", null, "read us a haiku")]
    [InlineData("we watched the whole thing give us us a hai", false, true, false,
        "we watched the whole thing give us us a haiku", "robot_tell_haiku", null, "give us a haiku")]
    [InlineData("we watched the whole thing give us us a hai", false, true, false,
        "we watched the whole thing give us a haiku", "robot_tell_haiku", null, "give us a haiku")]
    [InlineData("we watched the whole thing give us a hai", false, true, false,
        "we watched the whole thing give us us a haiku", "robot_tell_haiku", null, "give us a haiku")]
    [InlineData("we watched the whole thing give us a hai", false, true, false,
        "we watched the whole thing give us a haiku then tell me what games you play",
        "compound_pegasus_quips", null, "give us a haiku then tell me what games you play")]
    [InlineData("we watched the whole thing give us us a hai", false, true, false,
        "we watched the whole thing give us a haiku and tell me a riddle",
        "compound_pegasus_quips", null, "give us a haiku and tell me a riddle")]
    [InlineData("we watched the whole thing give us us a hai", false, true, false,
        "we watched the whole thing give us a haiku and tell me a rid", "compound_pegasus_quips",
        "we watched the whole thing give us a haiku and tell me a riddle", "give us a haiku and tell me a riddle",
        false, false)]
    [InlineData("we watched the whole thing give us a hai", false, true, false,
        "we watched the whole thing give us a haiku and tell me a rid", "compound_pegasus_quips",
        "tell me a riddle", "give us a haiku and tell me a riddle", false, false)]
    [InlineData("please do not tell me a hai", false, false, false, null, "chat")]
    [InlineData("beatboxing", false, false, false, null, "robot_beatbox")]
    [InlineData("beatbox beatbox", false, false, false, null, "robot_beatbox")]
    [InlineData("beat beat box", false, false, false, null, "robot_beatbox")]
    [InlineData("could you beat box for me and tell me a rid", false, true, false,
        "tell me a riddle", "compound_pegasus_quips", null, "could you beat box for me and tell me a riddle")]
    [InlineData("riddle", false, false, false, null, "robot_tell_riddle")]
    [InlineData("showoff", false, false, false, null, "robot_show_off")]
    [InlineData("abracadabra", false, false, false, null, "robot_abracadabra")]
    [InlineData("goodnight", false, false, false, null, "good_night")]
    [InlineData("bye", false, false, false, null, "goodbye")]
    [InlineData("adios", false, false, false, null, "goodbye")]
    [InlineData("howdy", false, false, false, null, "hello")]
    [InlineData("sup", false, false, false, null, "whats_up")]
    [InlineData("can can you beatbox tell me", false, true, false,
        "tell me a riddle", "compound_pegasus_quips", null, "can you beatbox and tell me a riddle")]
    [InlineData("how are things tell me", false, true, false,
        "tell me a riddle", "compound_pegasus_quips", null, "how are things and tell me a riddle")]
    [InlineData("can you beatbox and tell me a", false, true, false,
        "tell me a riddle", "compound_pegasus_quips", null, "can you beatbox and tell me a riddle")]
    [InlineData("beatboxing tell me", false, true, false,
        "tell me a riddle", "compound_pegasus_quips", null, "beatboxing and tell me a riddle")]
    [InlineData("beatboxing and tell me", false, true, false,
        "beatboxing and tell me a riddle", "compound_pegasus_quips", null, "beatboxing and tell me a riddle")]
    [InlineData("can you do some beat boxi", false, true, false, "can you do some beat boxing", "robot_beatbox")]
    [InlineData("read us a poe", false, true, false, "read us a poem", "robot_tell_poem")]
    [InlineData("we watched the whole thing read us a poe", false, true, false,
        "we watched the whole thing read us a poem", "robot_tell_poem", null, "read us a poem")]
    [InlineData("we watched the whole thing read us us a poe", false, true, false,
        "we watched the whole thing read us a poem", "robot_tell_poem", null, "read us a poem")]
    [InlineData("we watched the whole thing tell us about one of your", false, true, false,
        "we watched the whole thing tell us about one of your dreams and tell me a riddle", "compound_pegasus_quips",
        null, "tell us about one of your dreams and tell me a riddle")]
    [InlineData("tell us about one of your", false, true, false, "tell us about one of your dreams", "robot_tell_dream")]
    [InlineData("tell me a riddle and tell us about one of your", false, true, false,
        "tell us about one of your dreams", "compound_pegasus_quips", null, "tell me a riddle and tell us about one of your dreams")]
    [InlineData("sing for us", false, false, false, null, "robot_sing")]
    [InlineData("tell me a riddle and can you please beat", false, true, false,
        "can you please beatbox", "compound_pegasus_quips", null, "tell me a riddle and can you please beatbox")]
    [InlineData("we went to the store make me break", false, true, false,
        "we went to the store make me breakfast", "robot_make_breakfast")]
    [InlineData("show me christmas lights and tell me a rid", false, true, false,
        "show me christmas lights and tell me a riddle", "compound_pegasus_quips",
        null, "show me christmas lights and tell me a riddle")]
    [InlineData("show me christmas lights and tell tell me a rid", false, true, false,
        "tell me a riddle", "compound_pegasus_quips", null, "show me christmas lights and tell me a riddle")]
    [InlineData("show me christmas lights and and tell tell me a rid", false, true, false,
        "tell me a riddle", "compound_pegasus_quips", null, "show me christmas lights and tell me a riddle")]
    [InlineData("show me christmas lights and and", false, true, false,
        "show me christmas lights and tell me a riddle", "compound_pegasus_quips",
        null, "show me christmas lights and tell me a riddle")]
    [InlineData("show me christmas lights and tell tell me a rid", false, true, false,
        "tell tell me a riddle", "compound_pegasus_quips", null, "show me christmas lights and tell tell me a riddle")]
    [InlineData("show me christmas lights and tell me a rid", false, true, false,
        "tell me me a riddle", "compound_pegasus_quips", null, "show me christmas lights and tell me me a riddle")]
    [InlineData("show me christmas lights and show me me christmas stock", false, true, false,
        "show me christmas stockings", "compound_pegasus_quips", null, "show me christmas lights and show me christmas stockings")]
    [InlineData("show me christmas lights and tell tell me a rid", true, false, false,
        null, "compound_request_incomplete", null, "show me christmas lights and tell tell me a rid")]
    [InlineData("show me christmas lights and show me christmas", false, true, false,
        "show me christmas lights and show me christmas stockings", "compound_pegasus_quips",
        null, "show me christmas lights and show me christmas stockings")]
    [InlineData("show me christmas lights and show me christmas", true, false, false, null,
        "compound_request_incomplete", null, "show me christmas lights and show me christmas")]
    [InlineData("show me christmas lights and chess", false, false, false, null, "not_understood")]
    [InlineData("what what are your plans for nascar but", false, true, false, null,
        "robot_plans_for_nascar", null, "what are your plans for nascar")]
    [InlineData("what are your plans for nascar and tell me", false, true, false,
        "what are your plans for nascar and tell me a riddle", "compound_pegasus_quips",
        null, "what are your plans for nascar and tell me a riddle")]
    [InlineData("what time is it and then tell me", false, true, false,
        "what time is it and then tell me the weather", "compound_conversation",
        null, "what time is it and then tell me the weather")]
    [InlineData("what time is it and tell me the weath", false, true, false,
        "tell me the weather", "compound_conversation", null, "what time is it and tell me the weather")]
    [InlineData("tell me the weather today and tell me the weather tomor", false, true, false,
        "tell me the weather tomorrow", "compound_conversation", null,
        "tell me the weather today and tell me the weather tomorrow")]
    [InlineData("what time is it and tell me the weather", false, false, false,
        null, "compound_conversation", null, "what time is it and tell me the weather")]
    [InlineData("are you stubborn and spell your name and tell me", false, true, false,
        "are you stubborn and spell your name and tell me a riddle", "compound_pegasus_quips",
        null, "are you stubborn and spell your name and tell me a riddle")]
    [InlineData("tell me the weather today then tell me the weather tomorrow", false, true, false,
        "tell me the weather today then tell me the weather tomorrow then tell me your cloud version", "compound_conversation",
        null, "tell me the weather today then tell me the weather tomorrow then tell me your cloud version", true)]
    [InlineData("tell me the weather today then tell me the weather tomorrow", false, false, false, null,
        "compound_conversation", null, "tell me the weather today then tell me the weather tomorrow")]
    [InlineData("tell me the weather today tell me the weather tomorrow then tell", false, true, false,
        "tell me the weather today tell me the weather tomorrow then tell me your cloud version", "compound_conversation",
        null, "tell me the weather today tell me the weather tomorrow then tell me your cloud version")]
    [InlineData("tell me the weather today tell me the weather tomorrow", false, true, false,
        "tell me the weather today tell me the weather tomorrow then tell me your", "compound_conversation",
        "tell me the weather today tell me the weather tomorrow then tell me your cloud version",
        "tell me the weather today tell me the weather tomorrow then tell me your cloud version", true)]
    [InlineData("do you know r2d2 what were you up to today", false, false, false, null,
        "compound_pegasus_quips", null, "do you know r2d2 what were you up to today")]
    [InlineData("do you like triceratops what do you think of", false, true, false,
        "do you like triceratops what do you think of bree", "compound_pegasus_quips",
        null, "do you like triceratops what do you think of bree")]
    [InlineData("do you like triceratops what do you think of", true, false, false, null,
        "compound_request_incomplete", null, "do you like triceratops what do you think of")]
    [InlineData("tell me the weather today then tell me the weather tomorrow then tell me your cloud", true, false,
        false, null, "compound_request_incomplete", null,
        "tell me the weather today then tell me the weather tomorrow then tell me your cloud")]
    [InlineData("do you want mac and cheese and would you like some hot cha", false, true, false,
        "do you want mac and cheese and would you like some hot chocolate", "compound_pegasus_quips",
        null, "do you want mac and cheese and would you like some hot chocolate")]
    [InlineData("do you want mac and cheese and would you like some hot", false, true, false,
        "do you want mac and cheese and would you like some hot chocolate", "compound_pegasus_quips",
        null, "do you want mac and cheese and would you like some hot chocolate")]
    [InlineData("do you want some mac and cheese and then do you would you like some hot choc", false, true, false,
        "do you want some mac and cheese and then do you would you like some hot chocolate", "compound_pegasus_quips",
        null, "do you want some mac and cheese and then do you would you like some hot chocolate")]
    [InlineData("do you want mac and cheese and would you like some hot cha", true, false, false,
        null, "compound_request_incomplete", null, "do you want mac and cheese and would you like some hot cha")]
    [InlineData("would you like some mac and cheese and", false, true, false,
        "would you like some mac and cheese and some hot", "compound_pegasus_quips",
        "would you like some mac and cheese and some hot chocolate",
        "would you like some mac and cheese and some hot chocolate", false, false)]
    [InlineData("would you like some mac and cheese and some hot", true, false, false,
        null, "compound_request_incomplete", null, "would you like some mac and cheese and some hot")]
    [InlineData("would you like some mac and cheese and some hot", false, true, false,
        "some hot chocolate", "compound_pegasus_quips", null, "would you like some mac and cheese and some hot chocolate")]
    [InlineData("would you like some mac and cheese and some hot", false, true, false,
        "some hot cocoa", "compound_pegasus_quips", null, "would you like some mac and cheese and some hot cocoa")]
    [InlineData("would you like some mac and cheese in some hot chocolate", false, false, false,
        null, "compound_pegasus_quips")]
    [InlineData("would you like some mac and cheese in some hot", false, true, false,
        "some hot chocolate", "compound_pegasus_quips", null, "would you like some mac and cheese and some hot chocolate")]
    [InlineData("would you like some mac and cheese and in some hot", false, true, false,
        "some hot chocolate", "compound_pegasus_quips", null, "would you like some mac and cheese and some hot chocolate")]
    [InlineData("would you like some mac and cheese in then some hot chocolate", false, false, false,
        null, "compound_pegasus_quips")]
    [InlineData("do you want mac and cheese in would you like some hot cha", false, true, false,
        "would you like some hot chocolate", "compound_pegasus_quips", null, "do you want mac and cheese and would you like some hot chocolate")]
    [InlineData("would you like some mac and cheese and and some hot", false, true, false,
        "some hot chocolate", "compound_pegasus_quips", null, "would you like some mac and cheese and some hot chocolate")]
    [InlineData("do you want mac and cheese and then then would you like some hot cha", false, true, false,
        "would you like some hot chocolate", "compound_pegasus_quips", null,
        "do you want mac and cheese and would you like some hot chocolate")]
    [InlineData("do you want mac and cheese and would you like some hot cha", false, true, false,
        "would you like some hot chocolate", "compound_pegasus_quips", null,
        "do you want mac and cheese and would you like some hot chocolate")]
    [InlineData("do you want mac and cheese and would you like some hot cha", false, true, false,
        "hey jibo would you like some hot chocolate", "robot_wants_hot_cocoa")]
    [InlineData("what are your plans for nascar but", false, true, false,
        "what are your plans for nascar but tell me a riddle", "knowledge_search_not_found",
        null, "what are your plans for nascar but tell me a riddle")]
    [InlineData("what are your plans for nascar and tell me", false, true, false,
        "what are your plans for nascar", "compound_request_incomplete",
        null, "what are your plans for nascar and tell me")]
    [InlineData("what are your plans for nascar and tell me a riddle", false, false, false, null,
        "compound_pegasus_quips", null, "what are your plans for nascar and tell me a riddle")]
    [InlineData("what are your plans for nascar and tell me", true, false, false, null,
        "compound_request_incomplete", null, "what are your plans for nascar and tell me")]
    [InlineData("what are your plans for nascar and tell me a rid", false, true, false,
        "tell me a riddle", "compound_pegasus_quips", null, "what are your plans for nascar and tell me a riddle")]
    [InlineData("is morgan creative and tell me a rid", false, true, false,
        "tell me a riddle", "compound_pegasus_quips", null, "is morgan creative and tell me a riddle",
        false, true, "Morgan")]
    [InlineData("morgan is kind and then", false, true, false,
        "morgan is kind and then tell me a riddle", "compound_pegasus_quips",
        null, "morgan is kind and then tell me a riddle", false, true, "Morgan")]
    [InlineData("do you think morgan is funny and tell me", true, false, false, null,
        "compound_request_incomplete", null, "do you think morgan is funny and tell me", false, true, "Morgan")]
    [InlineData("tell me a riddle and do you think morgan is", false, true, false,
        "do you think morgan is kind", "compound_pegasus_quips", null, "tell me a riddle and do you think morgan is kind",
        false, true, "Morgan")]
    [InlineData("tell me a riddle then would you say that", false, true, false,
        "tell me a riddle then would you say that morgan is kind", "compound_pegasus_quips",
        null, "tell me a riddle then would you say that morgan is kind", false, true, "Morgan")]
    [InlineData("tell me a riddle and does morgan seem", false, true, false,
        "does morgan seem happy", "compound_pegasus_quips",
        null, "tell me a riddle and does morgan seem happy", false, true, "Morgan")]
    [InlineData("tell me a riddle and do you think morgan is", true, false, false, null,
        "compound_request_incomplete", null, "tell me a riddle and do you think morgan is", false, true, "Morgan")]
    [InlineData("show me christmas lights and um show me christmas stock", false, true, false,
        "show me christmas stockings", "compound_pegasus_quips", null, "show me christmas lights and show me christmas stockings")]
    [InlineData("tell me a riddle and what did you do last", false, true, false,
        "what did you do last month", "compound_pegasus_quips", null, "tell me a riddle and what did you do last month")]
    [InlineData("tell me a riddle and what robots do you look", false, true, false,
        "what robots do you look up to", "compound_pegasus_quips", null, "tell me a riddle and what robots do you look up to")]
    [InlineData("what robots do you admire and tell me about be a mak", false, true, false,
        "tell me about be a maker", "compound_pegasus_quips", null, "what robots do you admire and tell me about be a maker")]
    [InlineData("what robots do you admire tell me about be a mak", false, true, false,
        "tell me about be a maker", "compound_pegasus_quips", null, "what robots do you admire and tell me about be a maker")]
    [InlineData("tell me a riddle what robots do you look", false, true, false,
        "what robots do you look up to", "compound_pegasus_quips", null, "tell me a riddle and what robots do you look up to")]
    [InlineData("what robots do you admire uh what is be a mak", false, true, false,
        "what is be a maker", "compound_pegasus_quips", null, "what robots do you admire and what is be a maker")]
    [InlineData("tell me a riddle what robots do you look", false, true, false,
        "what is your iq", "robot_what_is_your_iq", null, "what is your iq")]
    [InlineData("what robots do you admire tell me a riddle", false, false, false, null, "compound_pegasus_quips")]
    [InlineData("tell me a riddle what is your i q", false, false, false, null, "compound_pegasus_quips")]
    [InlineData("what robots do you admire what is be a maker", false, false, false, null, "compound_pegasus_quips")]
    [InlineData("your eye looks nice tell me a riddle", false, false, false, null, "compound_pegasus_quips")]
    [InlineData("show me ping pong in tell me a riddle", false, false, false, null, "compound_pegasus_quips")]
    [InlineData("show me ping pong and in tell me a riddle", false, false, false, null, "compound_pegasus_quips")]
    [InlineData("play ping pong pay attention", false, false, false, null, "robot_play_ping_pong")]
    [InlineData("play ping pong attention", false, false, false, null, "robot_play_ping_pong")]
    [InlineData("play ping pong and show me a riddle", false, false, false, null, "compound_pegasus_quips")]
    [InlineData("what are you doing for nascar and show me a riddle", false, false, false, null, "compound_pegasus_quips")]
    [InlineData("what are you doing for nascar and tell me a riddle", false, false, false, null, "compound_pegasus_quips")]
    [InlineData("what are you doing for nascar and show me", false, true, false,
        "what are you doing for nascar and show me a riddle", "compound_pegasus_quips",
        null, "what are you doing for nascar and show me a riddle")]
    [InlineData("show me a turkey in tell me a rid", false, true, false,
        "tell me a riddle", "compound_pegasus_quips", null, "show me a turkey and tell me a riddle")]
    [InlineData("show me a turkey in then tell me a rid", false, true, false,
        "tell me a riddle", "compound_pegasus_quips", null, "show me a turkey and tell me a riddle")]
    [InlineData("tell me a riddle and what did you have for din", false, true, false,
        "what did you have for dinner yesterday", "compound_pegasus_quips", null, "tell me a riddle and what did you have for dinner yesterday")]
    [InlineData("tell me a riddle and what robots do you look", false, true, false,
        "what is your iq", "robot_what_is_your_iq", null, "what is your iq")]
    [InlineData("tell me about be a mak", false, true, false,
        "tell me about be a maker", "robot_what_is_be_a_maker")]
    [InlineData("tell me a riddle and how do you spell", false, true, false,
        "how do you spell apple", "compound_conversation", null, "tell me a riddle and how do you spell apple")]
    [InlineData("tell me a riddle and how many days until", false, true, false,
        "how many days until christmas", "compound_conversation", null, "tell me a riddle and how many days until christmas")]
    [InlineData("what are your plans for nascar and tell me a rid", false, true, false,
        "tell me a poem", "robot_tell_poem", null, "tell me a poem")]
    [InlineData("what are your plans for nascar and tell me a rid", false, true, false,
        "hey jibo tell me a riddle", "robot_tell_riddle")]
    public async Task BufferedHotphraseOggAudio_PegasusRequestDefersOnlyWhileMoreAudioMayHelp(
        string initialTranscript, bool endOfStream, bool shouldDefer, bool slowProbe, string? continuation,
        string expectedIntent, string? finalTranscript = null, string? expectedTranscript = null,
        bool appendDuringFirstProbe = false, bool appendDuringSecondProbe = true, string? loopMemberName = null)
    {
        var stateStore = new InMemoryCloudStateStore();
        var blockingStt = slowProbe ? new BlockingBufferedAudioSttStrategy(initialTranscript) : null;
        var queuedStt = new QueuedBufferedAudioSttStrategy(
            finalTranscript is null
                ? [initialTranscript, continuation ?? initialTranscript]
                : [initialTranscript, continuation!, finalTranscript]);
        ISttStrategy stt = blockingStt is not null ? blockingStt : queuedStt;
        var service = CreateService(stateStore, sttStrategies:
        [
            stt
        ], useCloudStateForInteraction: loopMemberName is not null);
        const string token = "hub-incomplete-visual-request";
        WebSocketMessageEnvelope Envelope(string? text = null, byte[]? binary = null) => new()
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = text,
            Binary = binary
        };

        if (finalTranscript is not null || appendDuringFirstProbe)
        {
            queuedStt.BeforeTranscriptAsync = async probe =>
            {
                if (probe == 1 ? appendDuringFirstProbe : finalTranscript is not null && appendDuringSecondProbe)
                    Assert.Empty(await service.HandleMessageAsync(Envelope(binary: BuildOggFrame(0x00))));
            };
        }
        await service.HandleMessageAsync(Envelope(
            """{"type":"LISTEN","transID":"trans-visual","data":{"hotphrase":true,"rules":["launch"]}}"""));
        await service.HandleMessageAsync(Envelope(
            """{"type":"CONTEXT","transID":"trans-visual","data":{"hotphrase":true}}"""));
        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"), BuildOggFrame(0x00, "OpusTags"),
                     BuildOggFrame(0x00), BuildOggFrame(0x00), BuildOggFrame(0x00),
                     BuildOggFrame(0x00), BuildOggFrame(0x00), BuildOggFrame(0x00)
                 })
            Assert.Empty(await service.HandleMessageAsync(Envelope(binary: frame)));

        var envelope = Envelope();
        var session = stateStore.FindSessionByToken(token);
        Assert.NotNull(session);
        if (loopMemberName is not null)
        {
            const string robotId = "robot-compound-loop-voice";
            var loop = stateStore.AddLoop("Compound Loop", stateStore.GetAccount().AccountId, robotId, robotId);
            stateStore.AddLoopMember(loop.LoopId, null, null, loopMemberName, null, null, null, false, "member");
            session.Metadata["registeredRobotId"] = robotId;
        }
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow.AddMilliseconds(-3100);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow;

        var firstProbe = endOfStream
            ? service.HandleMessageAsync(Envelope(binary: BuildOggFrame(0x04)))
            : service.HandleIdleAsync(session, envelope);
        if (blockingStt is not null)
        {
            await blockingStt.Started.WaitAsync(TimeSpan.FromSeconds(5));
            session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow.AddMilliseconds(-1400);
            blockingStt.Release();
        }

        var replies = await firstProbe;
        if (shouldDefer)
        {
            Assert.Empty(replies);
            Assert.Equal(1, session.TurnState.IncompletePegasusDeferralCount);
            Assert.Empty(await service.HandleIdleAsync(session, envelope));
            Assert.Null(session.LastIntent);

            if (session.TurnState.DeferredPegasusClauseTranscript is not null)
            {
                Assert.True(session.TurnState.AutoFinalizeBlockedUntilUtc > DateTimeOffset.UtcNow);
                var before = session.TurnState.BufferedAudioBytes;
                var frame = BuildOggFrame(0x00);
                Assert.Empty(await service.HandleMessageAsync(Envelope(binary: frame)));
                Assert.Equal(before + frame.Length, session.TurnState.BufferedAudioBytes);
                session.TurnState.AutoFinalizeBlockedUntilUtc = DateTimeOffset.UtcNow.AddMilliseconds(-1);
            }

            if (continuation is not null)
            {
                // A fresh non-EOS page should allow the next probe to use the expanded buffer.
                session.TurnState.LastAutoFinalizeAttemptUtc = DateTimeOffset.UtcNow.AddMilliseconds(-350);
                replies = await service.HandleMessageAsync(Envelope(binary: BuildOggFrame(0x00)));
                if (finalTranscript is not null)
                {
                    Assert.Empty(replies);
                    Assert.Equal(2, session.TurnState.IncompletePegasusDeferralCount);
                    Assert.Null(session.LastIntent);
                    if (session.TurnState.AutoFinalizeBlockedUntilUtc.HasValue)
                        session.TurnState.AutoFinalizeBlockedUntilUtc = DateTimeOffset.UtcNow.AddMilliseconds(-1);
                    session.TurnState.LastAutoFinalizeAttemptUtc = DateTimeOffset.UtcNow.AddMilliseconds(-350);
                    replies = appendDuringSecondProbe
                        ? await service.HandleIdleAsync(session, envelope)
                        : await service.HandleMessageAsync(Envelope(binary: BuildOggFrame(0x00)));
                }
            }
            else
            {
                session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow.AddMilliseconds(-1300);
                session.TurnState.LastAutoFinalizeAttemptUtc = DateTimeOffset.UtcNow.AddMilliseconds(-350);
                replies = await service.HandleIdleAsync(session, envelope);
            }
        }

        Assert.Equal(3, replies.Count);
        Assert.Equal(expectedIntent, session.LastIntent);
        if (expectedTranscript is not null)
            Assert.Equal(expectedTranscript, session.LastTranscript);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(0, session.TurnState.IncompletePegasusDeferralCount);
    }

    [Theory]
    [InlineData("what are you doing for nascar and tell me a riddle and tell me")]
    [InlineData("what are you doing for nascar and tell me a riddle and what’s your glitter")]
    [InlineData("play ping pong and tell me a riddle my mortal kombat")]
    public void CompoundRecovery_DoesNotDiscardExplicitFollowUpsOrExpandToOtherPairs(string transcript)
    {
        Assert.NotEqual(2, PegasusQuipRoutes.FindCompoundRequest(transcript, transcript)?.Length);
    }

    [Theory]
    [InlineData("play ping pong and tell me a red", "tell me a")]
    [InlineData("play ping pong and show me a skill lie", "show me a")]
    [InlineData("play ping pong and tell me a riddle", null)]
    [InlineData("play ping pong and tell me a riddle and tell me your cloud version", null)]
    public void CompoundFragments_WaitForAnUnresolvedOpeningAndLeaveSupportedCommandsAlone(
        string transcript, string? expectedOpening)
    {
        Assert.Equal(expectedOpening, PegasusQuipRoutes.FindUnfinishedClause(transcript, transcript)?.RejoinPrefix);
    }
    [Theory]
    [InlineData("show me mittens and what", "show me mittens and what", "robot_show_mittens", "RA_JBO_ShowMittens")]
    [InlineData("show me mittens and what", "what is your cloud version", "compound_conversation", "Compoundcloudversion")]
    [InlineData("show me your christmas tree and do something",
        "show me your christmas tree and show me mittens", "compound_pegasus_quips", "Compoundrobotshowmittens")]
    [InlineData("show me your christmas tree and your",
        "your mittens", "compound_pegasus_quips", "Compoundrobotshowmittens")]
    [InlineData("show me mittens and your christmas",
        "your christmas tree", "compound_pegasus_quips", "Compoundrobotshowmittens")]
    [InlineData("show me your christmas tree and your mittens and what",
        "what is your cloud version", "compound_conversation", "Compoundcloudversion")]
    public async Task BufferedHotphraseOggAudio_VisualFollowUpWaitsForSpeechBeforeFinishing(
        string partial, string latest, string expectedIntent, string expectedPrompt)
    {
        var stt = new QueuedBufferedAudioSttStrategy(partial, latest);
        var store = new InMemoryCloudStateStore();
        var service = CreateService(store, sttStrategies: [stt]);
        const string token = "hub-visual-follow-up";
        WebSocketMessageEnvelope Envelope(string? text = null, byte[]? binary = null) => new()
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = text,
            Binary = binary
        };

        await service.HandleMessageAsync(Envelope(
            """{"type":"LISTEN","transID":"visual-follow-up","data":{"hotphrase":true,"rules":["launch"]}}"""));
        await service.HandleMessageAsync(Envelope(
            """{"type":"CONTEXT","transID":"visual-follow-up","data":{}}"""));
        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"), BuildOggFrame(0x00, "OpusTags"),
                     BuildOggFrame(0x00), BuildOggFrame(0x00), BuildOggFrame(0x00), BuildOggFrame(0x00)
                 })
            Assert.Empty(await service.HandleMessageAsync(Envelope(binary: frame)));

        var session = Assert.IsType<CloudSession>(store.FindSessionByToken(token));
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow.AddMilliseconds(-3100);
        stt.BeforeTranscriptAsync = async probe =>
        {
            if (probe != 1) return;
            Assert.Empty(await service.HandleMessageAsync(Envelope(binary: BuildOggFrame(0x00))));
            Assert.Empty(await service.HandleMessageAsync(Envelope(binary: BuildOggFrame(0x00))));
        };

        Assert.Empty(await service.HandleIdleAsync(session, Envelope()));
        Assert.Equal(partial, session.TurnState.DeferredPegasusClauseTranscript);
        Assert.Null(session.LastIntent);
        Assert.Empty(await service.HandleIdleAsync(session, Envelope()));

        session.TurnState.AutoFinalizeBlockedUntilUtc = DateTimeOffset.UtcNow.AddMilliseconds(-1);
        session.TurnState.LastAutoFinalizeAttemptUtc = DateTimeOffset.UtcNow.AddMilliseconds(-350);
        var replies = await service.HandleIdleAsync(session, Envelope());

        Assert.Equal(expectedIntent, session.LastIntent);
        var playback = Assert.Single(replies, reply => ReadReplyType(reply) == "SKILL_ACTION");
        Assert.Contains(expectedPrompt, playback.Text);
        if (expectedIntent == "compound_conversation")
            Assert.Contains("Compoundrobotshowmittens", playback.Text);
        if (expectedIntent == "compound_pegasus_quips")
            Assert.Contains("Compoundrobotshowchristmastree", playback.Text);
    }

    [Theory]
    [InlineData("what are your plans for nascar and tell me", false, 0, 3)]
    [InlineData("what are your plans for nascar and tell me", false, 1, 4)]
    [InlineData("what are your plans for nascar and tell me", false, 2, 4)]
    [InlineData("what are your plans for nascar and tell me", true, 2, 3)]
    [InlineData("what are your plans for nascar and tell me", false, 3, 4)]
    [InlineData("what's your plans for nascar and tell me a", false, 2, 4)]
    [InlineData("what's your plans for nascar and tell me a", true, 2, 3)]
    [InlineData("what are you doing for nascar and tell me a", false, 2, 4,
        " what's your glitter", " my mortal kombat")]
    [InlineData("what are you doing for nascar and tell me a", true, 2, 3,
        " my mortal kombat")]
    [InlineData("what are you doing for nascar and tell me a", false, 2, 3, "", "",
        "what are you doing for nascar and", " red")]
    [InlineData("what are you doing for nascar and tell me a", true, 2, 3, "", "",
        "what are you doing for nascar and", " red")]
    [InlineData("what are you doing for nascar and tell me a", false, 2, 4, "", "", null, " reed")]
    [InlineData("what are you doing for nascar and tell me a", true, 2, 3, "", "", null, " rid dill")]
    public async Task BufferedHotphraseOggAudio_PausedNascarReadsUnprobedAudioBeforeFinalizing(
        string partial, bool extraCommandInConfirmation, int appendedPages,
        int expectedProbes, string firstCompleteSuffix = "", string confirmationSuffix = "", string? dangling = null,
        string partialSuffix = "")
    {
        var full = partial.EndsWith(" a", StringComparison.Ordinal) ? partial + " riddle" : partial + " a riddle";
        var withExtraCommand = full + " and tell me your cloud version";
        var confirmed = extraCommandInConfirmation ? withExtraCommand : full + confirmationSuffix;
        var firstPartial = partial + partialSuffix;
        string[] transcripts = [firstPartial, full + firstCompleteSuffix, confirmed, withExtraCommand];
        var stt = new QueuedBufferedAudioSttStrategy(dangling is null ? transcripts : [dangling, .. transcripts]);
        var store = new InMemoryCloudStateStore();
        var service = CreateService(store, sttStrategies: [stt]);
        const string token = "hub-paused-nascar-confirmation";
        WebSocketMessageEnvelope Envelope(string? text = null, byte[]? binary = null) => new()
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = text,
            Binary = binary
        };

        await service.HandleMessageAsync(Envelope(
            """{"type":"LISTEN","transID":"nascar-confirmation","data":{"hotphrase":true,"rules":["launch"]}}"""));
        await service.HandleMessageAsync(Envelope(
            """{"type":"CONTEXT","transID":"nascar-confirmation","data":{}}"""));
        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"), BuildOggFrame(0x00, "OpusTags"),
                     BuildOggFrame(0x00), BuildOggFrame(0x00), BuildOggFrame(0x00),
                     BuildOggFrame(0x00)
                 })
            Assert.Empty(await service.HandleMessageAsync(Envelope(binary: frame)));

        var session = Assert.IsType<CloudSession>(store.FindSessionByToken(token));
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow.AddMilliseconds(-3100);
        var probes = 0;
        stt.BeforeTranscriptAsync = async probe =>
        {
            probes = probe;
            var confirmationProbe = dangling is null ? 3 : 4;
            var pages = probe == confirmationProbe ? appendedPages : probe > confirmationProbe ? 0 : 2;
            for (var i = 0; i < pages; i++)
                Assert.Empty(await service.HandleMessageAsync(Envelope(binary: BuildOggFrame(0x00))));
        };

        Assert.Empty(await service.HandleIdleAsync(session, Envelope()));
        if (dangling is not null)
        {
            Assert.Equal(dangling, session.TurnState.DeferredPegasusClauseTranscript);
            session.TurnState.AutoFinalizeBlockedUntilUtc = DateTimeOffset.UtcNow.AddMilliseconds(-1);
            session.TurnState.LastAutoFinalizeAttemptUtc = DateTimeOffset.UtcNow.AddMilliseconds(-350);
            Assert.Empty(await service.HandleIdleAsync(session, Envelope()));
        }

        Assert.Equal(firstPartial, session.TurnState.DeferredPegasusClauseTranscript);
        Assert.Null(session.LastIntent);
        session.TurnState.AutoFinalizeBlockedUntilUtc = DateTimeOffset.UtcNow.AddMilliseconds(-1);
        session.TurnState.LastAutoFinalizeAttemptUtc = DateTimeOffset.UtcNow.AddMilliseconds(-350);
        Assert.Empty(await service.HandleIdleAsync(session, Envelope()));
        Assert.Null(session.LastIntent);

        session.TurnState.LastAutoFinalizeAttemptUtc = DateTimeOffset.UtcNow.AddMilliseconds(-350);
        var replies = await service.HandleIdleAsync(session, Envelope());
        if (expectedProbes == 4)
        {
            Assert.Empty(replies);
            session.TurnState.LastAutoFinalizeAttemptUtc = DateTimeOffset.UtcNow.AddMilliseconds(-350);
            replies = await service.HandleIdleAsync(session, Envelope());
        }

        Assert.Equal(expectedProbes + (dangling is null ? 0 : 1), probes);
        var skill = Assert.Single(replies, reply => ReadReplyType(reply) == "SKILL_ACTION");
        Assert.Contains("Compoundrobotplansfornascar", skill.Text);
        Assert.Contains("Compoundrobottellriddle", skill.Text);
        if (extraCommandInConfirmation || expectedProbes == 4)
            Assert.Contains("Compoundcloudversion", skill.Text);
        Assert.Equal(expectedProbes == 4 ? withExtraCommand : confirmed, session.LastTranscript);
    }

    [Theory]
    [InlineData("what are your plans for nascar and tell me",
        "what are your plans for nascar and tell me a riddle")]
    [InlineData("tell me the weather today then tell me the weather tomorrow",
        "tell me the weather today then tell me the weather tomorrow then tell me your cloud version")]
    [InlineData("who is your favorite reindeer in do you like hallows on",
        "who is your favorite reindeer in do you like hollives on pizza")]
    [InlineData("do you want your picture taken and tell me a riddle",
        "do you want your picture taken and tell me a riddle", true)]
    [InlineData("what are you doing for nascar and show me a riddle",
        "what are you doing for nascar and show me a riddle", true, null, true)]
    [InlineData("what are you doing for nascar and show me a riddle",
        "what are you doing for nascar and show me a riddle and tell me your cloud version", true, null, true, true)]
    [InlineData("tell me a riddle then could you please beat boss",
        "tell me a riddle then could you please beatbox")]
    [InlineData("tell me a riddle then could you please beat boss",
        "tell me a riddle then could you please beatbox and tell me your cloud version", false,
        "tell me a riddle then could you please beatbox")]
    public async Task BufferedHotphraseOggAudio_DistinguishesNewSpeechFromSilentEndPageAfterSlowProbe(
        string partialTranscript, string fullTranscript, bool onlyComfortNoise = false, string? earlyAlternative = null,
        bool leadingComfortNoisePage = false, bool unknownQuietPage = false)
    {
        var stateStore = new InMemoryCloudStateStore();
        var stt = new QueuedBufferedAudioSttStrategy(partialTranscript, fullTranscript)
        {
            FirstProbeAlternatives = earlyAlternative is null ? [] : [new SttHypothesis(earlyAlternative, 0.74f)]
        };
        var service = CreateService(stateStore, sttStrategies: [stt]);
        const string token = "hub-stale-compound-probe";
        WebSocketMessageEnvelope Envelope(string? text = null, byte[]? binary = null) => new()
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = text,
            Binary = binary
        };

        await service.HandleMessageAsync(Envelope(
            """{"type":"LISTEN","transID":"trans-stale-compound-probe","data":{"hotphrase":true,"rules":["launch"]}}"""));
        await service.HandleMessageAsync(Envelope(
            """{"type":"CONTEXT","transID":"trans-stale-compound-probe","data":{"hotphrase":true}}"""));
        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"), BuildOggFrame(0x00, "OpusTags"),
                     BuildOggFrame(0x00), BuildOggFrame(0x00), BuildOggFrame(0x00),
                     BuildOggFrame(0x00), BuildOggFrame(0x00), BuildOggFrame(0x00)
                 })
            Assert.Empty(await service.HandleMessageAsync(Envelope(binary: frame)));

        var session = stateStore.FindSessionByToken(token);
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow.AddMilliseconds(-3100);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow;
        stt.BeforeTranscriptAsync = async probe =>
        {
            if (probe != 1) return;

            byte[] endFrame;
            if (onlyComfortNoise)
            {
                endFrame = new byte[31];
                "OggS"u8.CopyTo(endFrame);
                endFrame[5] = 0x04;
                endFrame[26] = 1;
                endFrame[27] = 3;
                byte[] comfortNoisePacket = [0xf8, 0xff, 0xfe];
                comfortNoisePacket.CopyTo(endFrame.AsSpan(28));
                if (leadingComfortNoisePage)
                {
                    var quietPage = endFrame.ToArray();
                    quietPage[5] = 0;
                    if (unknownQuietPage) quietPage[^1] = 0xfd;
                    Assert.Empty(await service.HandleMessageAsync(Envelope(binary: quietPage)));
                }
            }
            else
            {
                Assert.Empty(await service.HandleMessageAsync(Envelope(binary: BuildOggFrame(0x00))));
                endFrame = BuildOggFrame(0x04);
            }

            Assert.Empty(await service.HandleMessageAsync(Envelope(binary: endFrame)));
            session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow.AddSeconds(-10);
        };

        var firstReplies = await service.HandleIdleAsync(session, Envelope());
        if (onlyComfortNoise && !unknownQuietPage)
        {
            Assert.Equal(3, firstReplies.Count);
            Assert.Equal(fullTranscript, session.LastTranscript);
            Assert.Equal("compound_pegasus_quips", session.LastIntent);
            Assert.False(session.TurnState.AwaitingTurnCompletion);
            return;
        }

        Assert.Empty(firstReplies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(1, session.TurnState.IncompletePegasusDeferralCount);
        Assert.Null(session.LastIntent);

        Assert.Equal(3, (await service.HandleIdleAsync(session, Envelope())).Count);
        Assert.Equal(fullTranscript, session.LastTranscript);
        Assert.StartsWith("compound_", session.LastIntent);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
    }

    [Theory]
    [InlineData("can you use a b's b box and tell me a riddle i will get a",
        "can you beesbee box and tell me a riddle", true, true)]
    [InlineData("can you use a b's b box and tell me a riddle i will get a",
        "can you beat box", true, false)]
    [InlineData("can you use a b's b box and tell me a riddle and tell me the weather",
        "can you beat box and tell me a riddle", false, false)]
    [InlineData("could you please be boss",
        "can you beat box and tell me a riddle", true, false)]
    [InlineData("can you use a b's b box and tell me a riddle i will get a",
        "can you beat box and tell me a riddle", false, true, true)]
    [InlineData("can you use a b's b box and tell me a riddle and tell me the weather",
        "can you beat box and tell me a riddle", false, false, true)]
    [InlineData("could you b box then give me a riddle",
        "could you beat box then give me a riddle", true, true)]
    [InlineData("can you use a b s b box and then can you tell me a riddle",
        "can you beat box and then can you tell me a riddle", false, true, true)]
    [InlineData("can you b box in give me another riddle",
        "can you beat box and give me another riddle", true, true)]
    [InlineData("could you build a bee box and then give me a riddle",
        "could you beat box and then give me a riddle", false, false, true)]
    [InlineData("could you b box then give me a riddle and tell me the weather",
        "could you beat box then give me a riddle", false, false, true)]
    [InlineData("can you b box", "can you beat box", false, true, true, "robot_beatbox")]
    [InlineData("could you bee box", "could you beatbox", false, true, true, "robot_beatbox")]
    [InlineData("could you bee box", "could you beatbox and tell me a riddle", false, false, true, "robot_beatbox")]
    [InlineData("can you b box", "can you bee box", false, false, true, "robot_beatbox")]
    [InlineData("could you build a bee box", "could you beatbox", false, false, true, "robot_beatbox")]
    [InlineData("could you please be boss", "could you please beatbox", false, false, true, "robot_beatbox")]
    [InlineData("can you bee box", "can you beat box", false, false, false, "robot_beatbox")]
    [InlineData("could you please be boss", "could you please beat box", true, true, false, "robot_beatbox")]
    [InlineData("could you please be boss", "could you please be boss", true, false, false, "robot_beatbox")]
    [InlineData("could you please be the boss", "could you please beat box", false, false, false, "robot_beatbox")]
    [InlineData("could you please be boss", "could you please beat box and tell me a riddle", true, false, false, "robot_beatbox")]
    [InlineData("tell me a riddle then could you please beat boss",
        "tell me a riddle then could you please beatbox", true, true)]
    [InlineData("give me a riddle then could you b box",
        "give me a riddle then could you beatbox", false, true, true)]
    [InlineData("give me a riddle then could you b box",
        "could you beatbox then give me a riddle", true, false, true)]
    [InlineData("give me a riddle then could you b box and tell me the weather",
        "give me a riddle then could you beatbox", false, false, true)]
    [InlineData("give me a riddle then could you please meet boss",
        "give me a riddle then could you please beatbox", false, false, true)]
    [InlineData("can you beatbox and tell mia rental",
        "can you beatbox and tell me a riddle", false, true, true)]
    [InlineData("can you beatbox and tell me about a rental",
        "can you beatbox and tell me a riddle", false, false, true)]
    public async Task BufferedHotphraseOggAudio_RecoversBeatboxConservatively(
        string firstTranscript, string retryTranscript, bool shouldRetry, bool shouldUseRetry,
        bool candidateInFirstResponse = false, string expectedIntent = "compound_pegasus_quips")
    {
        var store = new InMemoryCloudStateStore();
        var stt = new RetryableBufferedAudioSttStrategy(firstTranscript, retryTranscript, candidateInFirstResponse,
            includeStandaloneDecoy: expectedIntent == "compound_pegasus_quips");
        var service = CreateService(store, sttStrategies: [stt]);
        const string token = "hub-beatbox-wider-search";
        WebSocketMessageEnvelope Envelope(string? text = null, byte[]? binary = null) => new()
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = text,
            Binary = binary
        };

        await service.HandleMessageAsync(Envelope(
            """{"type":"LISTEN","transID":"trans-beatbox-wider-search","data":{"hotphrase":true,"rules":["launch"]}}"""));
        await service.HandleMessageAsync(Envelope(
            """{"type":"CONTEXT","transID":"trans-beatbox-wider-search","data":{"hotphrase":true}}"""));
        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"), BuildOggFrame(0x00, "OpusTags"),
                     BuildOggFrame(0x00), BuildOggFrame(0x00), BuildOggFrame(0x00)
                 })
            Assert.Empty(await service.HandleMessageAsync(Envelope(binary: frame)));

        var session = store.FindSessionByToken(token);
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow.AddSeconds(-2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow;
        var replies = await service.HandleMessageAsync(Envelope(binary: BuildOggFrame(0x04)));

        Assert.Equal(shouldRetry ? 1 : 0, stt.RetryCount);
        Assert.Equal(shouldUseRetry ? retryTranscript : firstTranscript, session.LastTranscript);
        if (expectedIntent == "robot_beatbox")
            Assert.Equal(shouldUseRetry, session.LastIntent == expectedIntent);
        if (!shouldUseRetry) return;

        Assert.Equal(expectedIntent, session.LastIntent);
        Assert.Contains(replies, reply => ReadReplyType(reply) == "SKILL_ACTION");
    }

    [Fact]
    public async Task BufferedHotphraseOggAudio_ContinuousStreamEarlyProbesBeforeHardTimeout()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("Hey Jibo, what's your cloud version?")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-continuous-probe-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-continuous-probe","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        foreach (var frame in new[]
                 {
                     BuildOggFrame(0x02, "OpusHead"),
                     BuildOggFrame(0x00, "OpusTags"),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00),
                     BuildOggFrame(0x00)
                 })
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-continuous-probe-token",
                Binary = frame
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-continuous-probe-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(3100);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow;

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-continuous-probe-token",
            Binary = BuildOggFrame(0x04)
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));
        Assert.Equal("cloud_version", session.LastIntent);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
    }

    [Theory]
    [InlineData("Thank you.")]
    [InlineData("to my sources, maybe ask me again in a little while.")]
    [InlineData("I don't know where it's, did you check under the bed?")]
    [InlineData("if I was just about to make a pizza.")]
    public async Task BufferedHotphraseAudio_NonCommandRobotAudioClosesAsNoInput(string transcript)
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy(transcript)
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-non-command-audio-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-non-command-audio","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        for (var index = 0; index < 4; index += 1)
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-non-command-audio-token",
                Binary = new byte[3000]
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-non-command-audio-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-non-command-audio-token",
            Binary = new byte[3000]
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.DoesNotContain(replies, reply => string.Equals(ReadReplyType(reply), "SKILL_ACTION",
            StringComparison.Ordinal));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal(string.Empty,
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Null(session.LastIntent);
        Assert.Equal("no-input", session.LastListenType);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
    }

    [Theory]
    [InlineData("Hey, G-Bell.")]
    [InlineData("Hey, Jim.")]
    public async Task BufferedHotphraseAudio_MisheardWakeOnlyDoesNotRouteAsHello(string transcript)
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy(transcript)
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-misheard-wake-only-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-misheard-wake-only","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        for (var index = 0; index < 4; index += 1)
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-misheard-wake-only-token",
                Binary = new byte[3000]
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-misheard-wake-only-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(4);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-misheard-wake-only-token",
            Binary = new byte[3000]
        });

        Assert.Empty(replies);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(1, session.TurnState.FinalizeAttemptCount);
        Assert.Null(session.LastIntent);
        Assert.Null(session.LastTranscript);
    }

    [Fact]
    public async Task BufferedHotphraseAudio_EmbeddedGBongStopRoutesAsStop()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy(
                "it's the definition again long out order is complete hey g bong stop")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-gbong-stop-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-gbong-stop","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        for (var index = 0; index < 4; index += 1)
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-gbong-stop-token",
                Binary = new byte[3000]
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-gbong-stop-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-gbong-stop-token",
            Binary = new byte[3000]
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("stop",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("stop", session.LastIntent);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
    }

    [Fact]
    public async Task BufferedHotphraseAudio_StripsPriorRobotSpeechBeforeEmbeddedWakePhraseCommand()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("first 1.0.20 Hey Geebo, what time is it?")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-self-audio-command-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-self-audio-command","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        for (var index = 0; index < 4; index += 1)
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-self-audio-command-token",
                Binary = new byte[3000]
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-self-audio-command-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-self-audio-command-token",
            Binary = new byte[3000]
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.DoesNotContain(replies, reply =>
            string.Equals(ReadReplyType(reply), "SKILL_REDIRECT", StringComparison.Ordinal));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal("what time is it",
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal("askForTime",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("@be/clock",
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("skill").GetString());
        Assert.Equal("what time is it", session.LastTranscript);
    }

    [Fact]
    public async Task BufferedHotphraseAudio_HotphraseOnlySttEventuallyClosesAsNoInput()
    {
        var stateStore = new InMemoryCloudStateStore();
        var service = CreateService(stateStore, sttStrategies:
        [
            new QueuedBufferedAudioSttStrategy("Hey, Gebo.")
        ]);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-only-noinput-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-only-noinput","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        for (var index = 0; index < 4; index += 1)
        {
            var interimReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-only-noinput-token",
                Binary = new byte[3000]
            });

            Assert.Empty(interimReplies);
        }

        var session = stateStore.FindSessionByToken("hub-hotphrase-only-noinput-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(10);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);
        session.TurnState.FinalizeAttemptCount = 3;

        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-only-noinput-token",
            Binary = new byte[3000]
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));
        Assert.DoesNotContain(replies, reply => string.Equals(ReadReplyType(reply), "SKILL_ACTION",
            StringComparison.Ordinal));
        Assert.Null(session.LastIntent);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
    }

    [Fact]
    public async Task BufferedHotphraseAudio_RepeatedMissingTranscriptClosesAsNoInputWithoutNimbusFallback()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-no-input-token",
            Text =
                """{"type":"LISTEN","transID":"trans-hotphrase-no-input","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-no-input-token",
            Text = """{"type":"CONTEXT","transID":"trans-hotphrase-no-input","data":{"topic":"conversation"}}"""
        });

        for (var index = 0; index < 4; index += 1)
        {
            var interimReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = "hub-hotphrase-no-input-token",
                Binary = new byte[3000]
            });

            Assert.Empty(interimReplies);
        }

        var session = _store.FindSessionByToken("hub-hotphrase-no-input-token");
        Assert.NotNull(session);
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(5);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(600);
        session.TurnState.FinalizeAttemptCount = 1;

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-hotphrase-no-input-token",
            Binary = new byte[3000]
        });

        Assert.Equal(2, replies.Count);
        Assert.Equal("LISTEN", ReadReplyType(replies[0]));
        Assert.Equal("EOS", ReadReplyType(replies[1]));

        using var listenPayload = JsonDocument.Parse(replies[0].Text!);
        Assert.Equal(string.Empty,
            listenPayload.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal(string.Empty,
            listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.False(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
        Assert.Equal(0, session.TurnState.BufferedAudioChunkCount);
    }

    [Fact]
    public async Task ClientAsrJokeFlow_MatchesNodePayloadShapeForEosAndSkillAction()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-client-asr-joke-token",
            Text = """{"type":"LISTEN","transID":"trans-joke-shape","data":{"rules":["wake-word"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-client-asr-joke-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-joke-shape","data":{"text":"tell me a joke"}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal(75, replies[2].DelayMs);

        using var eosPayload = JsonDocument.Parse(replies[1].Text!);
        Assert.Equal("EOS", eosPayload.RootElement.GetProperty("type").GetString());
        Assert.Equal("trans-joke-shape", eosPayload.RootElement.GetProperty("transID").GetString());
        Assert.True(eosPayload.RootElement.TryGetProperty("ts", out _));
        Assert.StartsWith("mid-", eosPayload.RootElement.GetProperty("msgID").GetString());
        Assert.Empty(eosPayload.RootElement.GetProperty("data").EnumerateObject());

        using var skillPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.Equal("SKILL_ACTION", skillPayload.RootElement.GetProperty("type").GetString());
        Assert.Equal("trans-joke-shape", skillPayload.RootElement.GetProperty("transID").GetString());
        Assert.StartsWith("mid-", skillPayload.RootElement.GetProperty("msgID").GetString());
        Assert.Equal("@be/joke",
            skillPayload.RootElement.GetProperty("data").GetProperty("skill").GetProperty("id").GetString());

        var play = skillPayload.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp")
            .GetProperty("config")
            .GetProperty("play");
        var esml = System.Xml.Linq.XElement.Parse(play.GetProperty("esml").GetString()!);
        Assert.NotEmpty(esml.Descendants("break"));
        Assert.NotEmpty(esml.Descendants("anim"));

        var meta = play.GetProperty("meta");
        Assert.Equal("RUNTIME_PROMPT", meta.GetProperty("prompt_id").GetString());
        Assert.Equal("AN", meta.GetProperty("prompt_sub_category").GetString());
        Assert.Equal("runtime-joke", meta.GetProperty("mim_id").GetString());
        Assert.Equal("announcement", meta.GetProperty("mim_type").GetString());
        Assert.False(meta.TryGetProperty("intent", out _));
        Assert.False(meta.TryGetProperty("transcript", out _));
    }

    [Fact]
    public async Task ClientAsrDanceFlow_EmitsAnimatedSkillAction()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-client-asr-dance-token",
            Text = """{"type":"LISTEN","transID":"trans-dance-shape","data":{"rules":["wake-word"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-client-asr-dance-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-dance-shape","data":{"text":"do a dance"}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var skillPayload = JsonDocument.Parse(replies[2].Text!);
        var esml = skillPayload.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp")
            .GetProperty("config")
            .GetProperty("play")
            .GetProperty("esml")
            .GetString();

        var animation = Assert.Single(ParseStockAnimationEsml(esml!).Descendants("anim"));
        Assert.Equal("dance", (string?)animation.Attribute("cat"));
        Assert.Equal("&(music),!(beat-box,house,short)", (string?)animation.Attribute("filter"));
        Assert.Equal("chitchat-skill",
            skillPayload.RootElement.GetProperty("data").GetProperty("skill").GetProperty("id").GetString());
    }

    [Fact]
    public async Task ClientAsrMakePizzaFlow_UsesLegacyPizzaMimAndAnimation()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-client-asr-pizza-token",
            Text = """{"type":"LISTEN","transID":"trans-pizza-shape","data":{"rules":["wake-word"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-client-asr-pizza-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-pizza-shape","data":{"text":"make a pizza"}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var skillPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.Equal("chitchat-skill",
            skillPayload.RootElement.GetProperty("data").GetProperty("skill").GetProperty("id").GetString());

        var play = skillPayload.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp")
            .GetProperty("config")
            .GetProperty("play");

        var esml = play.GetProperty("esml").GetString();
        Assert.Contains("pizza-making", esml, StringComparison.Ordinal);

        var meta = play.GetProperty("meta");
        Assert.Equal("RA_JBO_MakePizza", meta.GetProperty("mim_id").GetString());
        Assert.Equal("announcement", meta.GetProperty("mim_type").GetString());
        Assert.StartsWith("RA_JBO_ShowPizzaMaking_AN_", meta.GetProperty("prompt_id").GetString(),
            StringComparison.Ordinal);
        Assert.Equal("AN", meta.GetProperty("prompt_sub_category").GetString());
    }

    [Fact]
    public async Task ClientAsrOrderAPizzaFlow_UsesLegacyOrderPizzaMim()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-client-asr-order-pizza-token",
            Text = """{"type":"LISTEN","transID":"trans-order-pizza-shape","data":{"rules":["wake-word"]}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-client-asr-order-pizza-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-order-pizza-shape","data":{"text":"order a pizza"}}"""
        });

        Assert.Equal(3, replies.Count);
        Assert.Equal("SKILL_ACTION", ReadReplyType(replies[2]));

        using var skillPayload = JsonDocument.Parse(replies[2].Text!);
        Assert.Equal("chitchat-skill",
            skillPayload.RootElement.GetProperty("data").GetProperty("skill").GetProperty("id").GetString());

        var play = skillPayload.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp")
            .GetProperty("config")
            .GetProperty("play");

        Assert.Contains("I can't do that yet", play.GetProperty("esml").GetString(), StringComparison.Ordinal);

        var meta = play.GetProperty("meta");
        Assert.Equal("RA_JBO_OrderPizza", meta.GetProperty("mim_id").GetString());
        Assert.Equal("announcement", meta.GetProperty("mim_type").GetString());
        Assert.Equal("RA_JBO_OrderPizza_AN_01", meta.GetProperty("prompt_id").GetString());
        Assert.Equal("AN", meta.GetProperty("prompt_sub_category").GetString());
    }

    [Fact]
    public async Task ClientAsrPersonalMemory_BirthdayIsScopedPerDeviceTenant()
    {
        var tokenA = _store.IssueRobotToken("tenant-device-a");
        var tokenB = _store.IssueRobotToken("tenant-device-b");

        var setReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = tokenA,
            Text = """{"type":"CLIENT_ASR","transID":"trans-memory-set","data":{"text":"my birthday is april 12"}}"""
        });

        Assert.Equal(3, setReplies.Count);
        using (var setListenPayload = JsonDocument.Parse(setReplies[0].Text!))
        {
            Assert.Equal("memory_set_birthday",
                setListenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        }

        var sameTenantRecallReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = tokenA,
            Text = """{"type":"CLIENT_ASR","transID":"trans-memory-recall-a","data":{"text":"what is my birthday"}}"""
        });

        Assert.Equal(3, sameTenantRecallReplies.Count);
        using (var skillPayload = JsonDocument.Parse(sameTenantRecallReplies[2].Text!))
        {
            var esml = skillPayload.RootElement
                .GetProperty("data")
                .GetProperty("action")
                .GetProperty("config")
                .GetProperty("jcp")
                .GetProperty("config")
                .GetProperty("play")
                .GetProperty("esml")
                .GetString();
            Assert.Contains("You told me your birthday is april 12", esml, StringComparison.OrdinalIgnoreCase);
        }

        var otherTenantRecallReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = tokenB,
            Text = """{"type":"CLIENT_ASR","transID":"trans-memory-recall-b","data":{"text":"what is my birthday"}}"""
        });

        Assert.Equal(3, otherTenantRecallReplies.Count);
        using var otherSkillPayload = JsonDocument.Parse(otherTenantRecallReplies[2].Text!);
        var otherEsml = otherSkillPayload.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp")
            .GetProperty("config")
            .GetProperty("play")
            .GetProperty("esml")
            .GetString();
        Assert.Contains("I do not know your birthday yet", otherEsml, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("yes", "proactive_pizza_fact", true)]
    [InlineData("Share it and tell me a riddle", "compound_pegasus_quips", true)]
    [InlineData("Yes please and tell me a riddle", "compound_pegasus_quips", true)]
    [InlineData("No thanks and tell me a riddle", "compound_pegasus_quips", false)]
    public async Task ClientAsrSurpriseOffer_ResolvesPendingOfferAndClosesIt(string reply, string expectedIntent, bool acceptsOffer)
    {
        var token = _store.IssueRobotToken("proactivity-device-a");

        var offerReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"trans-proactive-offer","data":{"text":"surprise me"}}"""
        });

        Assert.Equal(3, offerReplies.Count);
        using (var offerListenPayload = JsonDocument.Parse(offerReplies[0].Text!))
        {
            Assert.Equal("proactive_offer_pizza_fact",
                offerListenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent")
                    .GetString());
            Assert.Equal("surprises-date/offer_date_fact",
                offerListenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules")[0]
                    .GetString());
            Assert.Equal("surprises-date/offer_date_fact",
                offerListenPayload.RootElement.GetProperty("data").GetProperty("match").GetProperty("rule")
                    .GetString());
        }

        using (var offerSkillPayload = JsonDocument.Parse(offerReplies[2].Text!))
        {
            var jcpConfig = offerSkillPayload.RootElement
                .GetProperty("data")
                .GetProperty("action")
                .GetProperty("config")
                .GetProperty("jcp")
                .GetProperty("config");
            Assert.Equal("Q",
                jcpConfig.GetProperty("play").GetProperty("meta").GetProperty("prompt_sub_category").GetString());
            Assert.Equal("question",
                jcpConfig.GetProperty("play").GetProperty("meta").GetProperty("mim_type").GetString());
            Assert.Equal("LISTEN", jcpConfig.GetProperty("listen").GetProperty("type").GetString());
            Assert.Equal("surprises-date/offer_date_fact",
                jcpConfig.GetProperty("listen").GetProperty("contexts")[0].GetString());
        }

        var session = _store.FindSessionByToken(token);
        Assert.NotNull(session);
        Assert.True(session.Metadata.TryGetValue("pendingProactivityOffer", out var pendingOffer));
        Assert.Equal("pizza_fact", pendingOffer?.ToString());

        var followUpReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = JsonSerializer.Serialize(new
            {
                type = "CLIENT_ASR", transID = "trans-proactive-offer-response", data = new { text = reply }
            })
        });

        Assert.Equal(3, followUpReplies.Count);
        using (var followUpListenPayload = JsonDocument.Parse(followUpReplies[0].Text!))
        {
            Assert.Equal(expectedIntent,
                followUpListenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent")
                    .GetString());
        }

        var followUpSkill = Assert.Single(followUpReplies, item => ReadReplyType(item) == "SKILL_ACTION");
        using (var followUpSkillPayload = JsonDocument.Parse(followUpSkill.Text!))
        {
            var esml = followUpSkillPayload.RootElement.GetProperty("data").GetProperty("action").GetProperty("config")
                .GetProperty("jcp").GetProperty("config").GetProperty("play").GetProperty("esml").GetString();
            if (acceptsOffer)
                Assert.Contains("100 acres of pizza", esml);
            else
                Assert.DoesNotContain("100 acres of pizza", esml);

            if (expectedIntent == "compound_pegasus_quips")
            {
                var playback = XElement.Parse(esml!);
                var riddle = await AssertCatalogRiddleAsync(playback);
                Assert.EndsWith(riddle.Value, playback.Value, StringComparison.Ordinal);
                var offerReply = playback.Value[..^riddle.Value.Length].TrimEnd();
                Assert.EndsWith(acceptsOffer ? "That's a lot of pizza." : "We can save the pizza fact for another time.",
                    offerReply, StringComparison.Ordinal);
            }
        }

        session = _store.FindSessionByToken(token);
        Assert.NotNull(session);
        Assert.False(session.Metadata.ContainsKey("pendingProactivityOffer"));
    }

    [Fact]
    public async Task ClientAsr_BackToBackSurpriseAnnouncements_CloseEachTurn()
    {
        var store = new InMemoryCloudStateStore();
        var service = CreateService(store, randomizer: new FirstItemRandomizer());
        var token = store.IssueRobotToken("back-to-back-surprise-device");

        foreach (var transId in new[] { "trans-surprise-first", "trans-surprise-second" })
        {
            var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = token,
                Text = JsonSerializer.Serialize(new
                {
                    type = "CLIENT_ASR",
                    transID = transId,
                    data = new { text = "surprise me" }
                })
            });

            Assert.Equal(3, replies.Count);
            using var listenPayload = JsonDocument.Parse(replies[0].Text!);
            Assert.Equal("proactive_fun_fact",
                listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());

            var session = store.FindSessionByToken(token);
            Assert.NotNull(session);
            Assert.False(session.FollowUpOpen);
            Assert.Null(session.FollowUpExpiresUtc);
        }
    }

    [Fact]
    public async Task ClientAsr_BackToBackSurpriseHotphraseListens_AcceptNewTransaction()
    {
        var store = new InMemoryCloudStateStore();
        var service = CreateService(store, randomizer: new FirstItemRandomizer());
        var token = store.IssueRobotToken("back-to-back-hotphrase-surprise-device");

        foreach (var transId in new[] { "trans-surprise-hotphrase-first", "trans-surprise-hotphrase-second" })
        {
            var setupReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = token,
                Text = $"{{\"type\":\"LISTEN\",\"transID\":\"{transId}\",\"data\":{{\"hotphrase\":true,\"rules\":[\"launch\",\"globals/global_commands_launch\"]}}}}"
            });
            Assert.Empty(setupReplies);

            var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com",
                Path = "/listen",
                Kind = "neo-hub-listen",
                Token = token,
                Text = $"{{\"type\":\"CLIENT_ASR\",\"transID\":\"{transId}\",\"data\":{{\"text\":\"surprise me\"}}}}"
            });

            Assert.Equal(3, replies.Count);
            using var listenPayload = JsonDocument.Parse(replies[0].Text!);
            Assert.Equal("proactive_fun_fact",
                listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
            var session = store.FindSessionByToken(token);
            Assert.NotNull(session);
            Assert.False(session.FollowUpOpen);
            Assert.False(session.TurnState.AwaitingTurnCompletion);
            Assert.False(session.TurnState.SawListen);
        }
    }

    [Fact]
    public async Task ClientAsrSurpriseOffer_PersistsPendingOfferAndResolvesYesFollowUpWithTail()
    {
        var token = _store.IssueRobotToken("proactivity-device-a-tail");

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"trans-proactive-offer-tail","data":{"text":"surprise me"}}"""
        });

        var followUpReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-proactive-offer-tail-yes","data":{"text":"yes I want to"}}"""
        });

        Assert.Equal(3, followUpReplies.Count);
        using var followUpListenPayload = JsonDocument.Parse(followUpReplies[0].Text!);
        Assert.Equal("proactive_pizza_fact",
            followUpListenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());

        var session = _store.FindSessionByToken(token);
        Assert.NotNull(session);
        Assert.False(session.Metadata.ContainsKey("pendingProactivityOffer"));
    }

    [Fact]
    public async Task ClientAsrSurpriseOffer_PersistsPendingOfferAndResolvesNoFollowUp()
    {
        var token = _store.IssueRobotToken("proactivity-device-b");

        var offerReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"trans-proactive-offer-no","data":{"text":"surprise me"}}"""
        });

        Assert.Equal(3, offerReplies.Count);
        using (var offerListenPayload = JsonDocument.Parse(offerReplies[0].Text!))
        {
            Assert.Equal("proactive_offer_pizza_fact",
                offerListenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent")
                    .GetString());
            Assert.Equal("surprises-date/offer_date_fact",
                offerListenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("rules")[0]
                    .GetString());
        }

        var session = _store.FindSessionByToken(token);
        Assert.NotNull(session);
        Assert.True(session.Metadata.TryGetValue("pendingProactivityOffer", out var pendingOffer));
        Assert.Equal("pizza_fact", pendingOffer?.ToString());

        var followUpReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"trans-proactive-offer-no-followup","data":{"text":"no"}}"""
        });

        Assert.Equal(3, followUpReplies.Count);
        using (var followUpListenPayload = JsonDocument.Parse(followUpReplies[0].Text!))
        {
            Assert.Equal("proactive_offer_declined",
                followUpListenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent")
                    .GetString());
        }

        using (var followUpSkillPayload = JsonDocument.Parse(followUpReplies[2].Text!))
        {
            var esml = followUpSkillPayload.RootElement
                .GetProperty("data")
                .GetProperty("action")
                .GetProperty("config")
                .GetProperty("jcp")
                .GetProperty("config")
                .GetProperty("play")
                .GetProperty("esml")
                .GetString();
            Assert.Contains("No problem", esml, StringComparison.OrdinalIgnoreCase);
        }

        session = _store.FindSessionByToken(token);
        Assert.NotNull(session);
        Assert.False(session.Metadata.ContainsKey("pendingProactivityOffer"));
    }

    [Fact]
    public async Task ClientAsrSurpriseOffer_PersistsPendingOfferAndResolvesNoFollowUpWithTail()
    {
        var token = _store.IssueRobotToken("proactivity-device-b-tail");

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"trans-proactive-offer-no-tail","data":{"text":"surprise me"}}"""
        });

        var followUpReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-proactive-offer-no-tail-followup","data":{"text":"no I do not"}}"""
        });

        Assert.Equal(3, followUpReplies.Count);
        using var followUpListenPayload = JsonDocument.Parse(followUpReplies[0].Text!);
        Assert.Equal("proactive_offer_declined",
            followUpListenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());

        var session = _store.FindSessionByToken(token);
        Assert.NotNull(session);
        Assert.False(session.Metadata.ContainsKey("pendingProactivityOffer"));
    }

    [Fact]
    public async Task TriggerPresence_WithIdentity_EmitsProactiveGreetingAndPersistsGreetingMetadata()
    {
        var token = _store.IssueRobotToken("trigger-greeting-device-a");

        var listenSetupReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text =
                """{"type":"LISTEN","transID":"trans-greeting-trigger","data":{"rules":["launch","globals/global_commands_launch"],"mode":"CLIENT_NLU"}}"""
        });
        Assert.Empty(listenSetupReplies);

        var contextReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text =
                """{"type":"CONTEXT","transID":"trans-greeting-trigger","data":{"runtime":{"perception":{"speaker":"person-1","peoplePresent":[{"id":"person-1"}]},"loop":{"users":[{"id":"person-1","firstName":"jake"}]}}}}"""
        });
        Assert.Empty(contextReplies);

        var triggerReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text =
                """{"type":"TRIGGER","transID":"trans-greeting-trigger","data":{"triggerSource":"PRESENCE","triggerData":{"looperID":"person-1"}}}"""
        });

        Assert.Equal(3, triggerReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(triggerReplies[0]));
        Assert.Equal("EOS", ReadReplyType(triggerReplies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(triggerReplies[2]));

        using (var listenPayload = JsonDocument.Parse(triggerReplies[0].Text!))
        {
            Assert.Equal("proactive_greeting",
                listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        }

        using (var skillPayload = JsonDocument.Parse(triggerReplies[2].Text!))
        {
            var esml = skillPayload.RootElement
                .GetProperty("data")
                .GetProperty("action")
                .GetProperty("config")
                .GetProperty("jcp")
                .GetProperty("config")
                .GetProperty("play")
                .GetProperty("esml")
                .GetString();
            Assert.Contains("Jake", esml, StringComparison.Ordinal);
        }

        var session = _store.FindSessionByToken(token);
        Assert.NotNull(session);
        Assert.False(session.FollowUpOpen);
        Assert.True(session.Metadata.TryGetValue("greetingsRoute", out var route));
        Assert.Equal("ProactiveGreeting", route?.ToString());
        Assert.True(session.Metadata.TryGetValue("greetingsSpeaker", out var speaker));
        Assert.Equal("person-1", speaker?.ToString());
        Assert.True(session.Metadata.TryGetValue("greetingsLastProactiveUtc", out var lastUtc));
        Assert.True(DateTimeOffset.TryParse(lastUtc?.ToString(), out _));
    }

    [Fact]
    public async Task TriggerSurprise_IsIgnoredWithoutLeavingMicOpen()
    {
        var token = _store.IssueRobotToken("trigger-greeting-device-b");

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text =
                """{"type":"LISTEN","transID":"trans-greeting-trigger-ignore","data":{"rules":["launch"],"mode":"CLIENT_NLU"}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text =
                """{"type":"CONTEXT","transID":"trans-greeting-trigger-ignore","data":{"runtime":{"perception":{"speaker":"person-1"},"loop":{"users":[{"id":"person-1","firstName":"jake"}]}}}}"""
        });

        var triggerReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text =
                """{"type":"TRIGGER","transID":"trans-greeting-trigger-ignore","data":{"triggerSource":"SURPRISE","triggerData":{"looperID":"person-1"}}}"""
        });

        Assert.Equal(3, triggerReplies.Count);
        Assert.Equal("LISTEN", ReadReplyType(triggerReplies[0]));
        Assert.Equal("EOS", ReadReplyType(triggerReplies[1]));
        Assert.Equal("SKILL_ACTION", ReadReplyType(triggerReplies[2]));

        using (var listenPayload = JsonDocument.Parse(triggerReplies[0].Text!))
        {
            Assert.Equal("trigger_ignored",
                listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        }

        var session = _store.FindSessionByToken(token);
        Assert.NotNull(session);
        Assert.False(session.FollowUpOpen);
        Assert.False(session.Metadata.ContainsKey("greetingsLastProactiveUtc"));
    }

    [Fact]
    public async Task ProactiveTrigger_WaitsForContext_AndEmitsFinalNoActionWithoutListenFrames()
    {
        var token = _store.IssueHubToken("proactive-contract-device-a");
        const string connectionId = "proactive-contract-connection-a";

        var triggerReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            ConnectionId = connectionId,
            HostName = "neo-hub.jibo.com",
            Path = "/v1/proactive",
            Kind = "neo-hub-proactive",
            Token = token,
            Text =
                """{"type":"TRIGGER","transID":"trans-proactive-contract-a","data":{"triggerSource":"SURPRISE","triggerData":{"looperID":"person-1"}}}"""
        });

        Assert.Empty(triggerReplies);

        var contextReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            ConnectionId = connectionId,
            HostName = "neo-hub.jibo.com",
            Path = "/v1/proactive",
            Kind = "neo-hub-proactive",
            Token = token,
            Text =
                """{"type":"CONTEXT","transID":"trans-proactive-contract-a","data":{"runtime":{"perception":{"speaker":"person-1"},"loop":{"users":[{"id":"person-2","firstName":"jake"}]}}}}"""
        });

        var reply = Assert.Single(contextReplies);
        Assert.Equal("PROACTIVE", ReadReplyType(reply));
        Assert.DoesNotContain(contextReplies, candidate => ReadReplyType(candidate) is "LISTEN" or "EOS");
        using var payload = JsonDocument.Parse(reply.Text!);
        Assert.True(payload.RootElement.GetProperty("final").GetBoolean());
        Assert.Empty(payload.RootElement.GetProperty("data").EnumerateObject());
    }

    [Fact]
    public async Task ProactiveContext_ReinheritsDurableObservedIdentityBinding()
    {
        _store.UpsertDevice(new DeviceRegistration
        {
            DeviceId = "proactive-observed-runtime", RobotId = "robot-proactive-observed-runtime",
            FriendlyName = "OpenJibo Registered Robot"
        });
        var target = _store.UpsertDevice(new DeviceRegistration
        {
            DeviceId = "proactive-canonical", RobotId = "robot-proactive-canonical",
            FriendlyName = "Proactive Canonical"
        });
        var seed = _store.OpenSession("neo-hub-listen", "proactive-observed-runtime",
            "seed-proactive-binding", "neo-hub.jibo.com", "/v1/listen");
        Assert.True(_store.BindSessionToDevice(seed.SessionId, target.DeviceId));

        const string connectionId = "proactive-identity-reconnect";
        const string token = "proactive-identity-reconnect-token";
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            ConnectionId = connectionId,
            HostName = "neo-hub.jibo.com",
            Path = "/v1/proactive",
            Kind = "neo-hub-proactive",
            Token = token,
            Text = """{"type":"TRIGGER","transID":"trans-proactive-identity","data":{"triggerSource":"SURPRISE"}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            ConnectionId = connectionId,
            HostName = "neo-hub.jibo.com",
            Path = "/v1/proactive",
            Kind = "neo-hub-proactive",
            Token = token,
            Text = """{"type":"CONTEXT","transID":"trans-proactive-identity","data":{"runtime":{"loop":{"jibo":{"id":"proactive-observed-runtime"},"users":[]}}}}"""
        });

        var reconnect = Assert.IsType<CloudSession>(_store.FindActiveSessionByToken(token));
        Assert.Equal("proactive-observed-runtime", reconnect.DeviceId);
        Assert.Equal(target.DeviceId, reconnect.Metadata["registeredDeviceId"]?.ToString());
    }

    [Theory]
    [InlineData("PRESENCE", false)]
    [InlineData("NEW_ARRIVAL", false)]
    [InlineData("SURPRISE", true)]
    public async Task ProactiveKnownPerson_EmitsMatchThenSkillActionWithoutListenFrames(
        string triggerSource, bool skipSurprises)
    {
        var token = _store.IssueHubToken("proactive-contract-device-b");
        const string connectionId = "proactive-contract-connection-b";

        var triggerReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            ConnectionId = connectionId,
            HostName = "neo-hub.jibo.com",
            Path = "/v1/proactive",
            Kind = "neo-hub-proactive",
            Token = token,
            Text = JsonSerializer.Serialize(new
            {
                type = "TRIGGER",
                transID = "trans-proactive-contract-b",
                data = new { triggerSource, triggerData = new { looperID = "person-1" } }
            })
        });
        Assert.Empty(triggerReplies);

        var contextReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            ConnectionId = connectionId,
            HostName = "neo-hub.jibo.com",
            Path = "/v1/proactive",
            Kind = "neo-hub-proactive",
            Token = token,
            Text =
                """{"type":"CONTEXT","transID":"trans-proactive-contract-b","data":{"runtime":{"perception":{"speaker":"person-1","peoplePresent":[{"id":"person-1"}]},"loop":{"users":[{"id":"person-1","firstName":"jake"}]}}}}"""
        });

        Assert.NotEmpty(contextReplies);
        Assert.Equal("PROACTIVE", ReadReplyType(contextReplies[0]));
        Assert.DoesNotContain(contextReplies, candidate => ReadReplyType(candidate) is "LISTEN" or "EOS");
        Assert.Contains(contextReplies, candidate => ReadReplyType(candidate) == "SKILL_ACTION");
        using var payload = JsonDocument.Parse(contextReplies[0].Text!);
        Assert.False(payload.RootElement.GetProperty("final").GetBoolean());
        Assert.True(payload.RootElement.GetProperty("data").TryGetProperty("match", out var match));
        Assert.Equal(skipSurprises, match.GetProperty("skipSurprises").GetBoolean());
        if (skipSurprises)
        {
            var session = Assert.IsType<CloudSession>(_store.FindActiveSessionByToken(token));
            Assert.Contains(session.LastIntent, new[] { "proactive_fun_fact", "proactive_joke" });
            Assert.False(session.FollowUpOpen);
        }
    }

    [Theory]
    [InlineData(null, "Good morning, Jake", "proactive_greeting")]
    [InlineData("what time is it", "Hello, Jake", "proactive_greeting")]
    [InlineData("my birthday is March 14", "Happy birthday, Jake", "proactive_birthday_greeting")]
    public async Task ProactiveArrival_RecordsGreetingInLinkedRobotLoopInsteadOfBootstrapLoop(
        string? earlierTranscript, string greetingText, string greetingIntent)
    {
        const string runtimeId = "arrival-runtime";
        const string deviceId = "arrival-device";
        const string robotId = "robot-arrival-device";
        const string connectionId = "arrival-connection";
        _store.UpsertDevice(new DeviceRegistration { DeviceId = runtimeId, RobotId = runtimeId });
        _store.UpsertDevice(new DeviceRegistration { DeviceId = deviceId, RobotId = robotId });
        var loop = _store.AddLoop("Arrival household", _store.GetAccount().AccountId, robotId, robotId);
        _store.SyncPeopleFromLoopUsers(loop.LoopId, robotId,
            [new LoopUserSnapshot("arrival-person", FirstName: "Jake")]);
        var token = _store.IssueHubToken(runtimeId);
        var session = _store.OpenSession("neo-hub-proactive", runtimeId, token, "neo-hub.jibo.com", "/v1/proactive");
        Assert.True(_store.BindSessionToDevice(session.SessionId, deviceId));
        session.Metadata["loopId"] = "openjibo-default-loop";

        var cache = new JiboExperienceContentCache(new InMemoryJiboExperienceContentRepository());
        var broker = new DemoConversationBroker(new JiboInteractionService(cache,
            new LastItemRandomizer(), new InMemoryPersonalMemoryStore(), cloudStateStore: _store));
        var finalizer = new WebSocketTurnFinalizationService(broker,
            new DefaultSttStrategySelector([]), new NullTurnTelemetrySink(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WebSocketTurnFinalizationService>.Instance,
            cloudStateStore: _store);
        var service = new JiboWebSocketService(_store, new NullWebSocketTelemetrySink(), finalizer);

        if (earlierTranscript is not null)
        {
            var listenToken = _store.IssueHubToken(runtimeId);
            var listen = _store.OpenSession("neo-hub-listen", runtimeId, listenToken, "neo-hub.jibo.com", "/v1/listen");
            Assert.True(_store.BindSessionToDevice(listen.SessionId, deviceId));
            await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                ConnectionId = "morning-listen", HostName = "neo-hub.jibo.com", Path = "/v1/listen",
                Kind = "neo-hub-listen", Token = listenToken,
                Text = """{"type":"CONTEXT","transID":"morning-interaction","data":{"runtime":{"location":{"iso":"2026-03-14T08:00:00-05:00"},"loop":{"jibo":{"id":"arrival-runtime"},"users":[{"id":"arrival-person","firstName":"Jake"}]},"perception":{"speaker":"arrival-person"}}}}"""
            });
            var earlierReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                ConnectionId = "morning-listen", HostName = "neo-hub.jibo.com", Path = "/v1/listen",
                Kind = "neo-hub-listen", Token = listenToken,
                Text = JsonSerializer.Serialize(new
                {
                    type = "CLIENT_ASR", transID = "morning-interaction", data = new { text = earlierTranscript }
                })
            });
            Assert.NotEmpty(earlierReplies);
            var interaction = Assert.Single(_store.GetGreetingPresences(loop.LoopId));
            Assert.Null(interaction.LastGreetedUtc);
            Assert.Equal(new DateTimeOffset(2026, 3, 14, 13, 0, 0, TimeSpan.Zero), interaction.LastSeenUtc);
        }

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            ConnectionId = connectionId,
            HostName = "neo-hub.jibo.com", Path = "/v1/proactive", Kind = "neo-hub-proactive", Token = token,
            Text = """{"type":"TRIGGER","transID":"arrival-test","data":{"triggerSource":"NEW_ARRIVAL","triggerData":{"looperID":"arrival-person"}}}"""
        });
        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            ConnectionId = connectionId,
            HostName = "neo-hub.jibo.com", Path = "/v1/proactive", Kind = "neo-hub-proactive", Token = token,
            Text = """{"type":"CONTEXT","transID":"arrival-test","data":{"runtime":{"location":{"iso":"2026-03-14T09:00:00-05:00"},"loop":{"jibo":{"id":"arrival-runtime"},"users":[{"id":"arrival-person","firstName":"Jake"}]},"perception":{"peoplePresent":[{"id":"arrival-person"}]}}}}"""
        });

        var greetingReply = Assert.Single(replies, reply => ReadReplyType(reply) == "SKILL_ACTION");
        Assert.Contains(greetingText, greetingReply.Text);
        var greeting = Assert.Single(_store.GetGreetingPresences(loop.LoopId));
        Assert.Equal("arrival-person", greeting.PersonId);
        Assert.Equal(greetingIntent, greeting.LastGreetingIntent);
        Assert.Empty(_store.GetGreetingPresences("openjibo-default-loop"));
    }

    [Fact]
    public async Task WhoAmI_DoesNotLeaveFollowUpOpen()
    {
        var token = _store.IssueRobotToken("identity-close-token");

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = """{"type":"LISTEN","transID":"trans-identity-close","data":{"rules":["launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text =
                """{"type":"CONTEXT","transID":"trans-identity-close","data":{"runtime":{"perception":{"speaker":"person-1"},"loop":{"users":[{"id":"person-1","firstName":"erin"}]}}}}"""
        });

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"trans-identity-close","data":{"text":"who am i"}}"""
        });

        Assert.Equal(3, replies.Count);
        using (var listenPayload = JsonDocument.Parse(replies[0].Text!))
        {
            Assert.Equal("memory_get_name",
                listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        }

        var session = _store.FindSessionByToken(token);
        Assert.NotNull(session);
        Assert.False(session.FollowUpOpen);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
    }

    [Fact]
    public async Task ClientAsrPersonalReport_OptInYesWithSharedYesNoListen_ContinuesStateMachine()
    {
        const string stateKey = "personalReportState";
        var token = _store.IssueRobotToken("personal-report-yesno-device");

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"trans-pr-yesno-start","data":{"text":"personal report"}}"""
        });

        var session = _store.FindSessionByToken(token);
        Assert.NotNull(session);
        Assert.Equal("awaiting_opt_in", session.Metadata[stateKey]?.ToString());

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text =
                """{"type":"LISTEN","transID":"trans-pr-yesno-listen","data":{"rules":["shared/yes_no","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"],"asr":{"hints":["$YESNO"]}}}"""
        });

        session = _store.FindSessionByToken(token);
        Assert.NotNull(session);
        Assert.Equal("awaiting_opt_in", session.Metadata[stateKey]?.ToString());

        var optInReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"trans-pr-yesno-listen","data":{"text":"yes"}}"""
        });

        Assert.Equal(3, optInReplies.Count);
        using (var optInListenPayload = JsonDocument.Parse(optInReplies[0].Text!))
        {
            Assert.Equal("personal_report_request_name",
                optInListenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent")
                    .GetString());
        }

        using (var optInSkillPayload = JsonDocument.Parse(optInReplies[2].Text!))
        {
            var play = optInSkillPayload.RootElement
                .GetProperty("data")
                .GetProperty("action")
                .GetProperty("config")
                .GetProperty("jcp")
                .GetProperty("config")
                .GetProperty("play");
            var esml = play.GetProperty("esml").GetString();
            Assert.DoesNotContain("Yes.", esml, StringComparison.Ordinal);
            Assert.Contains("Who is this?", esml, StringComparison.OrdinalIgnoreCase);
        }

        session = _store.FindSessionByToken(token);
        Assert.NotNull(session);
        Assert.Equal("awaiting_identity_name", session.Metadata[stateKey]?.ToString());
    }

    [Fact]
    public async Task ClientNluPersonalReport_OptInYesWithSharedYesNoListen_EmitsFollowUpSkillAction()
    {
        const string stateKey = "personalReportState";
        var token = _store.IssueRobotToken("personal-report-yesno-nlu-device");

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"trans-pr-nlu-start","data":{"text":"personal report"}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text =
                """{"type":"LISTEN","transID":"trans-pr-nlu-listen","data":{"rules":["shared/yes_no","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"],"asr":{"hints":["$YESNO"]}}}"""
        });

        var optInReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text =
                """{"type":"CLIENT_NLU","transID":"trans-pr-nlu-listen","data":{"intent":"yes","rules":["shared/yes_no"],"text":"yes"}}"""
        });

        Assert.True(optInReplies.Count >= 2, $"expected listen+eos(+skill), got {optInReplies.Count}");
        using (var optInListenPayload = JsonDocument.Parse(optInReplies[0].Text!))
        {
            Assert.Equal("personal_report_request_name",
                optInListenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent")
                    .GetString());
        }

        Assert.Equal(3, optInReplies.Count);
        using (var optInSkillPayload = JsonDocument.Parse(optInReplies[2].Text!))
        {
            Assert.Equal("SKILL_ACTION", optInSkillPayload.RootElement.GetProperty("type").GetString());
            var esml = optInSkillPayload.RootElement
                .GetProperty("data")
                .GetProperty("action")
                .GetProperty("config")
                .GetProperty("jcp")
                .GetProperty("config")
                .GetProperty("play")
                .GetProperty("esml")
                .GetString();
            Assert.Contains("Who is this?", esml, StringComparison.OrdinalIgnoreCase);
        }

        var session = _store.FindSessionByToken(token);
        Assert.NotNull(session);
        Assert.Equal("awaiting_identity_name", session.Metadata[stateKey]?.ToString());
    }

    [Fact]
    public async Task PathToken_PersonalReportOptInThenYesOnNewConnection_ContinuesStateMachine()
    {
        // Live robots on path-token mode open a fresh websocket for the constrained yes/no listen.
        // Dialog metadata must carry across connection-scoped sessions for the same robotID.
        const string stateKey = "personalReportState";
        const string robotId = "Ghost-Instance-Kitchen";

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            ConnectionId = "connection-personal-report-optin",
            HostName = "192.168.7.142",
            Path = "/v1/listen",
            Kind = "neo-hub-listen",
            Token = "v1/listen",
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-pr-path-start","data":{"text":"give me my personal report"}}"""
        });

        var optInSession = _store.FindSessionByToken("conn:connection-personal-report-optin");
        Assert.NotNull(optInSession);
        Assert.Equal("awaiting_opt_in", optInSession.Metadata[stateKey]?.ToString());

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            ConnectionId = "connection-personal-report-optin",
            HostName = "192.168.7.142",
            Path = "/v1/listen",
            Kind = "neo-hub-listen",
            Token = "v1/listen",
            Text =
                "{\"type\":\"CONTEXT\",\"transID\":\"trans-pr-path-start\",\"data\":{\"general\":{\"accountID\":\"acct-1\",\"robotID\":\"" +
                robotId + "\"}}}"
        });
        Assert.Equal(robotId, optInSession.DeviceId);

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            ConnectionId = "connection-personal-report-yesno",
            HostName = "192.168.7.142",
            Path = "/v1/listen",
            Kind = "neo-hub-listen",
            Token = "v1/listen",
            Text =
                "{\"type\":\"CONTEXT\",\"transID\":\"trans-pr-path-yes\",\"data\":{\"general\":{\"accountID\":\"acct-1\",\"robotID\":\"" +
                robotId + "\"}}}"
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            ConnectionId = "connection-personal-report-yesno",
            HostName = "192.168.7.142",
            Path = "/v1/listen",
            Kind = "neo-hub-listen",
            Token = "v1/listen",
            Text =
                """{"type":"LISTEN","transID":"trans-pr-path-yes","data":{"rules":["shared/yes_no","globals/gui_nav","globals/mim_repeat","globals/global_commands_launch"],"asr":{"hints":["$YESNO"]}}}"""
        });

        var yesSession = _store.FindSessionByToken("conn:connection-personal-report-yesno");
        Assert.NotNull(yesSession);
        Assert.NotSame(optInSession, yesSession);
        Assert.Equal(robotId, yesSession.DeviceId);
        Assert.Equal("awaiting_opt_in", yesSession.Metadata[stateKey]?.ToString());

        var yesReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            ConnectionId = "connection-personal-report-yesno",
            HostName = "192.168.7.142",
            Path = "/v1/listen",
            Kind = "neo-hub-listen",
            Token = "v1/listen",
            Text = """{"type":"CLIENT_ASR","transID":"trans-pr-path-yes","data":{"text":"Yes."}}"""
        });

        Assert.Equal(3, yesReplies.Count);
        using (var yesListenPayload = JsonDocument.Parse(yesReplies[0].Text!))
        {
            Assert.Equal("personal_report_request_name",
                yesListenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent")
                    .GetString());
        }

        using (var yesSkillPayload = JsonDocument.Parse(yesReplies[2].Text!))
        {
            var esml = yesSkillPayload.RootElement
                .GetProperty("data")
                .GetProperty("action")
                .GetProperty("config")
                .GetProperty("jcp")
                .GetProperty("config")
                .GetProperty("play")
                .GetProperty("esml")
                .GetString();
            Assert.Contains("Who is this?", esml, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(">Yes.<", esml, StringComparison.Ordinal);
        }

        yesSession = _store.FindSessionByToken("conn:connection-personal-report-yesno");
        Assert.NotNull(yesSession);
        Assert.Equal("awaiting_identity_name", yesSession.Metadata[stateKey]?.ToString());
    }

    [Theory]
    [InlineData("unknown", false)]
    [InlineData("known", false)]
    [InlineData(null, false)]
    [InlineData("unknown", true)]
    public async Task StandaloneReportSocket_DoesNotReuseThePreviousTurnsRecognizedSpeaker(
        string? nextTransaction, bool useApprovedLink)
    {
        var robot = _store.GetOrCreateDevice("report-fixture-robot", "1.9.2", "1.0.21");
        var loop = _store.AddLoop("Report test", _store.GetAccount().AccountId, robot.RobotId, robot.RobotId);
        var member = _store.AddLoopMember(loop.LoopId, null, null, "Casey", null, null, null, false, "member");
        _store.SetMemberEnrollment(loop.LoopId, member.Id, null, true);
        _store.UpsertCalendarEvent(new CalendarEventRecord
        {
            LoopId = loop.LoopId, MemberId = member.Id, Summary = "Private appointment",
            Date = DateOnly.FromDateTime(DateTime.UtcNow)
        });
        var issuedRobot = useApprovedLink
            ? _store.GetOrCreateDevice("observed-report-fixture-robot", "1.9.2", "1.0.21")
            : robot;
        if (useApprovedLink) Assert.True(_store.BindObservedIdentityToDevice(issuedRobot.DeviceId, robot.DeviceId));
        var (token, _) = PrivateReportTokenFixture.Issue(_store, robot.DeviceId, issuedRobot.DeviceId);
        var service = CreateService(_store,
            calendarReportProvider: new Jibo.Cloud.Infrastructure.Calendar.CloudStateCalendarReportProvider(_store),
            useCloudStateForInteraction: true);

        async Task<IReadOnlyList<WebSocketReply>> SendAsync(string type, string? transaction, object data)
        {
            return await service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                HostName = "neo-hub.jibo.com", Path = "/listen", Kind = "neo-hub-listen", Token = token,
                Text = JsonSerializer.Serialize(new { type, transID = transaction, data })
            });
        }

        await SendAsync("CONTEXT", "known", new
        {
            runtime = new
            {
                loop = new { jibo = new { id = robot.RobotId } },
                perception = new { speaker = member.Id },
                location = new { iso = DateTimeOffset.UtcNow.ToString("O") }
            }
        });
        var recognized = await SendAsync("CLIENT_NLU", "known", new { intent = "requestCalendar", text = "" });
        var unknown = await SendAsync("CLIENT_ASR", nextTransaction, new { text = "What's on my calendar?" });

        var allowed = Assert.Single(recognized, reply => ReadReplyType(reply) == "SKILL_ACTION");
        Assert.Contains("Private appointment", allowed.Text);
        if (nextTransaction == "known")
        {
            Assert.Empty(unknown);
        }
        else
        {
            var denied = Assert.Single(unknown, reply => ReadReplyType(reply) == "SKILL_ACTION");
            Assert.Contains("recognize who", denied.Text);
            Assert.DoesNotContain("Private appointment", denied.Text);
        }

        await SendAsync("CONTEXT", "pending-recognition", new
        {
            runtime = new { perception = new { speaker = member.Id }, location = new { timeZone = "UTC" } }
        });
        var uncorrelated = await SendAsync("CLIENT_NLU", null, new { intent = "requestCalendar", text = "" });
        var uncorrelatedReply = Assert.Single(uncorrelated, reply => ReadReplyType(reply) == "SKILL_ACTION");
        Assert.Contains("recognize who", uncorrelatedReply.Text);
        Assert.DoesNotContain("Private appointment", uncorrelatedReply.Text);
    }

    [Fact]
    public void ReportContext_ConcurrentReplacementKeepsPayloadAndTransactionTogether()
    {
        var state = new WebSocketTurnState();

        Parallel.For(0, 128, index =>
        {
            var id = $"transaction-{index}";
            state.ReplaceReportContext(id, id);
            var snapshot = state.CurrentReportContext;
            var transaction = snapshot.ConsumeTransactionId();
            if (transaction is not null)
                Assert.Equal(transaction, snapshot.Payload);
        });

        state.ReplaceReportContext("first", "speaker-one");
        var previous = state.CurrentReportContext;
        state.ReplaceReportContext("second", "speaker-two");
        Assert.Equal("first", previous.ConsumeTransactionId());
        Assert.Equal("second", state.CurrentReportContext.ConsumeTransactionId());
        Assert.Null(state.CurrentReportContext.ConsumeTransactionId());
    }

    [Theory]
    [InlineData("compound_pegasus_quips", "robot_explains_appointment_report", true)]
    [InlineData("compound_conversation", "robot_explains_commute_report", true)]
    [InlineData("compound_conversation", "calendar", true)]
    [InlineData("compound_pegasus_quips", "weather", false)]
    public void CompoundPlanRecognitionGuard_RecognizesPrivateComponents(string route, string component, bool isPrivate)
    {
        var plan = new ResponsePlan
        {
            IntentName = route,
            Actions =
            [
                new InvokeNativeSkillAction
                {
                    Payload = new Dictionary<string, object?> { ["component_intents"] = new[] { "joke", component } }
                }
            ]
        };

        Assert.Equal(isPrivate, WebSocketTurnFinalizationService.HasPrivateReport(plan));
    }

    [Theory]
    [InlineData("What's on my calendar?", "Private appointment", true, "matched", false, false, false)]
    [InlineData("How is my commute?", "37 minutes", false, "matched", false, false, false)]
    [InlineData("What's on my calendar?", "Private appointment", true, "missing", false, false, false)]
    [InlineData("What's on my calendar?", "Private appointment", true, "different", false, false, false)]
    [InlineData("What's on my calendar?", "Private appointment", true, "no-speaker-verifier", false, false, false)]
    [InlineData("What's on my calendar?", "Private appointment", true, "verifier-unavailable", false, false, false)]
    [InlineData("What's on my calendar?", "Private appointment", true, "matched", true, false, false)]
    [InlineData("What's on my calendar?", "Private appointment", true, "matched", false, true, false)]
    [InlineData("What's on my calendar?", "Private appointment", true, "matched", false, true, true)]
    public async Task StandaloneReportSocket_BufferedAudioRequiresCurrentRecognition(
        string transcript, string expected, bool isCalendar, string credentialScope, bool replaceContext, bool replaceDuringReport,
        bool replaceFromProactive)
    {
        var robot = _store.GetOrCreateDevice("buffered-report-fixture", "1.9.2", "1.0.21");
        var loop = _store.AddLoop("Buffered report fixture", _store.GetAccount().AccountId, robot.RobotId, robot.RobotId);
        var member = _store.AddLoopMember(loop.LoopId, null, null, "Casey", null, null, null, false, "member");
        _store.SetMemberEnrollment(loop.LoopId, member.Id, null, true);
        var token = credentialScope switch
        {
            "matched" or "no-speaker-verifier" or "verifier-unavailable" => PrivateReportTokenFixture.Issue(_store, robot.DeviceId).Token,
            "different" => PrivateReportTokenFixture.Issue(_store,
                _store.GetOrCreateDevice("different-credential-fixture", "1.9.2", "1.0.21").DeviceId,
                robot.DeviceId).Token,
            _ => _store.IssueHubToken(robot.DeviceId)
        };
        var lateSpeaker = _store.AddLoopMember(loop.LoopId, null, null, "Jamie", null, null, null, false, "member");
        _store.SetMemberEnrollment(loop.LoopId, lateSpeaker.Id, null, true);
        var stt = replaceContext ? new BlockingBufferedAudioSttStrategy(transcript) : null;
        var providerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProvider = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calendar = new Mock<ICalendarReportProvider>(MockBehavior.Strict);
        var commute = new Mock<ICommuteReportProvider>(MockBehavior.Strict);
        calendar.Setup(provider => provider.GetReportAsync(
                It.Is<TurnContext>(turn => (string?)turn.Attributes["personId"] == member.Id),
                It.IsAny<CancellationToken>()))
            .Returns(async (TurnContext _, CancellationToken cancellation) =>
            {
                if (replaceDuringReport)
                {
                    providerStarted.TrySetResult();
                    await releaseProvider.Task.WaitAsync(cancellation);
                }
                return new CalendarReportSnapshot(["Private appointment"], ["all day"], []);
            });
        commute.Setup(provider => provider.GetReportAsync(
                It.Is<TurnContext>(turn => (string?)turn.Attributes["personId"] == member.Id),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommuteReportSnapshot("work", "drive", 37));
        var service = CreateService(_store, calendarReportProvider: calendar.Object,
            commuteReportProvider: commute.Object, sttStrategies: stt is null ? null : [stt],
            useCloudStateForInteraction: true,
            verifyPrivateReportSpeaker: credentialScope != "no-speaker-verifier",
            privateReportVerifierUnavailable: credentialScope == "verifier-unavailable");
        const string connectionId = "buffered-report-test";

        Task<IReadOnlyList<WebSocketReply>> SendAsync(string? text = null, byte[]? bytes = null) =>
            service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                ConnectionId = connectionId, HostName = "neo-hub.jibo.com", Path = "/listen",
                Kind = "neo-hub-listen", Token = token, Text = text, Binary = bytes
            });

        async Task<IReadOnlyList<WebSocketReply>> SpeakAsync(string transaction, string speaker)
        {
            Assert.Empty(await SendAsync(JsonSerializer.Serialize(new
            {
                type = "LISTEN", transID = transaction, data = new { rules = new[] { "launch" } }
            })));
            Assert.Empty(await SendAsync(JsonSerializer.Serialize(new
            {
                type = "CONTEXT", transID = transaction,
                data = new
                {
                    audioTranscriptHint = transcript,
                    runtime = new { perception = new { speaker }, location = new { timeZone = "UTC" } }
                }
            })));
            Assert.Empty(await SendAsync(bytes: new byte[3000]));
            Assert.Empty(await SendAsync(bytes: new byte[3000]));
            var session = Assert.IsType<CloudSession>(_store.FindActiveSessionByToken(token));
            session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow.AddSeconds(-2);
            session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow.AddMilliseconds(-600);
            var pending = SendAsync(bytes: new byte[3000]);
            if (stt is not null && speaker == member.Id)
            {
                try
                {
                    await stt.Started.WaitAsync(TimeSpan.FromSeconds(5));
                    Assert.Empty(await SendAsync(JsonSerializer.Serialize(new
                    {
                        type = "CONTEXT", transID = transaction,
                        data = new { runtime = new { perception = new { speaker = lateSpeaker.Id } } }
                    })));
                }
                finally
                {
                    stt.Release();
                }
            }
            if (replaceDuringReport && speaker == member.Id)
            {
                try
                {
                    await providerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    var recognition = new { runtime = new { perception = new { speaker = lateSpeaker.Id } } };
                    if (replaceFromProactive)
                    {
                        Task<IReadOnlyList<WebSocketReply>> SendProactiveAsync(object frame) =>
                            service.HandleMessageAsync(new WebSocketMessageEnvelope
                            {
                                ConnectionId = "report-proactive-test", HostName = "neo-hub.jibo.com",
                                Path = "/v1/proactive", Kind = "neo-hub-proactive", Token = token,
                                Text = JsonSerializer.Serialize(frame)
                            });
                        Assert.Empty(await SendProactiveAsync(new
                        {
                            type = "TRIGGER", data = new { triggerSource = "SURPRISE" }
                        }));
                        Assert.Single(await SendProactiveAsync(new { type = "CONTEXT", data = recognition }));
                    }
                    else
                    {
                        Assert.Empty(await SendAsync(JsonSerializer.Serialize(new
                        {
                            type = "CONTEXT", transID = transaction, data = recognition
                        })));
                    }
                }
                finally
                {
                    releaseProvider.TrySetResult();
                }
            }
            return await pending;

        }

        var recognized = await SpeakAsync("known-audio", member.Id);
        var allowed = credentialScope == "matched" && !replaceContext;
        var denial = credentialScope is "no-speaker-verifier" or "verifier-unavailable"
            ? "reports are unavailable" : "recognize who";
        if (replaceDuringReport)
        {
            Assert.Contains(recognized, reply => ReadReplyType(reply) == "EOS");
            Assert.All(recognized, reply => Assert.DoesNotContain(expected, reply.Text));
        }
        else
        {
            var action = Assert.Single(recognized, reply => ReadReplyType(reply) == "SKILL_ACTION");
            Assert.Contains(allowed ? expected : denial, action.Text);
        }
        var unrecognized = Assert.Single(await SpeakAsync("unknown-audio", "NOT_TRAINED"),
            reply => ReadReplyType(reply) == "SKILL_ACTION");
        Assert.Contains(credentialScope == "no-speaker-verifier" ? denial : "recognize who", unrecognized.Text);
        Assert.DoesNotContain(expected, unrecognized.Text);
        calendar.Verify(provider => provider.GetReportAsync(It.IsAny<TurnContext>(), It.IsAny<CancellationToken>()),
            allowed && isCalendar ? Times.Once() : Times.Never());
        commute.Verify(provider => provider.GetReportAsync(It.IsAny<TurnContext>(), It.IsAny<CancellationToken>()),
            allowed && !isCalendar ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task TrailingEmptyAsrDoesNotInvalidateACompletedReply()
    {
        var token = _store.IssueHubToken("late-frame-fixture");
        var service = CreateService(_store, queueVerifiedDirectTurns: true);
        var envelope = new WebSocketMessageEnvelope
        {
            ConnectionId = "late-frame-test", HostName = "neo-hub.jibo.com", Kind = "neo-hub-listen",
            Path = "/listen", Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"completed","data":{"text":""}}"""
        };
        var session = service.GetOrCreateSession(envelope);
        session.LastTransId = "completed";
        session.LastIntent = "calendar";
        var state = session.TurnState;
        state.TransId = "completed";
        state.ReplaceReportContext("completed", "test recognition");
        var generation = state.AcceptRequest("completed");
        var recognition = state.CurrentReportContext;
        var sent = false;

        Assert.Empty(await service.HandleMessageAsync(envelope));
        Assert.True(await state.SendCurrentReplyAsync(generation, "completed", recognition, () =>
        {
            sent = true;
            return ValueTask.CompletedTask;
        }));
        Assert.True(sent);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            ConnectionId = envelope.ConnectionId, HostName = envelope.HostName, Kind = envelope.Kind,
            Path = envelope.Path, Token = token,
            Text = """{"type":"CLIENT_NLU","transID":"completed","data":{"intent":"requestWeather","text":""}}"""
        });
        Assert.NotEqual(generation, state.CurrentRequestGeneration);
        Assert.False(await state.SendCurrentReplyAsync(generation, "completed", recognition,
            () => throw new InvalidOperationException("The replacement invalidates the old reply.")));

        var replacementGeneration = state.CurrentRequestGeneration;
        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            ConnectionId = envelope.ConnectionId, HostName = envelope.HostName, Kind = envelope.Kind,
            Path = envelope.Path, Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"new-empty","data":{"text":""}}"""
        });
        Assert.NotEqual(replacementGeneration, state.CurrentRequestGeneration);
        replacementGeneration = state.CurrentRequestGeneration;
        Assert.Empty(await service.HandleMessageAsync(envelope));
        Assert.Equal(replacementGeneration, state.CurrentRequestGeneration);
        Assert.Equal("new-empty", state.TransId);
    }

    [Fact]
    public async Task DeferredTurnTelemetryContainsOnlyDeliveredReplies()
    {
        var telemetry = new Mock<IWebSocketTelemetrySink>();
        var recorded = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        telemetry.Setup(sink => sink.RecordOutboundAsync(It.IsAny<WebSocketMessageEnvelope>(), It.IsAny<CloudSession>(),
                It.IsAny<IReadOnlyList<WebSocketReply>>(), It.IsAny<CancellationToken>()))
            .Callback<WebSocketMessageEnvelope, CloudSession, IReadOnlyList<WebSocketReply>, CancellationToken>(
                (_, _, replies, _) => recorded.TrySetResult(replies.Select(reply => ReadReplyType(reply)!).ToArray()))
            .Returns(Task.CompletedTask);
        using var progress = AmbientTurnProgressPublisher.BeginWithSendResult(
            (reply, _) => Task.FromResult(ReadReplyType(reply) == "EOS"));
        var service = CreateService(_store, webSocketTelemetry: telemetry.Object);
        Assert.IsType<DeferredWebSocketReplies>(await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            Kind = "neo-hub-listen", HostName = "neo-hub.jibo.com", Path = "/listen",
            Text = """{"type":"CLIENT_ASR","transID":"deferred-receipt","data":{"text":"Tell me a joke"}}"""
        }));
        Assert.Equal(new[] { "EOS" }, await recorded.Task.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void ContextMatchingTheAcceptedTurnStillWaitsForTheEarlierFinalizer()
    {
        var state = new WebSocketTurnState { TransId = "first" };
        var first = state.AcceptRequest("first");
        Assert.True(state.TryBeginFinalization(first));
        var second = state.AcceptRequest("replacement");

        Assert.True(state.TryObserveListenContext("replacement", out var generation, out var predecessor));
        Assert.Equal(second, generation);
        Assert.NotNull(predecessor);
        Assert.False(predecessor.IsCompleted);
        state.EndFinalization();
        Assert.True(predecessor.IsCompletedSuccessfully);
    }

    [Fact]
    public void ReplacementContextRetiresThePreviousUnclaimedContext()
    {
        var state = new WebSocketTurnState { TransId = "A" };
        var first = state.AcceptRequest("A");
        Assert.True(state.TryObserveListenContext("B", out _, out _));
        state.TransId = "B";
        var beforeReplacement = state.CurrentRequestGeneration;
        Assert.True(state.TryObserveListenContext("C", out _, out _));
        state.TransId = "C";
        Assert.False(state.TryAcceptClientRecognition("B", state.CurrentRequestGeneration, false, false, out _, out _));
        Assert.False(state.TryAcceptClientRecognition("A", first, false, false, out _, out _));
        Assert.False(state.TryAcceptClientRecognition("C", beforeReplacement, false, false, out _, out _));
        Assert.True(state.TryAcceptClientRecognition("C", state.CurrentRequestGeneration, false, false, out _, out _));
    }

    [Fact]
    public void ProactiveAndAnonymousRequestsRetireThePreviousRecognitionTransaction()
    {
        var state = new WebSocketTurnState { TransId = "listen" };
        var listen = state.AcceptRequest("listen");
        Assert.True(state.TryBeginFinalization(listen));
        Assert.True(state.TryAcceptProactiveRequest(listen, "proactive", out var proactive, out var replyTransaction));
        state.EndFinalization();
        Assert.Equal("proactive", replyTransaction);
        Assert.NotEqual(listen, proactive);
        Assert.True(state.ClassifyIncomingTransaction("listen").Superseded);

        state.AcceptRequest();
        Assert.Equal("proactive", state.TransId);
        Assert.True(state.ClassifyIncomingTransaction("proactive").Superseded);
    }

    [Fact]
    public void ReplacedTransactionRemainsQuarantinedWithoutBlockingFreshIdsAfter4096Turns()
    {
        var state = new WebSocketTurnState();
        state.AcceptRequest("old");
        for (var index = 0; index < 4120; index++)
            state.AcceptRequest($"next-{index}");

        Assert.True(state.ClassifyIncomingTransaction("old").Superseded);
        Assert.True(state.TryAcceptListenRequest("old", false, out _, out _));
        Assert.True(state.HasAmbiguousListenRecognition("old"));

        const string freshId = "fresh-never-used-test";
        Assert.True(state.TryAcceptListenRequest(freshId, false, out _, out _));
        Assert.False(state.HasAmbiguousListenRecognition(freshId));
    }

    [Fact]
    public async Task OversizedRecognitionIdDoesNotBecomeAnAnonymousTurn()
    {
        var envelope = new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Kind = "neo-hub-listen",
            Path = "/listen",
            Text = JsonSerializer.Serialize(new
            {
                type = "CLIENT_ASR", transID = new string('x', 129), data = new { text = "Tell me a joke" }
            })
        };
        var session = _service.GetOrCreateSession(envelope);
        var before = session.TurnState.CurrentRequestGeneration;
        Assert.Empty(await _service.HandleMessageAsync(session, envelope));
        Assert.Equal(before, session.TurnState.CurrentRequestGeneration);
        Assert.Null(session.LastTranscript);
    }

    [Fact]
    public void OnlyFirstDirectRecognitionCanClaimAnInFlightTransaction()
    {
        var state = new WebSocketTurnState { TransId = "same-id" };
        Assert.True(state.TryAcceptListenRequest("same-id", false, out var setup, out _));
        Assert.True(state.TryAcceptClientRecognition("same-id", setup, false, false, out var direct, out _));
        Assert.True(state.TryBeginFinalization(direct));
        Assert.False(state.TryAcceptClientRecognition("same-id", direct, false, false, out _, out _));
        Assert.Equal(direct, state.CurrentRequestGeneration);
        Assert.True(state.TryAcceptClientRecognition("fresh-id", direct, false, false, out var replacement, out _));
        Assert.False(state.TryAcceptClientRecognition("same-id", replacement, false, false, out _, out _));
        state.EndFinalization();
    }

    [Fact]
    public void ListenTriggerCannotReopenARetiredRecognitionId()
    {
        var state = new WebSocketTurnState();
        state.AcceptRequest("older");
        state.AcceptRequest("newer");
        Assert.True(state.TryAcceptReplyRequest("older", false, out var generation, out _));
        Assert.False(state.TryAcceptClientRecognition("older", generation, false, false, out _, out _));
    }

    [Theory]
    [InlineData("current")]
    [InlineData("retired")]
    public void ReusedProactiveTransactionCannotReopenRecognition(string reused)
    {
        var state = new WebSocketTurnState { TransId = "retired" };
        state.AcceptRequest("retired");
        var generation = state.AcceptRequest("current");
        Assert.True(state.TryBeginFinalization(generation));
        Assert.True(state.TryAcceptProactiveRequest(generation, reused, out var proactive, out _));
        state.EndFinalization();

        Assert.False(state.TryAcceptClientRecognition(reused, proactive, false, true, out _, out var reservation));
        Assert.Null(reservation);
    }

    [Theory]
    [InlineData("recognition")]
    [InlineData("inline")]
    [InlineData("setup")]
    [InlineData("proactive")]
    public void RequestThatExhaustsRecognitionHistoryIsRefused(string kind)
    {
        var state = new WebSocketTurnState();
        const int transactionHistoryLimit = 8192;
        for (var index = 0; index < transactionHistoryLimit; index++)
            state.AcceptRequest($"transaction-{index}");
        var generation = state.CurrentRequestGeneration;
        IDisposable? reservation = null;
        var accepted = kind switch
        {
            "inline" => state.TryAcceptInlineListen("next", true, out _, out reservation),
            "setup" => state.TryAcceptListenRequest("next", true, out _, out reservation),
            "proactive" => state.TryBeginFinalization(generation) &&
                state.TryAcceptProactiveRequest(generation, "next", out _, out _),
            _ => state.TryAcceptClientRecognition("next", generation, false, true, out _, out reservation)
        };

        Assert.False(accepted);
        Assert.True(state.RequiresRecognitionSessionRenewal);
        Assert.Null(reservation);
        if (kind == "proactive") state.EndFinalization();
    }

    [Fact]
    public async Task FullRecognitionHistoryClosesTheSessionBoundaryWithoutForgettingOldIds()
    {
        var state = new WebSocketTurnState { TransId = "old" };
        state.AcceptRequest("old");
        for (var index = 0; index < 8200; index++)
            state.AcceptRequest($"next-{index}");

        Assert.True(state.RequiresRecognitionSessionRenewal);
        Assert.True(state.ClassifyIncomingTransaction("old").Superseded);
        Assert.False(await state.SendCurrentReplyAsync(state.CurrentRequestGeneration, "old", null,
            () => throw new InvalidOperationException("The old recognition session must close.")));

        var replacement = new WebSocketTurnState();
        Assert.True(replacement.TryAcceptListenRequest("fresh", false, out _, out _));
        Assert.False(replacement.RequiresRecognitionSessionRenewal);
        Assert.False(replacement.HasAmbiguousListenRecognition("fresh"));
    }

    [Fact]
    public void PendingListenReplyKeepsItsGenerationUntilDeliveryOrAbandonment()
    {
        var state = new WebSocketTurnState { TransId = "listen" };
        Assert.True(state.TryAcceptReplyRequest("listen", true, out var generation, out var reservation));
        Assert.True(state.TryBeginFinalization(generation));
        Assert.False(state.TryAcceptProactiveRequest(generation, "proactive", out _, out _));
        Assert.True(state.TryRetireListen());
        Assert.NotEqual(generation, state.CurrentRequestGeneration);
        reservation!.Dispose();
        state.EndFinalization();

        var current = state.CurrentRequestGeneration;
        Assert.True(state.TryBeginFinalization(current));
        Assert.True(state.TryAcceptProactiveRequest(current, "proactive", out _, out _));
        state.EndFinalization();
    }

    [Fact]
    public void QueuedAudioCannotStartUnderAReplacementListenWithTheSameId()
    {
        var state = new WebSocketTurnState { TransId = "reused" };
        state.BufferedRequestGeneration = state.AcceptRequest();
        var previous = state.BufferedRequestGeneration;
        state.BufferedRequestGeneration = state.AcceptRequest();
        state.ReplaceReportContext("reused", "replacement recognition");

        Assert.False(state.TryBeginFinalization(previous));
        Assert.True(state.TryBeginFinalization(state.BufferedRequestGeneration));
        Assert.Equal("reused", state.CurrentReportContext.ConsumeTransactionId());
        state.EndFinalization();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HeldProactiveTriggerDoesNotReplaceTheListenCapture(bool clearSpeaker)
    {
        var token = _store.IssueHubToken("held-proactive-fixture");
        var service = CreateService(_store);
        Task<IReadOnlyList<WebSocketReply>> SendAsync(string kind, string? text = null, byte[]? audio = null) =>
            service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                ConnectionId = kind, HostName = "neohub.openjibo.com", Kind = kind,
                Path = kind == "neo-hub-proactive" ? "/proactive" : "/listen", Token = token,
                Text = text, Binary = audio
            });
        await SendAsync("neo-hub-listen", """{"type":"LISTEN","transID":"stock-listen","data":{"rules":["launch"]}}""");
        if (clearSpeaker)
            await SendAsync("neo-hub-listen",
                """{"type":"CONTEXT","transID":"stock-listen","data":{"runtime":{"perception":{"speaker":"present"}}}}""");
        await SendAsync("neo-hub-listen", audio: new byte[3000]);
        var state = Assert.IsType<CloudSession>(_store.FindActiveSessionByToken(token)).TurnState;
        var generation = state.CurrentRequestGeneration;
        await SendAsync("neo-hub-proactive",
            """{"type":"TRIGGER","transID":"held-only","data":{"triggerSource":"presence"}}""");
        var context = state.CurrentReportContext;
        var proactive = Assert.Single(await SendAsync("neo-hub-proactive", clearSpeaker
            ? """{"type":"CONTEXT","transID":"held-only","data":{"runtime":{"perception":{}}}}"""
            : """{"type":"CONTEXT","transID":"held-only","data":{"runtime":{"perception":{"speaker":"other"}}}}"""));
        using var reply = JsonDocument.Parse(proactive.Text!);
        Assert.Equal("held-only", reply.RootElement.GetProperty("transID").GetString());
        if (clearSpeaker)
        {
            Assert.NotSame(context, state.CurrentReportContext);
            Assert.Equal(context.Payload, state.ContextPayload);
            Assert.Null(state.CurrentReportContext.ConsumeTransactionId());
        }
        else
            Assert.Same(context, state.CurrentReportContext);
        Assert.Equal(generation, state.CurrentRequestGeneration);
        Assert.Equal("stock-listen", state.TransId);
        Assert.Equal(3000, state.BufferedAudioBytes);
        Assert.True(state.AwaitingTurnCompletion);
    }

    [Fact]
    public async Task ReplacementListenWithSameTransactionQuarantinesOldBufferedAudio()
    {
        var token = _store.IssueHubToken("replace-buffered-listen");
        var stt = new BlockingBufferedAudioSttStrategy("What is on my calendar?");
        var calendar = new Mock<ICalendarReportProvider>(MockBehavior.Strict);
        var service = CreateService(_store, calendarReportProvider: calendar.Object, sttStrategies: [stt]);
        Task<IReadOnlyList<WebSocketReply>> SendAsync(string? text = null, byte[]? audio = null) =>
            service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                ConnectionId = "replace-listen-socket", HostName = "neohub.openjibo.com", Kind = "neo-hub-listen",
                Path = "/listen", Token = token, Text = text, Binary = audio
            });

        const string listen = """{"type":"LISTEN","transID":"same","data":{"rules":["launch"]}}""";
        await SendAsync(listen);
        await SendAsync("""{"type":"CONTEXT","transID":"same","data":{"runtime":{"perception":{"speaker":"first"}}}}""");
        await SendAsync(audio: new byte[3000]);
        await SendAsync(audio: new byte[3000]);
        var session = Assert.IsType<CloudSession>(_store.FindActiveSessionByToken(token));
        session.TurnState.FirstAudioReceivedUtc = DateTimeOffset.UtcNow.AddSeconds(-2);
        session.TurnState.LastAudioReceivedUtc = DateTimeOffset.UtcNow.AddMilliseconds(-600);
        var old = SendAsync(audio: new byte[3000]);
        try
        {
            await stt.Started.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(await SendAsync(listen).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Empty(await old.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            stt.Release();
        }

        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Empty(session.TurnState.BufferedAudioFrames);
        Assert.Null(session.TurnState.AudioTranscriptHint);
        Assert.Null(session.TurnState.ContextPayload);
        Assert.Empty(await SendAsync("""{"type":"CLIENT_ASR","transID":"same","data":{"text":"What is on my calendar?"}}"""));
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Empty(await SendAsync(audio: new byte[3000]));
        Assert.Equal(3000, session.TurnState.BufferedAudioBytes);
        Assert.Empty(await SendAsync("""{"type":"CONTEXT","transID":"same","data":{"runtime":{"perception":{"speaker":"previous"}}}}"""));
        Assert.Null(session.TurnState.ContextPayload);
        Assert.Equal(3000, session.TurnState.BufferedAudioBytes);

        Assert.Empty(await SendAsync("""{"type":"LISTEN","transID":"fresh","data":{"rules":["launch"]}}"""));
        Assert.Empty(await SendAsync(audio: new byte[3000]));
        Assert.Empty(await SendAsync("""{"type":"CONTEXT","transID":"same","data":{"runtime":{"perception":{"speaker":"previous"}}}}"""));
        Assert.Equal("fresh", session.TurnState.TransId);
        Assert.Equal(3000, session.TurnState.BufferedAudioBytes);
        var fresh = await SendAsync("""{"type":"CLIENT_ASR","transID":"fresh","data":{"text":"What time is it?"}}""");
        Assert.NotEmpty(fresh);
        Assert.Empty(await SendAsync("""{"type":"CLIENT_ASR","transID":"fresh","data":{"text":"What time is it?"}}"""));

        var state = session.TurnState;
        state.IgnoreAdditionalAudioUntilUtc = DateTimeOffset.UtcNow.AddSeconds(10);
        await SendAsync("""{"type":"LISTEN","transID":"fresh","data":{"rules":["launch"]}}""");
        Assert.Null(state.IgnoreAdditionalAudioUntilUtc);
        Assert.Empty(await SendAsync(audio: new byte[3000]));
        Assert.Equal(3000, state.BufferedAudioBytes);
        calendar.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacementDirectRequestSuppressesOldPrivateReplyAndIsProcessed(bool sendFreshTransaction)
    {
        var robot = _store.GetOrCreateDevice("ordered-report-fixture", "1.9.2", "1.0.21");
        var loop = _store.AddLoop("Ordering fixture", _store.GetAccount().AccountId, robot.RobotId, robot.RobotId);
        var member = _store.AddLoopMember(loop.LoopId, null, null, "Casey", null, null, null, false, "member");
        _store.SetMemberEnrollment(loop.LoopId, member.Id, null, true);
        var token = PrivateReportTokenFixture.Issue(_store, robot.DeviceId).Token;
        var providerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProvider = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementReplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var calendar = new Mock<ICalendarReportProvider>(MockBehavior.Strict);
        calendar.Setup(p => p.GetReportAsync(It.IsAny<TurnContext>(), It.IsAny<CancellationToken>()))
            .Returns(async (TurnContext _, CancellationToken cancellationToken) =>
            {
                providerEntered.SetResult();
                await releaseProvider.Task.WaitAsync(cancellationToken);
                return new CalendarReportSnapshot(["old private fixture"], ["all day"], []);
            });
        var service = CreateService(_store, calendarReportProvider: calendar.Object,
            useCloudStateForInteraction: true, queueVerifiedDirectTurns: true);
        Task<IReadOnlyList<WebSocketReply>> SendAsync(object frame) =>
            service.HandleMessageAsync(new WebSocketMessageEnvelope
            {
                ConnectionId = "ordered-report-test", HostName = "neo-hub.jibo.com",
                Kind = "neo-hub-listen", Path = "/listen", Token = token,
                Text = JsonSerializer.Serialize(frame)
            });
        using var progress = AmbientTurnProgressPublisher.Begin(async (reply, _) =>
        {
            await reply.SendAsync(() =>
            {
                published.Enqueue(reply.Text ?? string.Empty);
                if (ReadReplyType(reply) == "SKILL_ACTION")
                    replacementReplied.TrySetResult();
                return ValueTask.CompletedTask;
            });
        });
        await SendAsync(new
        {
            type = "CONTEXT", transID = "reusable",
            data = new { runtime = new { perception = new { speaker = member.Id } } }
        });
        Assert.Empty(await SendAsync(new
        {
            type = "CLIENT_NLU", transID = "reusable", data = new { intent = "requestCalendar", text = "" }
        }));
        try
        {
            await providerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var replacement = new Dictionary<string, object?>
            {
                ["type"] = "CLIENT_ASR", ["data"] = new { text = "Tell me a riddle" }
            };
            if (sendFreshTransaction) replacement["transID"] = "replacement";
            Assert.Empty(await SendAsync(replacement));
        }
        finally
        {
            releaseProvider.TrySetResult();
        }

        await replacementReplied.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.DoesNotContain(published, reply => reply.Contains("old private fixture", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StandaloneReportSocket_RequiresTheIssuedRobotsBinding(bool registered)
    {
        const string issuedDeviceId = "report-binding-first";
        if (registered)
        {
            var issuedRobot = _store.GetOrCreateDevice(issuedDeviceId, "1.9.2", "1.0.21");
            _store.AddLoop("Issued robot fixture", _store.GetAccount().AccountId, issuedRobot.RobotId, issuedRobot.RobotId);
        }
        var otherRobot = _store.GetOrCreateDevice("report-binding-second", "1.9.2", "1.0.21");
        var loop = _store.AddLoop("Other report fixture", _store.GetAccount().AccountId, otherRobot.RobotId, otherRobot.RobotId);
        var member = _store.AddLoopMember(loop.LoopId, null, null, "Casey", null, null, null, false, "member");
        _store.SetMemberEnrollment(loop.LoopId, member.Id, null, true);
        _store.UpsertCalendarEvent(new CalendarEventRecord
        {
            LoopId = loop.LoopId, MemberId = member.Id, Summary = "Other Loop private appointment",
            Date = DateOnly.FromDateTime(DateTime.UtcNow)
        });
        var token = registered
            ? PrivateReportTokenFixture.Issue(_store, issuedDeviceId).Token
            : _store.IssueHubToken(issuedDeviceId);
        var service = CreateService(_store,
            calendarReportProvider: new Jibo.Cloud.Infrastructure.Calendar.CloudStateCalendarReportProvider(_store),
            useCloudStateForInteraction: true);

        await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com", Path = "/listen", Kind = "neo-hub-listen", Token = token,
            Text = JsonSerializer.Serialize(new
            {
                type = "CONTEXT",
                transID = "report-binding",
                data = new
                {
                    general = new { robotID = otherRobot.DeviceId },
                    runtime = new { perception = new { speaker = member.Id } }
                }
            })
        });
        var replies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com", Path = "/listen", Kind = "neo-hub-listen", Token = token,
            Text = """{"type":"CLIENT_NLU","transID":"report-binding","data":{"intent":"requestCalendar","text":""}}"""
        });

        var denied = Assert.Single(replies, reply => ReadReplyType(reply) == "SKILL_ACTION");
        Assert.Contains("recognize who", denied.Text);
        Assert.DoesNotContain("Other Loop private appointment", denied.Text);
    }

    [Fact]
    public async Task ClientAsrPersonalReport_StateMachinePersistsAcrossTurns()
    {
        const string stateKey = "personalReportState";
        var token = _store.IssueRobotToken("personal-report-device-a");

        var startReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"trans-personal-report-start","data":{"text":"personal report"}}"""
        });

        Assert.Equal(3, startReplies.Count);
        using (var startListenPayload = JsonDocument.Parse(startReplies[0].Text!))
        {
            Assert.Equal("personal_report_opt_in",
                startListenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent")
                    .GetString());
        }

        using (var startSkillPayload = JsonDocument.Parse(startReplies[2].Text!))
        {
            var jcpConfig = startSkillPayload.RootElement
                .GetProperty("data")
                .GetProperty("action")
                .GetProperty("config")
                .GetProperty("jcp")
                .GetProperty("config");
            Assert.Equal("Q",
                jcpConfig.GetProperty("play").GetProperty("meta").GetProperty("prompt_sub_category").GetString());
            Assert.Equal("question",
                jcpConfig.GetProperty("play").GetProperty("meta").GetProperty("mim_type").GetString());
            Assert.Equal("LISTEN", jcpConfig.GetProperty("listen").GetProperty("type").GetString());
            Assert.Equal("shared/yes_no",
                jcpConfig.GetProperty("listen").GetProperty("contexts")[0].GetString());
        }

        var session = _store.FindSessionByToken(token);
        Assert.NotNull(session);
        Assert.True(session.Metadata.TryGetValue(stateKey, out var stateValue));
        Assert.Equal("awaiting_opt_in", stateValue?.ToString());
        Assert.True(session.FollowUpOpen);

        var optInReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"trans-personal-report-optin","data":{"text":"yes"}}"""
        });

        Assert.Equal(3, optInReplies.Count);
        using (var optInListenPayload = JsonDocument.Parse(optInReplies[0].Text!))
        {
            Assert.Equal("personal_report_request_name",
                optInListenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent")
                    .GetString());
        }

        session = _store.FindSessionByToken(token);
        Assert.NotNull(session);
        Assert.True(session.Metadata.TryGetValue(stateKey, out stateValue));
        Assert.Equal("awaiting_identity_name", stateValue?.ToString());
        Assert.True(session.FollowUpOpen);

        var identifyReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"trans-personal-report-name","data":{"text":"my name is alex"}}"""
        });

        Assert.Equal(3, identifyReplies.Count);
        using (var identifyListenPayload = JsonDocument.Parse(identifyReplies[0].Text!))
        {
            Assert.Equal("personal_report_delivered",
                identifyListenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent")
                    .GetString());
        }

        Assert.Equal("SKILL_ACTION", ReadReplyType(identifyReplies[2]));
        Assert.DoesNotContain("<style", identifyReplies[2].Text);

        session = _store.FindSessionByToken(token);
        Assert.NotNull(session);
        Assert.True(session.Metadata.TryGetValue(stateKey, out stateValue));
        Assert.Equal("idle", stateValue?.ToString());
        Assert.Equal("all", session.Metadata[PersonalReportOrchestrator.LastServiceErrorMetadataKey]);
    }

    [Fact]
    public async Task Smoke_ClassicUserJourney_CoversGreetingMemoryPersonalityWeatherAndPersonalReport()
    {
        var customStore = new InMemoryCloudStateStore();
        var service = CreateService(
            customStore,
            new StubWeatherReportProvider(
                new WeatherReportSnapshot("Lone Jack, US", "overcast clouds", 79, 82, 78, "clouds", false)),
            null,
            null,
            new StubNewsBriefingProvider(
                new NewsBriefingSnapshot(
                    [
                        new NewsHeadline("Space missions are preparing for new launches",
                            "Teams are preparing new orbital missions."),
                        new NewsHeadline("AI tools keep pushing into everyday products",
                            "Consumer products continue adopting AI features.")
                    ],
                    "NewsAPI")));

        const string token = "hub-smoke-journey-token";

        var greetingReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text =
                """{"type":"LISTEN","transID":"trans-smoke-greeting","data":{"text":"hello jibo","rules":["wake-word"]}}"""
        });

        Assert.Equal(3, greetingReplies.Count);
        Assert.Equal("hello",
            JsonDocument.Parse(greetingReplies[0].Text!).RootElement.GetProperty("data").GetProperty("nlu")
                .GetProperty("intent").GetString());

        var nameReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"trans-smoke-name","data":{"text":"my name is erin"}}"""
        });

        Assert.Equal(3, nameReplies.Count);
        Assert.Equal("memory_set_name",
            JsonDocument.Parse(nameReplies[0].Text!).RootElement.GetProperty("data").GetProperty("nlu")
                .GetProperty("intent").GetString());

        var session = customStore.FindSessionByToken(token);
        Assert.NotNull(session);

        var memoryReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"trans-smoke-memory","data":{"text":"who am i"}}"""
        });

        Assert.Equal(3, memoryReplies.Count);
        Assert.Equal("memory_get_name",
            JsonDocument.Parse(memoryReplies[0].Text!).RootElement.GetProperty("data").GetProperty("nlu")
                .GetProperty("intent").GetString());

        var personalityReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text =
                """{"type":"CLIENT_ASR","transID":"trans-smoke-color","data":{"text":"what is your favorite color"}}"""
        });

        Assert.Equal(3, personalityReplies.Count);
        Assert.Equal("robot_favorite_color",
            JsonDocument.Parse(personalityReplies[0].Text!).RootElement.GetProperty("data").GetProperty("nlu")
                .GetProperty("intent").GetString());

        var weatherReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"trans-smoke-weather","data":{"text":"how is the weather"}}"""
        });

        Assert.Equal(3, weatherReplies.Count);
        Assert.Equal("weather",
            JsonDocument.Parse(weatherReplies[0].Text!).RootElement.GetProperty("data").GetProperty("nlu")
                .GetProperty("intent").GetString());

        var reportStartReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"trans-smoke-report-start","data":{"text":"personal report"}}"""
        });

        Assert.Equal(3, reportStartReplies.Count);
        Assert.Equal("personal_report_opt_in",
            JsonDocument.Parse(reportStartReplies[0].Text!).RootElement.GetProperty("data").GetProperty("nlu")
                .GetProperty("intent").GetString());

        var reportVerifyReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"trans-smoke-report-verify","data":{"text":"uh huh"}}"""
        });

        Assert.Equal(3, reportVerifyReplies.Count);
        Assert.Equal("personal_report_verify_user",
            JsonDocument.Parse(reportVerifyReplies[0].Text!).RootElement.GetProperty("data").GetProperty("nlu")
                .GetProperty("intent").GetString());

        var reportReplies = await service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"trans-smoke-report-deliver","data":{"text":"yes"}}"""
        });

        Assert.Equal(3, reportReplies.Count);
        Assert.Equal("personal_report_delivered",
            JsonDocument.Parse(reportReplies[0].Text!).RootElement.GetProperty("data").GetProperty("nlu")
                .GetProperty("intent").GetString());

        using var skillPayload = JsonDocument.Parse(reportReplies[2].Text!);
        var jcp = skillPayload.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp");

        Assert.Equal("SEQUENCE", jcp.GetProperty("type").GetString());
        var children = jcp.GetProperty("children");
        Assert.True(children.GetArrayLength() >= 4,
            $"Expected sectioned personal-report SEQUENCE, got {children.GetArrayLength()} children.");

        var weatherEsml = children[0].GetProperty("config").GetProperty("play").GetProperty("esml").GetString();
        Assert.NotNull(weatherEsml);
        Assert.Equal("views.weatherHiLo",
            children[0].GetProperty("config").GetProperty("gui").GetProperty("data").GetString());

        var totalLength = 0;
        var sawNews = false;
        var sawCalendar = false;
        var recognitionPrompts = 0;
        var sawOutro = false;
        for (var i = 0; i < children.GetArrayLength(); i += 1)
        {
            var childConfig = children[i].GetProperty("config");
            var childEsml = childConfig.GetProperty("play").GetProperty("esml").GetString();
            Assert.NotNull(childEsml);
            var stripped = StripMarkup(childEsml);
            totalLength += stripped.Length;

            if (i == 0)
            {
                Assert.Contains("weather", stripped, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("news", stripped, StringComparison.OrdinalIgnoreCase);
            }
            else if (childConfig.TryGetProperty("gui", out _))
            {
                Assert.Fail("Only the weather section should attach a paused GUI view.");
            }

            if (childEsml.Contains("news-stinger", StringComparison.OrdinalIgnoreCase) ||
                childEsml.Contains("news-intro", StringComparison.OrdinalIgnoreCase) ||
                stripped.Contains("news", StringComparison.OrdinalIgnoreCase))
            {
                sawNews = true;
                Assert.True(childConfig.TryGetProperty("timeout", out var newsTimeout));
                Assert.Equal(6, newsTimeout.GetInt32());
            }

            if (stripped.Contains("calendar", StringComparison.OrdinalIgnoreCase))
            {
                sawCalendar = true;
                Assert.False(childConfig.TryGetProperty("timeout", out _),
                    "Calendar section should be speech-only without a GUI hold timeout.");
                Assert.False(childConfig.TryGetProperty("gui", out _),
                    "Calendar section should not attach a paused GUI view.");
            }
            if (i == children.GetArrayLength() - 1 &&
                (stripped.Contains("wraps up your report", StringComparison.OrdinalIgnoreCase) ||
                 stripped.Contains("that's your report", StringComparison.OrdinalIgnoreCase) ||
                 stripped.Contains("personal report", StringComparison.OrdinalIgnoreCase)))
                sawOutro = true;

            if (stripped.Contains("recognize who's speaking", StringComparison.OrdinalIgnoreCase))
                recognitionPrompts++;
            Assert.DoesNotContain("And that's it.", stripped, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("what's new in the news", stripped, StringComparison.OrdinalIgnoreCase);
        }

        Assert.True(sawNews);
        Assert.False(sawCalendar);
        Assert.Equal(1, recognitionPrompts);
        Assert.True(sawOutro);
        Assert.True(totalLength < 1200, $"Personal report speech was still too long: {totalLength} chars.");
    }

    [Fact]
    public async Task ClientAsrChitchatEmotionCommand_PersistsSplitRouteMetadata()
    {
        const string routeKey = "chitchatRoute";
        const string emotionKey = "chitchatEmotion";
        var token = _store.IssueRobotToken("chitchat-emotion-device-a");

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = token,
            Text = """{"type":"CLIENT_ASR","transID":"trans-chitchat-emotion","data":{"text":"look happy"}}"""
        });

        Assert.Equal(3, replies.Count);
        using (var listenPayload = JsonDocument.Parse(replies[0].Text!))
        {
            Assert.Equal("emotion_command",
                listenPayload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        }

        var session = _store.FindSessionByToken(token);
        Assert.NotNull(session);
        Assert.True(session.Metadata.TryGetValue(routeKey, out var routeValue));
        Assert.Equal("EmotionCommand", routeValue?.ToString());
        Assert.True(session.Metadata.TryGetValue(emotionKey, out var emotionValue));
        Assert.Equal("happy", emotionValue?.ToString());
    }

    [Fact]
    public async Task FollowUpTurn_UsesNewTurnStateWithoutLeakingBufferedAudio()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-followup-audio-token",
            Text = """{"type":"LISTEN","transID":"trans-first","data":{"rules":["wake-word"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-followup-audio-token",
            Text = """{"type":"CONTEXT","transID":"trans-first","data":{"audioTranscriptHint":"tell me a joke"}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-followup-audio-token",
            Binary = [1, 2, 3, 4]
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-followup-audio-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-first","data":{}}"""
        });

        var followUpReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-followup-audio-token",
            Text =
                """{"type":"LISTEN","transID":"trans-second","data":{"text":"what time is it","rules":["follow-up"]}}"""
        });

        Assert.Equal(3, followUpReplies.Count);
        using var payload = JsonDocument.Parse(followUpReplies[0].Text!);
        Assert.NotEqual("askForTime",
            payload.RootElement.GetProperty("data").GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("trans-second", payload.RootElement.GetProperty("transID").GetString());
        Assert.DoesNotContain(followUpReplies, reply =>
            string.Equals(ReadReplyType(reply), "SKILL_REDIRECT", StringComparison.Ordinal));

        var session = _store.FindSessionByToken("hub-followup-audio-token");
        Assert.NotNull(session);
        Assert.Equal("trans-second", session.TurnState.TransId);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
        Assert.Equal(0, session.TurnState.BufferedAudioChunkCount);
    }

    [Fact]
    public async Task NewTransId_OnContext_LeavesNoStaleBufferedAudioBeforeFollowUpTurn()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-context-reset-token",
            Text = """{"type":"LISTEN","transID":"trans-first","data":{"rules":["wake-word"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-context-reset-token",
            Text = """{"type":"CONTEXT","transID":"trans-first","data":{"audioTranscriptHint":"tell me a joke"}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-context-reset-token",
            Binary = [1, 2, 3, 4]
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-context-reset-token",
            Text = """{"type":"CLIENT_ASR","transID":"trans-first","data":{}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-context-reset-token",
            Binary = "\t\t\t\t"u8.ToArray()
        });

        var session = _store.FindSessionByToken("hub-context-reset-token");
        Assert.NotNull(session);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);

        var contextReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-context-reset-token",
            Text = """{"type":"CONTEXT","transID":"trans-second","data":{"topic":"conversation"}}"""
        });

        Assert.Empty(contextReplies);

        session = _store.FindSessionByToken("hub-context-reset-token");
        Assert.NotNull(session);
        Assert.Equal("trans-second", session.TurnState.TransId);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
        Assert.Equal(0, session.TurnState.BufferedAudioChunkCount);
    }

    [Fact]
    public async Task NewTransId_WhileAudioIsBuffered_DoesNotBlowAwayTheActiveTurn()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-buffered-transid-token",
            Text = """{"type":"LISTEN","transID":"trans-first","data":{"rules":["wake-word"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-buffered-transid-token",
            Text = """{"type":"CONTEXT","transID":"trans-first","data":{"audioTranscriptHint":"tell me a joke"}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-buffered-transid-token",
            Binary = [1, 2, 3, 4]
        });

        var session = _store.FindSessionByToken("hub-buffered-transid-token");
        Assert.NotNull(session);
        Assert.Equal("trans-first", session.TurnState.TransId);
        Assert.Equal(4, session.TurnState.BufferedAudioBytes);
        Assert.Equal("tell me a joke", session.TurnState.AudioTranscriptHint);

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-buffered-transid-token",
            Text = """{"type":"LISTEN","transID":"trans-second","data":{"rules":["follow-up"]}}"""
        });

        session = _store.FindSessionByToken("hub-buffered-transid-token");
        Assert.NotNull(session);
        Assert.Equal("trans-second", session.TurnState.TransId);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
        Assert.Equal(0, session.TurnState.BufferedAudioChunkCount);
        Assert.Null(session.TurnState.AudioTranscriptHint);
        Assert.True(session.TurnState.AwaitingTurnCompletion);
        Assert.Equal("trans-second", session.LastTransId);
    }

    [Fact]
    public async Task GraceWindow_StillIgnoresReplyAudioFromPreviousTurn()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-grace-window-token",
            Text = """{"type":"LISTEN","transID":"trans-first","data":{"rules":["wake-word"]}}"""
        });

        var session = _store.FindSessionByToken("hub-grace-window-token");
        Assert.NotNull(session);
        session.TurnState.AwaitingTurnCompletion = false;
        session.TurnState.SawListen = false;
        session.TurnState.SawContext = false;
        session.TurnState.BufferedAudioBytes = 0;
        session.TurnState.BufferedAudioChunkCount = 0;
        session.TurnState.IgnoreAdditionalAudioUntilUtc = DateTimeOffset.UtcNow.AddSeconds(7);

        var replies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = "hub-grace-window-token",
            Binary = new byte[4096]
        });

        Assert.Empty(replies);
        Assert.Equal(0, session.TurnState.BufferedAudioBytes);
        Assert.Equal(0, session.TurnState.BufferedAudioChunkCount);
        Assert.False(session.TurnState.AwaitingTurnCompletion);
    }

    [Theory]
    [InlineData("fixtures\\neo-hub-client-asr-joke.flow.json")]
    [InlineData("fixtures\\neo-hub-context-client-nlu.flow.json")]
    [InlineData("fixtures\\neo-hub-client-nlu-clock-ask-time.flow.json")]
    [InlineData("fixtures\\neo-hub-buffered-audio-synthetic-asr.flow.json")]
    [InlineData("fixtures\\neo-hub-buffered-audio-header-only.flow.json")]
    [InlineData("fixtures\\neo-hub-buffered-audio-mixed-short-burst.flow.json")]
    [InlineData("fixtures\\neo-hub-multichunk-audio-chat.flow.json")]
    [InlineData("fixtures\\neo-hub-buffered-audio-pending.flow.json")]
    public async Task WebSocketFixture_ReplaysSuccessfully(string relativePath)
    {
        var fixture = WebSocketFixtureLoader.Load(relativePath);

        foreach (var step in fixture.Steps)
        {
            var replies = await _service.HandleMessageAsync(step.Message);
            var actualTypes = replies.Select(ReadReplyType).ToArray();
            Assert.Equal(step.ExpectedReplyTypes, actualTypes);

            if (step.ExpectedReplies.Count <= 0) continue;

            Assert.Equal(replies.Count, step.ExpectedReplies.Count);

            for (var index = 0; index < step.ExpectedReplies.Count; index += 1)
            {
                var expectedReply = step.ExpectedReplies[index];
                Assert.Equal(expectedReply.Type, actualTypes[index]);

                if (expectedReply.DelayMs.HasValue) Assert.Equal(expectedReply.DelayMs.Value, replies[index].DelayMs);

                if (expectedReply.JsonSubset is not { ValueKind: JsonValueKind.Object } jsonSubset) continue;

                using var actualPayload = JsonDocument.Parse(replies[index].Text!);
                AssertJsonContains(jsonSubset, actualPayload.RootElement);
            }
        }
    }

    private static void AssertJsonContains(JsonElement expected, JsonElement actual)
    {
        Assert.Equal(expected.ValueKind, actual.ValueKind);

        // ReSharper disable once SwitchStatementHandlesSomeKnownEnumValuesWithDefault
        switch (expected.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in expected.EnumerateObject())
                {
                    Assert.True(actual.TryGetProperty(property.Name, out var actualProperty),
                        $"Expected property '{property.Name}' was not found.");
                    AssertJsonContains(property.Value, actualProperty);
                }

                break;
            case JsonValueKind.Array:
            {
                var expectedItems = expected.EnumerateArray().ToArray();
                var actualItems = actual.EnumerateArray().ToArray();
                Assert.Equal(expectedItems.Length, actualItems.Length);
                for (var index = 0; index < expectedItems.Length; index += 1)
                    AssertJsonContains(expectedItems[index], actualItems[index]);
                break;
            }
            case JsonValueKind.String:
                Assert.Equal(expected.GetString(), actual.GetString());
                break;
            case JsonValueKind.Number:
                Assert.Equal(expected.GetRawText(), actual.GetRawText());
                break;
            case JsonValueKind.True:
            case JsonValueKind.False:
                Assert.Equal(expected.GetBoolean(), actual.GetBoolean());
                break;
            case JsonValueKind.Null:
                Assert.Equal(JsonValueKind.Null, actual.ValueKind);
                break;
            default:
                Assert.Equal(expected.GetRawText(), actual.GetRawText());
                break;
        }
    }

    private static JiboWebSocketService CreateService(
        InMemoryCloudStateStore stateStore,
        IWeatherReportProvider? weatherReportProvider = null,
        ICalendarReportProvider? calendarReportProvider = null,
        ICommuteReportProvider? commuteReportProvider = null,
        INewsBriefingProvider? newsBriefingProvider = null,
        IReadOnlyList<ISttStrategy>? sttStrategies = null,
        IJiboRandomizer? randomizer = null,
        bool useCloudStateForInteraction = false, bool verifyPrivateReportSpeaker = true,
        bool privateReportVerifierUnavailable = false, bool queueVerifiedDirectTurns = false,
        IWebSocketTelemetrySink? webSocketTelemetry = null)
    {
        var contentRepository = new InMemoryJiboExperienceContentRepository();
        var contentCache = new JiboExperienceContentCache(contentRepository);
        var interactionService = new JiboInteractionService(
            contentCache,
            randomizer ?? new DefaultJiboRandomizer(),
            new InMemoryPersonalMemoryStore(),
            weatherReportProvider,
            calendarReportProvider,
            commuteReportProvider,
            newsBriefingProvider,
            cloudStateStore: useCloudStateForInteraction ? stateStore : null,
            privateReportSpeakerVerifier: verifyPrivateReportSpeaker
                ? new PrivateReportTokenFixture.SyntheticSpeakerVerifier(privateReportVerifierUnavailable) : null);
        var conversationBroker = new DemoConversationBroker(interactionService);
        var sttSelector = new DefaultSttStrategySelector(sttStrategies ?? [new SyntheticBufferedAudioSttStrategy()]);
        var sink = new NullTurnTelemetrySink();

        return new JiboWebSocketService(
            stateStore,
            webSocketTelemetry ?? new NullWebSocketTelemetrySink(),
            new WebSocketTurnFinalizationService(conversationBroker, sttSelector, sink,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<WebSocketTurnFinalizationService>.Instance,
                cloudStateStore: useCloudStateForInteraction ? stateStore : null,
                privateReportSpeakerVerifier: queueVerifiedDirectTurns
                    ? new PrivateReportTokenFixture.SyntheticSpeakerVerifier() : null));
    }

    [Fact]
    public async Task SimultaneousHotphrase_BothRobotsRemainIndependentAndListening()
    {
        var tokenA = _store.IssueHubToken("device-kitchen");
        var tokenB = _store.IssueHubToken("device-office");
        Assert.NotEqual(tokenA, tokenB);

        var firstReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = tokenA,
            Text =
                """{"type":"LISTEN","transID":"trans-kitchen","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        Assert.Empty(firstReplies);

        var secondReplies = await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = tokenB,
            Text =
                """{"type":"LISTEN","transID":"trans-office","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        Assert.Empty(secondReplies);

        var sessionA = _store.FindSessionByToken(tokenA);
        var sessionB = _store.FindSessionByToken(tokenB);
        Assert.NotNull(sessionA);
        Assert.NotNull(sessionB);
        Assert.NotSame(sessionA, sessionB);
        Assert.Equal("device-kitchen", sessionA.DeviceId);
        Assert.Equal("device-office", sessionB.DeviceId);
        Assert.Equal("trans-kitchen", sessionA.TurnState.TransId);
        Assert.Equal("trans-office", sessionB.TurnState.TransId);
        Assert.True(sessionA.TurnState.AwaitingTurnCompletion);
        Assert.True(sessionB.TurnState.AwaitingTurnCompletion);
    }

    [Fact]
    public void PathToken_TwoConnections_GetDistinctSessions()
    {
        var sessionA = _service.GetOrCreateSession(new WebSocketMessageEnvelope
        {
            ConnectionId = "connection-kitchen",
            HostName = "192.168.7.142",
            Path = "/v1/listen",
            Kind = "neo-hub-listen",
            Token = "v1/listen"
        });

        var sessionB = _service.GetOrCreateSession(new WebSocketMessageEnvelope
        {
            ConnectionId = "connection-office",
            HostName = "192.168.7.142",
            Path = "/v1/listen",
            Kind = "neo-hub-listen",
            Token = "v1/listen"
        });

        Assert.NotSame(sessionA, sessionB);
        Assert.Null(_store.FindSessionByToken("v1/listen"));
        Assert.Same(sessionA, _store.FindSessionByToken("conn:connection-kitchen"));
        Assert.Same(sessionB, _store.FindSessionByToken("conn:connection-office"));
    }

    [Fact]
    public async Task PathToken_SimultaneousHotphrase_BothAcceptAudio()
    {
        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            ConnectionId = "connection-kitchen",
            HostName = "192.168.7.142",
            Path = "/v1/listen",
            Kind = "neo-hub-listen",
            Token = "v1/listen",
            Text =
                """{"type":"LISTEN","transID":"trans-kitchen","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            ConnectionId = "connection-office",
            HostName = "192.168.7.142",
            Path = "/v1/listen",
            Kind = "neo-hub-listen",
            Token = "v1/listen",
            Text =
                """{"type":"LISTEN","transID":"trans-office","data":{"hotphrase":true,"rules":["launch","globals/global_commands_launch"]}}"""
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            ConnectionId = "connection-kitchen",
            HostName = "192.168.7.142",
            Path = "/v1/listen",
            Kind = "neo-hub-listen",
            Token = "v1/listen",
            Binary = new byte[4096]
        });

        await _service.HandleMessageAsync(new WebSocketMessageEnvelope
        {
            ConnectionId = "connection-office",
            HostName = "192.168.7.142",
            Path = "/v1/listen",
            Kind = "neo-hub-listen",
            Token = "v1/listen",
            Binary = new byte[4096]
        });

        var sessionA = _store.FindSessionByToken("conn:connection-kitchen");
        var sessionB = _store.FindSessionByToken("conn:connection-office");
        Assert.NotNull(sessionA);
        Assert.NotNull(sessionB);
        Assert.NotSame(sessionA, sessionB);
        Assert.Equal("trans-kitchen", sessionA.TurnState.TransId);
        Assert.Equal("trans-office", sessionB.TurnState.TransId);
        Assert.True(sessionA.TurnState.SawListen);
        Assert.True(sessionB.TurnState.SawListen);
        Assert.Equal(4096, sessionA.TurnState.BufferedAudioBytes);
        Assert.Equal(4096, sessionB.TurnState.BufferedAudioBytes);
        Assert.True(sessionA.TurnState.AwaitingTurnCompletion);
        Assert.True(sessionB.TurnState.AwaitingTurnCompletion);
    }

    [Fact]
    public void HubBearerToken_StillSharesByToken()
    {
        var hubToken = _store.IssueHubToken("device-shared");

        var sessionA = _service.GetOrCreateSession(new WebSocketMessageEnvelope
        {
            ConnectionId = "connection-one",
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = hubToken
        });

        var sessionB = _service.GetOrCreateSession(new WebSocketMessageEnvelope
        {
            ConnectionId = "connection-two",
            HostName = "neo-hub.jibo.com",
            Path = "/listen",
            Kind = "neo-hub-listen",
            Token = hubToken
        });

        Assert.Same(sessionA, sessionB);
        Assert.Same(sessionA, _store.FindSessionByToken(hubToken));
    }

    private static string ReadReplyType(WebSocketReply reply)
    {
        using var payload = JsonDocument.Parse(reply.Text!);
        return payload.RootElement.GetProperty("type").GetString() ?? string.Empty;
    }

    private static string StripMarkup(string text)
    {
        var builder = new StringBuilder(text.Length);
        var inTag = false;

        foreach (var character in text)
        {
            switch (character)
            {
                case '<':
                    inTag = true;
                    continue;
                case '>':
                    inTag = false;
                    continue;
            }

            if (!inTag) builder.Append(character);
        }

        return builder.ToString();
    }

    internal static byte[] BuildOggFrame(byte headerType, string marker = "audio")
    {
        var frame = Enumerable.Range(0, 4300).Select(index => (byte)(index % 251)).ToArray();
        "OggS"u8.CopyTo(frame);
        frame[4] = 0;
        frame[5] = headerType;
        Encoding.ASCII.GetBytes(marker).CopyTo(frame, 32);
        return frame;
    }

    private sealed class StubWeatherReportProvider(
        WeatherReportSnapshot snapshot, WeatherReportSnapshot? tomorrow = null) : IWeatherReportProvider
    {
        public Task<WeatherReportSnapshot?> GetReportAsync(
            WeatherReportRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(request.IsTomorrow ? tomorrow ?? snapshot : (WeatherReportSnapshot?)snapshot);
        }
    }

    private sealed class StubNewsBriefingProvider(NewsBriefingSnapshot snapshot) : INewsBriefingProvider
    {
        public Task<NewsBriefingSnapshot?> GetBriefingAsync(
            NewsBriefingRequest request,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult<NewsBriefingSnapshot?>(snapshot);
        }
    }

    private sealed class LastItemRandomizer : IJiboRandomizer
    {
        public T Choose<T>(IReadOnlyList<T> items)
        {
            return items[^1];
        }
    }

    private sealed class FirstItemRandomizer : IJiboRandomizer
    {
        public T Choose<T>(IReadOnlyList<T> items)
        {
            return items[0];
        }
    }

    private sealed class RetryableBufferedAudioSttStrategy(
        string first, string alternate, bool candidateInFirstResponse, bool includeStandaloneDecoy)
        : ISttStrategy, IBufferedAudioSttRetry
    {
        public string Name => "retryable-buffered-audio";
        public int RetryCount { get; private set; }

        public bool CanHandle(TurnContext turn) => turn.Attributes.ContainsKey("bufferedAudioFrames");

        public Task<SttResult> TranscribeAsync(TurnContext turn, CancellationToken cancellationToken) =>
            Task.FromResult(new SttResult
            {
                Text = first,
                Provider = Name,
                Alternatives = candidateInFirstResponse
                    ? includeStandaloneDecoy
                        ? [new SttHypothesis("can you beat box", 0.81f), new SttHypothesis(alternate, 0.79f)]
                        : [new SttHypothesis(alternate, 0.79f)]
                    : []
            });

        public Task<SttResult?> TranscribeWithWiderSearchAsync(TurnContext turn, CancellationToken cancellationToken, bool applyAudioPreprocessing)
        {
            RetryCount++;
            return Task.FromResult<SttResult?>(new SttResult { Text = alternate, Provider = Name });
        }
    }

    private sealed class QueuedBufferedAudioSttStrategy(params string[] transcripts) : ISttStrategy
    {
        private readonly Queue<string> _transcripts = new(transcripts);

        public string Name => "queued-buffered-audio";
        public Func<int, Task>? BeforeTranscriptAsync { get; set; }
        public IReadOnlyList<SttHypothesis> FirstProbeAlternatives { get; init; } = [];

        public bool CanHandle(TurnContext turn)
        {
            return ReadBufferedAudioBytes(turn) > 0 && _transcripts.Count > 0;
        }

        public async Task<SttResult> TranscribeAsync(TurnContext turn, CancellationToken cancellationToken = default)
        {
            var probe = transcripts.Length - _transcripts.Count + 1;
            var text = _transcripts.Dequeue();
            if (BeforeTranscriptAsync is not null) await BeforeTranscriptAsync(probe);
            return new SttResult
            {
                Text = text,
                Provider = Name,
                Confidence = 0.75f,
                Alternatives = probe == 1 ? FirstProbeAlternatives : [],
                Locale = turn.Locale
            };
        }

        private static int ReadBufferedAudioBytes(TurnContext turn)
        {
            if (!turn.Attributes.TryGetValue("bufferedAudioBytes", out var bufferedAudioBytes)) return 0;

            return bufferedAudioBytes switch
            {
                int value => value,
                long value => (int)value,
                string value when int.TryParse(value, out var parsed) => parsed,
                _ => 0
            };
        }
    }

    private sealed class BlockingBufferedAudioSttStrategy(string transcript) : ISttStrategy
    {
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _transcriptionCount;

        public string Name => "blocking-buffered-audio";
        public Task Started => _started.Task;
        public int TranscriptionCount => Volatile.Read(ref _transcriptionCount);

        private readonly TaskCompletionSource _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool CanHandle(TurnContext turn)
        {
            return turn.Attributes.TryGetValue("bufferedAudioBytes", out var value) &&
                   value is int bytes &&
                   bytes > 0;
        }

        public async Task<SttResult> TranscribeAsync(
            TurnContext turn,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _transcriptionCount);
            _started.TrySetResult();
            await _release.Task.WaitAsync(cancellationToken);
            return new SttResult
            {
                Text = transcript,
                Provider = Name,
                Confidence = 0.95f,
                Locale = turn.Locale
            };
        }

        public void Release()
        {
            _release.TrySetResult();
        }
    }
}
