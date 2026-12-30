using System.Text.Json;
using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Application.Services;
using Jibo.Cloud.Domain.Models;
using Jibo.Cloud.Infrastructure.Content;
using Jibo.Cloud.Infrastructure.Persistence;
using Jibo.Runtime.Abstractions;

namespace Jibo.Cloud.Tests.Application;

public sealed class KnowledgeSearchSocketMappingTests
{
    [Fact]
    public void Map_AutoFinalizedStop_LeavesTheGlobalCommandWithTheRobot()
    {
        var plan = new ResponsePlan
        {
            IntentName = "stop",
            Actions =
            {
                new SpeakAction { Sequence = 0, Text = "Stopping.", Voice = "griffin" },
                new InvokeNativeSkillAction
                {
                    Sequence = 1,
                    SkillName = "@be/idle",
                    Payload = new Dictionary<string, object?>
                    {
                        ["skillId"] = "@be/idle",
                        ["globalIntent"] = "stop",
                        ["nluDomain"] = "global_commands"
                    }
                }
            }
        };
        var turn = new TurnContext
        {
            NormalizedTranscript = "stop",
            Attributes = new Dictionary<string, object?>
            {
                ["transID"] = "trans-stop",
                ["messageType"] = "AUTO_FINALIZE",
                ["listenRules"] = new[] { "launch", "globals/global_commands_launch" }
            }
        };

        var replies = ResponsePlanToSocketMessagesMapper.Map(plan, turn, new CloudSession(), emitSkillActions: true);
        Assert.Equal(2, replies.Count);
        using var listen = JsonDocument.Parse(replies[0].Text!);
        using var eos = JsonDocument.Parse(replies[1].Text!);
        Assert.Equal("LISTEN", listen.RootElement.GetProperty("type").GetString());
        Assert.Equal("EOS", eos.RootElement.GetProperty("type").GetString());
        var data = listen.RootElement.GetProperty("data");
        Assert.Equal("stop", data.GetProperty("nlu").GetProperty("intent").GetString());
        Assert.Equal("global_commands", data.GetProperty("nlu").GetProperty("domain").GetString());
        var match = data.GetProperty("match");
        Assert.Equal(JsonValueKind.Null, match.GetProperty("skillID").ValueKind);
        Assert.Equal(JsonValueKind.Null, match.GetProperty("cloudSkill").ValueKind);
    }

    [Fact]
    public void Map_KnowledgeSearch_UsesPegasusAnswerMatchWithoutCloudSkillOnWire()
    {
        var plan = new ResponsePlan
        {
            IntentName = "knowledge_search",
            Actions =
            {
                new SpeakAction
                {
                    Sequence = 0,
                    Text = "According to wikipedia dot org. James Abram Garfield was the 20th president.",
                    Voice = "griffin"
                },
                new InvokeNativeSkillAction
                {
                    Sequence = 1,
                    SkillName = "chitchat-skill",
                    Payload = new Dictionary<string, object?>
                    {
                        ["cloudSkill"] = SearchThinkingPreludeFactory.AnswerSkillId
                    }
                }
            }
        };
        var turn = new TurnContext
        {
            NormalizedTranscript = "who is james garfield",
            Attributes = new Dictionary<string, object?>
            {
                ["transID"] = "trans-knowledge",
                ["messageType"] = "LISTEN",
                ["listenRules"] = new[] { "launch" }
            }
        };

        var replies = ResponsePlanToSocketMessagesMapper.Map(plan, turn, new CloudSession(), emitSkillActions: true);
        Assert.Equal("EOS", JsonDocument.Parse(replies[0].Text!).RootElement.GetProperty("type").GetString());
        Assert.Equal("LISTEN", JsonDocument.Parse(replies[1].Text!).RootElement.GetProperty("type").GetString());

        using var listen = JsonDocument.Parse(replies[1].Text!);
        Assert.False(listen.RootElement.GetProperty("final").GetBoolean());

        var match = listen.RootElement.GetProperty("data").GetProperty("match");
        Assert.Equal(SearchThinkingPreludeFactory.AnswerSkillId, match.GetProperty("skillID").GetString());
        Assert.False(match.GetProperty("onRobot").GetBoolean());
        Assert.True(match.GetProperty("launch").GetBoolean());
        Assert.False(match.TryGetProperty("cloudSkill", out _));

        var skillAction = replies
            .Select(reply => reply.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => JsonDocument.Parse(text!))
            .First(document => document.RootElement.GetProperty("type").GetString() == "SKILL_ACTION");
        var esml = skillAction.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp")
            .GetProperty("config")
            .GetProperty("play")
            .GetProperty("esml")
            .GetString();

        Assert.DoesNotContain("Thinking_Eye_Loop_01", esml, StringComparison.Ordinal);
        Assert.Contains("According to wikipedia dot org.", esml, StringComparison.Ordinal);
    }

    [Fact]
    public void Map_KnowledgeSearch_AfterPrelude_SkipsDuplicateListenAndEos()
    {
        var plan = new ResponsePlan
        {
            IntentName = "knowledge_search",
            Actions =
            {
                new SpeakAction
                {
                    Sequence = 0,
                    Text = "According to wikipedia dot org. James Abram Garfield was the 20th president.",
                    Voice = "griffin"
                },
                new InvokeNativeSkillAction
                {
                    Sequence = 1,
                    SkillName = "chitchat-skill",
                    Payload = new Dictionary<string, object?>
                    {
                        ["cloudSkill"] = SearchThinkingPreludeFactory.AnswerSkillId
                    }
                }
            }
        };
        var session = new CloudSession();
        session.Metadata[SearchThinkingPreludeFactory.PreludeMetadataKey] = "trans-knowledge";
        var turn = new TurnContext
        {
            NormalizedTranscript = "who is james garfield",
            Attributes = new Dictionary<string, object?>
            {
                ["transID"] = "trans-knowledge",
                ["messageType"] = "LISTEN",
                ["listenRules"] = new[] { "launch" }
            }
        };

        var replies = ResponsePlanToSocketMessagesMapper.Map(plan, turn, session, emitSkillActions: true);
        var types = replies
            .Select(reply => reply.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => JsonDocument.Parse(text!).RootElement.GetProperty("type").GetString())
            .ToArray();

        Assert.DoesNotContain("LISTEN", types);
        Assert.DoesNotContain("EOS", types);
        Assert.Contains("SKILL_ACTION", types);
    }

    [Fact]
    public void Map_KnowledgeSearch_PreservesLiteralQuotesInSpokenEsmlText()
    {
        var plan = new ResponsePlan
        {
            IntentName = "knowledge_search",
            Actions =
            {
                new SpeakAction
                {
                    Sequence = 0,
                    Text = "According to wolf ram alpha. The definition of \"our\" is possessive.",
                    Voice = "griffin"
                },
                new InvokeNativeSkillAction
                {
                    Sequence = 1,
                    SkillName = "chitchat-skill",
                    Payload = new Dictionary<string, object?>
                    {
                        ["cloudSkill"] = SearchThinkingPreludeFactory.AnswerSkillId
                    }
                }
            }
        };
        var turn = new TurnContext
        {
            NormalizedTranscript = "define our",
            Attributes = new Dictionary<string, object?>
            {
                ["transID"] = "trans-knowledge-quotes",
                ["messageType"] = "LISTEN",
                ["listenRules"] = new[] { "launch" }
            }
        };

        var replies = ResponsePlanToSocketMessagesMapper.Map(
            plan,
            turn,
            new CloudSession(),
            emitSkillActions: true);
        using var skillAction = replies
            .Select(reply => reply.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => JsonDocument.Parse(text!))
            .First(document => document.RootElement.GetProperty("type").GetString() == "SKILL_ACTION");
        var esml = skillAction.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp")
            .GetProperty("config")
            .GetProperty("play")
            .GetProperty("esml")
            .GetString();

        Assert.Contains("\"our\"", esml, StringComparison.Ordinal);
        Assert.DoesNotContain("&quot;", esml, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("& quot ;", esml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Map_KnowledgeSearchNotFound_ShowsHeardTranscriptOnDisplay()
    {
        var plan = new ResponsePlan
        {
            IntentName = "knowledge_search_not_found",
            Actions =
            {
                new SpeakAction
                {
                    Sequence = 0,
                    Text = "I can't find anything.",
                    Voice = "griffin"
                },
                new InvokeNativeSkillAction
                {
                    Sequence = 1,
                    SkillName = "chitchat-skill",
                    Payload = new Dictionary<string, object?>
                    {
                        ["cloudSkill"] = SearchThinkingPreludeFactory.AnswerSkillId
                    }
                }
            }
        };
        var turn = new TurnContext
        {
            NormalizedTranscript = "who is zzxxyyqq",
            Attributes = new Dictionary<string, object?>
            {
                ["transID"] = "trans-not-found",
                ["messageType"] = "LISTEN",
                ["listenRules"] = new[] { "launch" }
            }
        };

        var replies = ResponsePlanToSocketMessagesMapper.Map(plan, turn, new CloudSession(), emitSkillActions: true);
        var listen = replies
            .Select(reply => reply.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => JsonDocument.Parse(text!))
            .First(document => document.RootElement.GetProperty("type").GetString() == "LISTEN");

        Assert.Equal(
            "who is zzxxyyqq",
            listen.RootElement.GetProperty("data").GetProperty("asr").GetProperty("text").GetString());
        Assert.Equal(
            SearchThinkingPreludeFactory.AnswerSkillId,
            listen.RootElement.GetProperty("data").GetProperty("match").GetProperty("skillID").GetString());

        var skillAction = replies
            .Select(reply => reply.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => JsonDocument.Parse(text!))
            .First(document => document.RootElement.GetProperty("type").GetString() == "SKILL_ACTION");
        var display = skillAction.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp")
            .GetProperty("config")
            .GetProperty("display");
        var labelText = display
            .GetProperty("view")
            .GetProperty("data")
            .GetProperty("componentConfigs")[0]
            .GetProperty("text")
            .GetString();

        Assert.Equal("\"who is zzxxyyqq\"", labelText);
        Assert.Equal(
            "global_not_matched_text",
            display.GetProperty("view").GetProperty("data").GetProperty("viewConfig").GetProperty("id").GetString());
        Assert.False(display.GetProperty("view").GetProperty("pause").GetBoolean());
    }

    [Fact]
    public void Map_NotUnderstood_ShowsHeardTranscriptOnDisplay()
    {
        var plan = new ResponsePlan
        {
            IntentName = "not_understood",
            Actions =
            {
                new SpeakAction
                {
                    Sequence = 0,
                    Text = "I don't understand.",
                    Voice = "griffin"
                }
            }
        };
        var turn = new TurnContext
        {
            NormalizedTranscript = "Gling lang gone",
            Attributes = new Dictionary<string, object?>
            {
                ["transID"] = "trans-not-understood",
                ["messageType"] = "LISTEN",
                ["listenRules"] = new[] { "launch" }
            }
        };

        var replies = ResponsePlanToSocketMessagesMapper.Map(plan, turn, new CloudSession(), emitSkillActions: true);
        var skillAction = replies
            .Select(reply => reply.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => JsonDocument.Parse(text!))
            .First(document => document.RootElement.GetProperty("type").GetString() == "SKILL_ACTION");
        var display = skillAction.RootElement
            .GetProperty("data")
            .GetProperty("action")
            .GetProperty("config")
            .GetProperty("jcp")
            .GetProperty("config")
            .GetProperty("display");
        var labelText = display
            .GetProperty("view")
            .GetProperty("data")
            .GetProperty("componentConfigs")[0]
            .GetProperty("text")
            .GetString();

        Assert.Equal("\"Gling lang gone\"", labelText);
        Assert.Equal(
            "global_not_matched_text",
            display.GetProperty("view").GetProperty("data").GetProperty("viewConfig").GetProperty("id").GetString());
        Assert.False(display.GetProperty("view").GetProperty("pause").GetBoolean());
    }
}

public sealed class SearchThinkingPreludeFactoryTests
{
    [Fact]
    public void CreateListenAndEos_MatchesPegasusAnswerWireShape()
    {
        var replies = SearchThinkingPreludeFactory.CreateListenAndEos(
            "trans-123",
            "who is james garfield",
            ["launch"]);

        Assert.Equal(2, replies.Count);
        using var eos = JsonDocument.Parse(replies[0].Text!);
        using var listen = JsonDocument.Parse(replies[1].Text!);
        Assert.Equal("EOS", eos.RootElement.GetProperty("type").GetString());
        Assert.Equal("LISTEN", listen.RootElement.GetProperty("type").GetString());
        Assert.False(listen.RootElement.GetProperty("final").GetBoolean());

        var match = listen.RootElement.GetProperty("data").GetProperty("match");
        Assert.Equal(SearchThinkingPreludeFactory.AnswerSkillId, match.GetProperty("skillID").GetString());
        Assert.False(match.GetProperty("onRobot").GetBoolean());
        Assert.True(match.GetProperty("launch").GetBoolean());
        Assert.False(match.TryGetProperty("cloudSkill", out _));
    }
}

public sealed class AmbientTurnProgressPublisherTests
{
    [Fact]
    public async Task PublishSearchThinkingPreludeAsync_SendsEosThenListenOnce()
    {
        var sent = new List<string>();
        var session = new CloudSession();
        var turn = new TurnContext
        {
            NormalizedTranscript = "who is james garfield",
            Attributes = new Dictionary<string, object?>
            {
                ["transID"] = "trans-abc",
                ["listenRules"] = new[] { "launch" }
            }
        };
        var publisher = new AmbientTurnProgressPublisher();

        using (AmbientTurnProgressPublisher.Begin((reply, _) =>
               {
                   sent.Add(reply.Text ?? string.Empty);
                   return Task.CompletedTask;
               }))
        {
            AmbientTurnProgressPublisher.BindTurn(turn, session);
            await publisher.PublishSearchThinkingPreludeAsync();
            await publisher.PublishSearchThinkingPreludeAsync();
        }

        Assert.Equal(2, sent.Count);
        Assert.Contains("EOS", sent[0], StringComparison.Ordinal);
        Assert.Contains("LISTEN", sent[1], StringComparison.Ordinal);
        Assert.Contains("\"skillID\":\"answer\"", sent[1], StringComparison.Ordinal);
        Assert.DoesNotContain("cloudSkill", sent[1], StringComparison.Ordinal);
        Assert.DoesNotContain("SKILL_ACTION", string.Join('\n', sent), StringComparison.Ordinal);
    }
}

public sealed class SearchThinkingOrderingTests
{
    [Theory]
    [InlineData(true, true, false, false, 1, 0, "knowledge_search")]
    [InlineData(false, true, false, false, 0, 1, "knowledge_search")]
    [InlineData(true, false, false, false, 0, 1, "knowledge_search")]
    [InlineData(true, true, true, false, 0, 0, "knowledge_search_unavailable")]
    [InlineData(true, true, false, true, 1, 0, "knowledge_search_unavailable")]
    public async Task BuildDecisionAsync_OnlyUsesAccountSearchWithCurrentOptedInRobotOwnership(
        bool voiceEnabled, bool trustedSocket, bool transferBefore, bool transferDuring,
        int accountCalls, int sharedCalls, string expectedIntent)
    {
        var store = new InMemoryCloudStateStore();
        var device = store.GetOrCreateDevice("test-listen-device", null, null);
        var owner = store.CreateUser("search-owner@example.invalid", "password123", null, null)!;
        var nextOwner = store.CreateUser("next-owner@example.invalid", "password123", null, null)!;
        var link = store.LinkUserToDevice(owner.Id, device.DeviceId, "test");
        void Transfer() => store.LinkUserToDevice(nextOwner.Id, device.DeviceId, "test-transfer");
        var search = new RecordingRobotSearch(voiceEnabled, transferDuring ? Transfer : null);
        var service = new JiboInteractionService(
            new JiboExperienceContentCache(new InMemoryJiboExperienceContentRepository()),
            new FirstItemRandomizer(), new InMemoryPersonalMemoryStore(),
            knowledgeSearchService: search,
            accountKnowledgeSearchService: search,
            accountSearchBackendResolver: search);
        using var scope = RobotAccountSearchSession.Bind(trustedSocket
            ? new RobotAccountSearchSession(store, link, _ => Task.FromResult(true), CancellationToken.None)
            : null);
        if (transferBefore) Transfer();

        var decision = await service.BuildDecisionAsync(new TurnContext
        {
            RawTranscript = "Who is Andrew Garfield?",
            NormalizedTranscript = "Who is Andrew Garfield?",
            DeviceId = device.DeviceId,
            Attributes = new Dictionary<string, object?> { ["accountId"] = nextOwner.Id }
        });

        Assert.Equal(expectedIntent, decision.IntentName);
        Assert.Equal(sharedCalls, search.SharedCalls);
        Assert.Equal(accountCalls, search.Accounts.Count);
        Assert.All(search.Accounts, id => Assert.Equal(owner.Id, id));
    }

    private sealed class RecordingRobotSearch(bool voiceEnabled, Action? duringAccountSearch)
        : IKnowledgeSearchService, IAccountKnowledgeSearchService, IAccountSearchBackendResolver
    {
        public int SharedCalls { get; private set; }
        public List<string> Accounts { get; } = [];
        public bool IsConfigured => true;
        public SearchBackendSpec? Resolve(string authenticatedAccountId) => null;
        public bool IsRobotVoiceEnabled(string authenticatedAccountId) => voiceEnabled;

        public Task<KnowledgeSearchResult?> SearchAsync(string query, CancellationToken cancellationToken = default)
        {
            SharedCalls++;
            return Task.FromResult<KnowledgeSearchResult?>(new("Shared answer.", SearchBackendKind.ChatGPT));
        }

        public Task<KnowledgeSearchResult?> SearchForAccountAsync(
            string authenticatedAccountId, string query, CancellationToken cancellationToken = default)
        {
            Accounts.Add(authenticatedAccountId);
            duringAccountSearch?.Invoke();
            return Task.FromResult<KnowledgeSearchResult?>(new("Account answer.", SearchBackendKind.ChatGPT));
        }
    }

    [Fact]
    public async Task BuildDecisionAsync_PublishesPreludeBeforeWikipediaLookup()
    {
        var progress = new CapturingTurnProgressPublisher();
        var wikipedia = new OrderingWikipediaSummaryProvider(
            WikipediaSummaryResult.Found(
                "James Abram Garfield was the 20th president of the United States."),
            onLookup: () => progress.PublishCount);
        var service = CreateService(
            wikipediaSummaryProvider: wikipedia,
            turnProgressPublisher: progress);

        var decision = await service.BuildDecisionAsync(new TurnContext
        {
            RawTranscript = "Who is James Garfield",
            NormalizedTranscript = "Who is James Garfield"
        });

        Assert.Equal("knowledge_search", decision.IntentName);
        Assert.Equal(1, progress.PublishCount);
        Assert.Equal(1, wikipedia.PublishCountSeenAtLookup);
        Assert.Equal("answer", decision.SkillPayload?["cloudSkill"]?.ToString());
    }

    [Theory]
    [InlineData("enthusiastic", "0.88", "1.12", "registeredDeviceId", "device-voice")]
    [InlineData("sheepish", "1.12", "0.92", "registeredRobotId", "robot-voice")]
    public async Task SavedSpeechStyle_WrapsGeneratedAnswersButNeverAuthoredSpeech(
        string style, string duration, string pitch, string registrationKey, string registrationId)
    {
        var store = new InMemoryCloudStateStore();
        var memory = new InMemoryPersonalMemoryStore();
        store.UpsertDevice(new DeviceRegistration { DeviceId = "device-voice", RobotId = "robot-voice" });
        var owner = store.CreateUser("voice-owner@example.invalid", "test-password", null, null)!;
        var link = store.LinkUserToDevice(owner.Id, "device-voice", "test");
        RobotSpeechStylePreference.Save(memory, link, style);
        var wiki = new OrderingWikipediaSummaryProvider(
            WikipediaSummaryResult.Found("James Garfield's work included teaching."), () => 0);
        var service = new JiboInteractionService(
            new JiboExperienceContentCache(new InMemoryJiboExperienceContentRepository()),
            new FirstItemRandomizer(), memory, cloudStateStore: store, wikipediaSummaryProvider: wiki);
        var session = new CloudSession
        {
            DeviceId = "runtime-voice",
            Metadata = new Dictionary<string, object?>
            {
                [registrationKey] = registrationId
            }
        };
        session.TurnState.TransId = "trans-voice";
        session.TurnState.ListenRules = ["launch"];
        var turn = ProtocolToTurnContextMapper.MapListenMessage(new WebSocketMessageEnvelope
        {
            Text = """{"data":{"text":"Who is James Garfield"}}"""
        }, session, "LISTEN");

        var decision = await service.BuildDecisionAsync(turn);
        Assert.Equal("knowledge_search", decision.IntentName);
        Assert.Equal(style, decision.SkillPayload!["speechStyle"]);
        var plan = new ResponsePlan
        {
            IntentName = decision.IntentName,
            Actions =
            {
                new SpeakAction { Sequence = 0, Text = decision.ReplyText, Voice = "griffin" },
                new InvokeNativeSkillAction
                {
                    Sequence = 1, SkillName = decision.SkillName!, Payload = decision.SkillPayload
                }
            }
        };

        var replies = ResponsePlanToSocketMessagesMapper.Map(plan, turn, new CloudSession(), emitSkillActions: true);
        using var playback = JsonDocument.Parse(replies.Last(reply => reply.Text!.Contains("SKILL_ACTION")).Text!);
        var esml = playback.RootElement.GetProperty("data").GetProperty("action").GetProperty("config")
            .GetProperty("jcp").GetProperty("config").GetProperty("play").GetProperty("esml").GetString();
        Assert.Contains($"<style set='{style}'><duration stretch='{duration}'><pitch mult='{pitch}'>", esml);
        Assert.Contains("Garfield's", esml);

        var preview = await service.BuildDecisionAsync(new TurnContext
        {
            RawTranscript = "preview your sheepish voice",
            NormalizedTranscript = "preview your sheepish voice",
            Attributes = turn.Attributes
        });
        Assert.Contains("set='sheepish'", Assert.IsType<string>(preview.SkillPayload!["esml"]));
        Assert.False(preview.SkillPayload.ContainsKey("speechStyle"));

        RobotSpeechStylePreference.Save(memory, link, RobotSpeechStylePreference.Default);
        var defaultReply = await service.BuildDecisionAsync(turn);
        Assert.False(defaultReply.SkillPayload!.ContainsKey("speechStyle"));
    }

    [Fact]
    public async Task StalledSearch_ReturnsTerminalAnswerBeforeNimbusTimeout()
    {
        var progress = new CapturingTurnProgressPublisher();
        var service = CreateService(new StalledWikipediaSummaryProvider(), turnProgressPublisher: progress);

        var decision = await service.BuildDecisionAsync(new TurnContext
        {
            RawTranscript = "Who is Andrew Garfield?",
            NormalizedTranscript = "Who is Andrew Garfield?"
        }).WaitAsync(TimeSpan.FromSeconds(8));

        Assert.Equal(1, progress.PublishCount);
        Assert.Equal("knowledge_search_unavailable", decision.IntentName);
        Assert.Equal("answer", decision.SkillPayload?["cloudSkill"]);
    }

    private static JiboInteractionService CreateService(
        IWikipediaSummaryProvider? wikipediaSummaryProvider = null,
        IKnowledgeSearchService? knowledgeSearchService = null,
        ITurnProgressPublisher? turnProgressPublisher = null)
    {
        return new JiboInteractionService(
            new JiboExperienceContentCache(new InMemoryJiboExperienceContentRepository()),
            new FirstItemRandomizer(),
            new InMemoryPersonalMemoryStore(),
            wikipediaSummaryProvider: wikipediaSummaryProvider,
            knowledgeSearchService: knowledgeSearchService,
            turnProgressPublisher: turnProgressPublisher);
    }

    private sealed class CapturingTurnProgressPublisher : ITurnProgressPublisher
    {
        public int PublishCount { get; private set; }

        public Task PublishAsync(WebSocketReply reply, CancellationToken cancellationToken = default)
        {
            PublishCount += 1;
            return Task.CompletedTask;
        }

        public Task PublishSearchThinkingPreludeAsync(CancellationToken cancellationToken = default)
        {
            PublishCount += 1;
            return Task.CompletedTask;
        }
    }

    private sealed class OrderingWikipediaSummaryProvider(
        WikipediaSummaryResult result,
        Func<int> onLookup) : IWikipediaSummaryProvider
    {
        public int PublishCountSeenAtLookup { get; private set; }

        public Task<WikipediaSummaryResult> GetSummaryAsync(
            string subject,
            CancellationToken cancellationToken = default,
            bool bypassCache = false)
        {
            PublishCountSeenAtLookup = onLookup();
            return Task.FromResult(result);
        }
    }

    private sealed class StalledWikipediaSummaryProvider : IWikipediaSummaryProvider
    {
        public Task<WikipediaSummaryResult> GetSummaryAsync(
            string subject, CancellationToken cancellationToken = default, bool bypassCache = false) =>
            new TaskCompletionSource<WikipediaSummaryResult>(TaskCreationOptions.RunContinuationsAsynchronously).Task;
    }

    private sealed class FirstItemRandomizer : IJiboRandomizer
    {
        public T Choose<T>(IReadOnlyList<T> items) => items[0];
    }
}
