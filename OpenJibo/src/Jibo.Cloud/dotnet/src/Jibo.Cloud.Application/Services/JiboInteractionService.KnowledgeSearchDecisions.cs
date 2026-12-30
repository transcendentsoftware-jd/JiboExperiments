using Jibo.Cloud.Application.Abstractions;
using Jibo.Runtime.Abstractions;

namespace Jibo.Cloud.Application.Services;

public sealed partial class JiboInteractionService
{
    // Nimbus waits eight seconds for the cloud action after the thinking prelude.
    private static readonly TimeSpan NimbusSearchBudget = TimeSpan.FromSeconds(5);

    private async Task<JiboInteractionDecision> BuildChatFallbackDecisionAsync(
        TurnContext turn,
        JiboExperienceCatalog catalog,
        string transcript,
        string lowered,
        string? chitchatEmotion,
        string? preferredName,
        GreetingPresenceProfile greetingPresence,
        CancellationToken cancellationToken)
    {
        var command = NormalizeCommandPhrase(transcript);
        var request = TranscriptTextNormalizer.StripTrailingCourtesyWords(command);
        if (!PegasusQuipRoutes.IsTopicOpinionQuestion(request) &&
            ChitchatStateMachine.TryBuildChatEmotionDecision(
                lowered, catalog, randomizer, chitchatEmotion, preferredName) is { } emotion)
            return emotion;

        var searchFallback = PegasusQuipRoutes.ResolveSearchFallback(request);
        var isQuestion = TranscriptHeuristics.IsLikelyQuestion(transcript) || TranscriptHeuristics.IsLikelyQuestion(command);
        if (!isQuestion && searchFallback is null)
            return ChitchatStateMachine.BuildNotUnderstoodDecision(transcript);

        var isWhoWhatLookup = WikipediaLookupParser.TryParse(transcript, out _);
        var skipKnowledgeSearch = SkillListenOwnership.IsNonQuestionKnowledgeQuery(lowered);
        var robotAccount = RobotAccountSearchSession.Current;
        if (accountKnowledgeSearchService is null ||
            robotAccount is null ||
            accountSearchBackendResolver?.IsRobotVoiceEnabled(robotAccount.AccountId) != true)
            robotAccount = null;
        var willSearch =
            !skipKnowledgeSearch &&
            (isWhoWhatLookup || robotAccount is not null ||
             (knowledgeSearchService?.IsConfigured == true));

        if (willSearch)
            await EnsureSearchThinkingPreludeAsync(cancellationToken);

        using var searchDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (willSearch) searchDeadline.CancelAfter(NimbusSearchBudget);

        try
        {
            return await ResolveChatSearchAsync(turn, catalog, transcript, lowered, greetingPresence,
                searchFallback, isWhoWhatLookup, skipKnowledgeSearch, robotAccount, searchDeadline.Token);
        }
        catch (OperationCanceledException) when (searchDeadline.IsCancellationRequested &&
                                                 !cancellationToken.IsCancellationRequested)
        {
            return searchFallback is not null && PegasusQuipRoutes.GetMimId(searchFallback) is { } fallbackMim
                ? BuildSearchFallbackPerformance(turn, catalog, greetingPresence, searchFallback, fallbackMim)
                : ChitchatStateMachine.BuildKnowledgeSearchUnavailableDecision();
        }
    }

    private async Task<JiboInteractionDecision> ResolveChatSearchAsync(
        TurnContext turn,
        JiboExperienceCatalog catalog,
        string transcript,
        string lowered,
        GreetingPresenceProfile greetingPresence,
        string? searchFallback,
        bool isWhoWhatLookup,
        bool skipKnowledgeSearch,
        RobotAccountSearchSession? robotAccount,
        CancellationToken cancellationToken)
    {
        var wikipediaLookup = skipKnowledgeSearch
            ? null
            : await TryLookupWikipediaAsync(transcript, cancellationToken);
        if (IsWikipediaFound(wikipediaLookup))
            return BuildWikipediaFoundDecision(wikipediaLookup!);

        var searchDecision = skipKnowledgeSearch
            ? null
            : await TryBuildKnowledgeSearchDecisionAsync(transcript, cancellationToken, robotAccount);
        if (IsKnowledgeSearchFound(searchDecision))
            return searchDecision!;

        if (searchFallback is not null && PegasusQuipRoutes.GetMimId(searchFallback) is { } fallbackMim)
            return BuildSearchFallbackPerformance(turn, catalog, greetingPresence, searchFallback, fallbackMim);

        if (isWhoWhatLookup)
        {
            var wikipediaRecheck = await TryLookupWikipediaAsync(
                transcript,
                cancellationToken,
                bypassCache: true);
            if (IsWikipediaFound(wikipediaRecheck))
                return BuildWikipediaFoundDecision(wikipediaRecheck!);

            if (IsKnowledgeSearchUnavailable(searchDecision) ||
                wikipediaRecheck?.Outcome == WikipediaSummaryOutcome.Unavailable ||
                (searchDecision is null && wikipediaLookup?.Outcome == WikipediaSummaryOutcome.Unavailable))
                return ChitchatStateMachine.BuildKnowledgeSearchUnavailableDecision();

            return ChitchatStateMachine.BuildKnowledgeSearchNotFoundDecision(transcript);
        }

        if (searchDecision is not null)
            return searchDecision;

        if (LegacyMimScriptedReplyBuilder.TrySelectMimReply(catalog, randomizer, "chat",
                LegacyMimScriptedReplyBuilder.BuildScriptedContext(), null, "CC_Fallback", [], out var fallback))
            return ChitchatStateMachine.BuildChatErrorResponseDecision(fallback!.ReplyText, transcript) with
            {
                SkillPayload = LegacyMimDecisionMetadata.BuildSkillPayload(fallback)
            };

        return ChitchatStateMachine.BuildChatErrorResponseDecision(
            BuildGenericReply(catalog, transcript, lowered),
            transcript);
    }

    private JiboInteractionDecision BuildSearchFallbackPerformance(TurnContext turn, JiboExperienceCatalog catalog,
        GreetingPresenceProfile greetingPresence, string searchFallback, string fallbackMim)
    {
        var (speakerName, speakerIsLoopOwner) = ResolvePegasusReplySpeaker(turn, fallbackMim, greetingPresence);
        return BuildPerformanceDecision(catalog, searchFallback, "I couldn't find that information.",
            fallbackMim, speakerName: speakerName, speakerIsLoopOwner: speakerIsLoopOwner);
    }

    private async Task EnsureSearchThinkingPreludeAsync(CancellationToken cancellationToken)
    {
        if (turnProgressPublisher is null) return;

        // Flush EOS + non-final LISTEN (skillID=answer) so the robot remaps to Nimbus and
        // starts Thinking_Eye_Loop_01, then begin HTTP search. Never send an interim SKILL_ACTION.
        await turnProgressPublisher.PublishSearchThinkingPreludeAsync(cancellationToken);
    }

    private async Task<WikipediaSummaryResult?> TryLookupWikipediaAsync(
        string transcript,
        CancellationToken cancellationToken,
        bool bypassCache = false)
    {
        if (wikipediaSummaryProvider is null) return null;
        if (!WikipediaLookupParser.TryParse(transcript, out var subject) ||
            string.IsNullOrWhiteSpace(subject))
            return null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await wikipediaSummaryProvider.GetSummaryAsync(subject, cancellationToken, bypassCache)
                .WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return WikipediaSummaryResult.Unavailable();
        }
    }

    private async Task<JiboInteractionDecision> BuildRelativeCesAttendanceDecisionAsync(
        JiboExperienceCatalog catalog, PegasusQuipRoutes.CesAttendanceQuestion question,
        DateTimeOffset? referenceLocalTime, CancellationToken cancellationToken)
    {
        var year = (referenceLocalTime ?? DateTimeOffset.UtcNow).Year + question.YearOffset;
        if (question.YearOffset < 0 && !question.IsForecast && year is 2017 or 2018)
            return BuildPerformanceDecision(catalog, $"robot_ces_attendance_{year}",
                $"I don't have a verified attendance figure for C E S in {year}.", $"JF_CESAttendeeCount{year}",
                referenceLocalTime);

        var query = question.IsForecast
            ? $"What is the expected attendance at CES in {year}?"
            : $"How many people attended CES in {year}?";
        if (knowledgeSearchService?.IsConfigured == true)
            await EnsureSearchThinkingPreludeAsync(cancellationToken);

        var decision = await TryBuildKnowledgeSearchDecisionAsync(query, cancellationToken);
        return IsKnowledgeSearchFound(decision)
            ? decision!
            : new JiboInteractionDecision(PegasusQuipRoutes.RelativeCesAttendanceIntent,
                question.IsForecast
                    ? $"I couldn't find an attendance estimate for C E S in {year}."
                    : $"I couldn't find a verified attendance figure for C E S in {year}.");
    }

    private async Task<JiboInteractionDecision?> TryBuildKnowledgeSearchDecisionAsync(
        string transcript,
        CancellationToken cancellationToken,
        RobotAccountSearchSession? robotAccount = null)
    {
        if (robotAccount is null && knowledgeSearchService?.IsConfigured != true)
            return null;

        var query = NormalizeCommandPhrase(transcript).Trim();
        if (string.IsNullOrWhiteSpace(query)) return null;
        if (SkillListenOwnership.IsNonQuestionKnowledgeQuery(query)) return null;

        KnowledgeSearchResult? result;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (robotAccount is null)
                result = await knowledgeSearchService!.SearchAsync(query, cancellationToken).WaitAsync(cancellationToken);
            else
            {
                if (!await robotAccount.IsCurrentAsync(cancellationToken))
                    return ChitchatStateMachine.BuildKnowledgeSearchUnavailableDecision();

                result = await accountKnowledgeSearchService!.SearchForAccountAsync(
                    robotAccount.AccountId, query, cancellationToken).WaitAsync(cancellationToken);
                if (!await robotAccount.IsCurrentAsync(cancellationToken))
                    return ChitchatStateMachine.BuildKnowledgeSearchUnavailableDecision();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return ChitchatStateMachine.BuildKnowledgeSearchUnavailableDecision();
        }

        if (result is null)
            return ChitchatStateMachine.BuildKnowledgeSearchUnavailableDecision();

        return result.Outcome switch
        {
            KnowledgeSearchOutcome.Found when !string.IsNullOrWhiteSpace(result.AnswerText) =>
                ChitchatStateMachine.BuildKnowledgeSearchResponseDecision(
                    KnowledgeSearchSpokenReplyFormatter.FormatReply(result.AnswerText, result.BackendKind)),
            KnowledgeSearchOutcome.Unavailable or KnowledgeSearchOutcome.BudgetLimitReached =>
                ChitchatStateMachine.BuildKnowledgeSearchUnavailableDecision(),
            _ => ChitchatStateMachine.BuildKnowledgeSearchNotFoundDecision(transcript)
        };
    }

    private static bool IsWikipediaFound(WikipediaSummaryResult? result) =>
        result?.Outcome == WikipediaSummaryOutcome.Found &&
        !string.IsNullOrWhiteSpace(result.Summary);

    private static JiboInteractionDecision BuildWikipediaFoundDecision(WikipediaSummaryResult result) =>
        ChitchatStateMachine.BuildKnowledgeSearchResponseDecision(
            KnowledgeSearchSpokenReplyFormatter.FormatReply(result.Summary!, SearchBackendKind.Wikipedia));

    private static bool IsKnowledgeSearchFound(JiboInteractionDecision? decision) =>
        decision is not null &&
        string.Equals(decision.IntentName, "knowledge_search", StringComparison.OrdinalIgnoreCase);

    private static bool IsKnowledgeSearchUnavailable(JiboInteractionDecision? decision) =>
        decision is not null &&
        string.Equals(decision.IntentName, "knowledge_search_unavailable", StringComparison.OrdinalIgnoreCase);
}
