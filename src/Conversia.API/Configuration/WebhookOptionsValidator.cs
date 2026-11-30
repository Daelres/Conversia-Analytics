using Conversia.Infrastructure.Configuration;

namespace Conversia.API.Configuration;

/// <summary>The validated <c>Webhooks</c> section of the endpoint.</summary>
/// <param name="HistoryImportMaxBodyBytes">
/// The body limit of a channel that imports its shared history (docs/WEBHOOKS.md, "History import"): a history chunk of thousands of messages
/// is far over <paramref name="MaxBodyBytes"/>, and a refused one would be refused on every retry. At least <paramref name="MaxBodyBytes"/>.
/// </param>
public sealed record WebhookEndpointOptions(int MaxBodyBytes, int FailedAuthRateLimitPerMinute, int ChannelRateLimitPerMinute, int HistoryImportMaxBodyBytes)
{
    public const string SectionName = "Webhooks";
    public const string MaxBodyBytesKey = SectionName + ":MaxBodyBytes";
    public const string FailedAuthRateLimitPerMinuteKey = SectionName + ":FailedAuthRateLimitPerMinute";
    public const string ChannelRateLimitPerMinuteKey = SectionName + ":ChannelRateLimitPerMinute";
    public const string HistoryImportMaxBodyBytesKey = SectionName + ":HistoryImportMaxBodyBytes";

    /// <summary>The highest either body limit may be configured to.</summary>
    public const int MaxConfigurableBodyBytes = 16 * 1024 * 1024;

    public static WebhookEndpointOptions Default { get; } = new(
        MaxBodyBytes: 1_048_576, FailedAuthRateLimitPerMinute: 60, ChannelRateLimitPerMinute: 6000, HistoryImportMaxBodyBytes: 8 * 1_048_576);

    /// <summary>The body limit of a delivery to a channel, by whether it imports its history.</summary>
    public int MaxBodyBytesFor(bool historyImportEnabled) => historyImportEnabled ? HistoryImportMaxBodyBytes : MaxBodyBytes;
}

/// <summary>Fails fast at startup (<see cref="InvalidOperationException"/> naming the key) on an invalid <c>Webhooks</c> section.</summary>
public static class WebhookOptionsValidator
{
    public static WebhookEndpointOptions GetValidatedEndpointOptions(IConfiguration configuration)
    {
        var defaults = WebhookEndpointOptions.Default;
        var maxBody = ReadInt(configuration, WebhookEndpointOptions.MaxBodyBytesKey, defaults.MaxBodyBytes, 1024, WebhookEndpointOptions.MaxConfigurableBodyBytes);
        // Never below the regular limit: an importing channel must accept at least what any other channel accepts.
        var historyBody = ReadInt(
            configuration, WebhookEndpointOptions.HistoryImportMaxBodyBytesKey, Math.Max(defaults.HistoryImportMaxBodyBytes, maxBody), maxBody,
            WebhookEndpointOptions.MaxConfigurableBodyBytes);
        return new WebhookEndpointOptions(
            MaxBodyBytes: maxBody,
            FailedAuthRateLimitPerMinute: ReadInt(configuration, WebhookEndpointOptions.FailedAuthRateLimitPerMinuteKey, defaults.FailedAuthRateLimitPerMinute, 1, int.MaxValue),
            ChannelRateLimitPerMinute: ReadInt(configuration, WebhookEndpointOptions.ChannelRateLimitPerMinuteKey, defaults.ChannelRateLimitPerMinute, 1, int.MaxValue),
            HistoryImportMaxBodyBytes: historyBody);
    }

    public static WebhookProcessingOptions GetValidatedProcessingOptions(IConfiguration configuration)
    {
        var defaults = WebhookProcessingOptions.Default;
        return new WebhookProcessingOptions(
            Enabled: ReadBool(configuration, WebhookProcessingOptions.EnabledKey, defaults.Enabled),
            PollIntervalMilliseconds: ReadInt(configuration, WebhookProcessingOptions.PollIntervalMillisecondsKey, defaults.PollIntervalMilliseconds, 10, 600_000),
            BatchSize: ReadInt(configuration, WebhookProcessingOptions.BatchSizeKey, defaults.BatchSize, 1, 1000),
            MaxAttempts: ReadInt(configuration, WebhookProcessingOptions.MaxAttemptsKey, defaults.MaxAttempts, 1, 100),
            RetryBaseDelaySeconds: ReadInt(configuration, WebhookProcessingOptions.RetryBaseDelaySecondsKey, defaults.RetryBaseDelaySeconds, 0, 86_400),
            ProcessingTimeoutSeconds: ReadInt(configuration, WebhookProcessingOptions.ProcessingTimeoutSecondsKey, defaults.ProcessingTimeoutSeconds, 1, 3600),
            MaxMessagesPerDelivery: ReadInt(configuration, WebhookProcessingOptions.MaxMessagesPerDeliveryKey, defaults.MaxMessagesPerDelivery, 1, 100_000),
            TenantBusyDelaySeconds: ReadInt(configuration, WebhookProcessingOptions.TenantBusyDelaySecondsKey, defaults.TenantBusyDelaySeconds, 1, 3600),
            TenantLockWaitMilliseconds: ReadInt(configuration, WebhookProcessingOptions.TenantLockWaitMillisecondsKey, defaults.TenantLockWaitMilliseconds, 0, 60_000));
    }

    public static WebhookRetentionOptions GetValidatedRetentionOptions(IConfiguration configuration)
    {
        var defaults = WebhookRetentionOptions.Default;
        return new WebhookRetentionOptions(
            Enabled: ReadBool(configuration, WebhookRetentionOptions.EnabledKey, defaults.Enabled),
            RetentionDays: ReadInt(configuration, WebhookRetentionOptions.RetentionDaysKey, defaults.RetentionDays, 1, 3650),
            FailedRetentionDays: ReadInt(configuration, WebhookRetentionOptions.FailedRetentionDaysKey, defaults.FailedRetentionDays, 1, 3650));
    }

    public static WebhookHealthOptions GetValidatedHealthOptions(IConfiguration configuration)
    {
        var defaults = WebhookHealthOptions.Default;
        return new WebhookHealthOptions(
            MaxPendingAgeMinutes: ReadInt(configuration, WebhookHealthOptions.MaxPendingAgeMinutesKey, defaults.MaxPendingAgeMinutes, 1, 10_080),
            MaxFailedPerHour: ReadInt(configuration, WebhookHealthOptions.MaxFailedPerHourKey, defaults.MaxFailedPerHour, 0, int.MaxValue));
    }

    private static bool ReadBool(IConfiguration configuration, string key, bool defaultValue)
        => ConfigurationReader.ReadBool(configuration, key, defaultValue);

    private static int ReadInt(IConfiguration configuration, string key, int defaultValue, int min, int max)
        => ConfigurationReader.ReadInt(configuration, key, defaultValue, min, max);
}
