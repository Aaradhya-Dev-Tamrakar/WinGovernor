using System;
using System.Collections.Generic;

namespace WinGovernor.Models
{
    public static class StorageAdvisorConstants
    {
        public const string DefaultBaseUrl = "https://api.openai.com/v1";
        public const string DefaultModel = "gpt-4o-mini";
        public const int DefaultMaxGroupsPerRequest = 10;
        public const int MinGroupsPerRequest = 1;
        public const int MaxGroupsPerRequest = 25;

        public const string ConsentDisclosure =
            "When you explicitly run the AI Advisor, WinGovernor sends ONLY aggregate metadata for Unknown " +
            "top-level groups to your configured OpenAI-compatible endpoint: relative group label, current " +
            "owner, role, logical byte size, and file count. File contents, absolute paths, usernames, " +
            "credentials, and excluded entries are never sent.";
    }

    public sealed record StorageAdvisorSettings(
        bool Enabled,
        bool ConsentAccepted,
        string BaseUrl,
        string Model,
        int MaxGroupsPerRequest)
    {
        public static StorageAdvisorSettings Default { get; } = new(
            Enabled: false,
            ConsentAccepted: false,
            BaseUrl: StorageAdvisorConstants.DefaultBaseUrl,
            Model: StorageAdvisorConstants.DefaultModel,
            MaxGroupsPerRequest: StorageAdvisorConstants.DefaultMaxGroupsPerRequest);

        public int EffectiveMaxGroupsPerRequest =>
            Math.Clamp(
                MaxGroupsPerRequest,
                StorageAdvisorConstants.MinGroupsPerRequest,
                StorageAdvisorConstants.MaxGroupsPerRequest);
    }

    public sealed record StorageAdvisorGroupInput(
        string RelativeLabel,
        string Owner,
        StorageArtifactRole Role,
        long LogicalBytes,
        long FileCount);

    public sealed record StorageAdvisorSuggestion(
        string RelativeLabel,
        string Summary,
        string SuggestedAction);

    public sealed record StorageAdvisorResult(
        bool Succeeded,
        bool Skipped,
        string Message,
        int SentCount,
        int CappedCount,
        IReadOnlyList<StorageAdvisorSuggestion> Suggestions)
    {
        public static StorageAdvisorResult Skip(string message, int totalUnknown = 0) =>
            new(
                Succeeded: false,
                Skipped: true,
                Message: message,
                SentCount: 0,
                CappedCount: Math.Max(0, totalUnknown),
                Suggestions: Array.Empty<StorageAdvisorSuggestion>());

        public static StorageAdvisorResult Fail(string message, int sentCount = 0, int cappedCount = 0) =>
            new(
                Succeeded: false,
                Skipped: false,
                Message: message,
                SentCount: sentCount,
                CappedCount: cappedCount,
                Suggestions: Array.Empty<StorageAdvisorSuggestion>());
    }

    public sealed record StorageAdvisorTestResult(
        bool Succeeded,
        int? StatusCode,
        string Message);
}
