using Xunit;

namespace CodexTokenMonitor.Tests;

public sealed class CodexModelCostGroupTests
{
    private static TokenUsageBucket Bucket(string modelId, long total)
    {
        var bucket = new TokenUsageBucket();
        bucket.Add(new TokenUsageEvent(
            DateTimeOffset.Now, InputTokens: total, CachedInputTokens: 0, OutputTokens: 0,
            ReasoningOutputTokens: 0, TotalTokens: total, Key: $"group-{modelId}-{total}", ModelId: modelId));
        return bucket;
    }

    [Theory]
    [InlineData("Claude Code", "claude-opus-4-8", "$", 5)]
    [InlineData("Claude Code", "anthropic/claude-sonnet-5-6", "$", 2)]
    [InlineData("Gemini", "gemini-4-hydrogen-tiered-high", "$", 1.5)]
    [InlineData("Gemini", "gemini-helium-extra-high", "$", 1.5)]
    [InlineData("Gemini", "gemini-3.6-flash-preview", "$", .75)]
    [InlineData("ZCode", "GLM-5.4", "¥", 8)]
    [InlineData("ZCode", "GLM-5.3", "¥", 8)]
    [InlineData("ZCode", "zai/glm-5-3", "¥", 8)]
    [InlineData("ZCode", "glm-5.3-flashx", "¥", 2)]
    [InlineData("WorkBuddy", "hy4-free", "¥", 6)]
    [InlineData("WorkBuddy", "hy4-flash", "¥", .5)]
    [InlineData("WorkBuddy", "tencent/hy4", "¥", 6)]
    [InlineData("WorkBuddy", "doubao-seed-2.1-turbo", "¥", 3)]
    [InlineData("Kimi", "k3.1-pro-highspeed", "$", 4)]
    [InlineData("Kimi", "kimi-k3.2-flash", "$", .30)]
    [InlineData("Kimi", "kimi-k3", "$", 3)]
    [InlineData("Qoder", "qwen4-max", "¥", 10)]
    [InlineData("Qoder", "MiniMax-M4-Highspeed", "$", 1.6)]
    [InlineData("Qoder", "MiniMax-M3.1-Flash", "$", .15)]
    [InlineData("Qoder", "grok-4.7", "$", 2)]
    [InlineData("ZCode", "mimo-v2.6-flash", "¥", 1)]
    public void ActualModelUsesCatalogPriceForLogId(string group, string model, string currency, double input)
    {
        var cost = CodexModelCost.Estimate(Bucket(model, 1_000_000), group);
        Assert.True(cost.IsComplete);
        Assert.Equal(currency, cost.CurrencySymbol);
        Assert.Equal((decimal)input, cost.KnownCost);
    }

    [Fact]
    public void Haiku55PricesWholeRequestsByInputIncludingCacheReadsAndWrites()
    {
        var start = new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.FromHours(8));
        const string model = "claude-haiku-5-5";
        var shortRow = new TokenUsageBucket { StartLocal = start };
        shortRow.Add(new TokenUsageEvent(start, 100_000, 80_000, 1_000, 0, 101_000,
            CacheWriteInputTokens: 10_000, ModelId: model));
        var longRow = new TokenUsageBucket { StartLocal = start };
        longRow.Add(new TokenUsageEvent(start.AddMinutes(1), 100_001, 80_000, 1_000, 0, 101_001,
            CacheWriteInputTokens: 10_000, ModelId: model));
        var combined = new TokenUsageBucket();
        combined.MergeFrom(shortRow);
        combined.MergeFrom(longRow);
        var actual = CodexModelCost.Estimate(combined, PricePresetGroups.ClaudeCode);
        Assert.Equal(0, combined.LongContextEvents);
        Assert.Equal(1, combined.ModelUsage[model].LongContextEvents);
        Assert.Equal(.00355m + .0177505m, actual.CompleteCost);
        Assert.Equal(actual.CompleteCost, actual.QuotaEquivalentCost);
        Assert.Equal(.0071001m, combined.EstimateCost(PricePreset.Defaults().Single(p => p.ModelId == model).ToProfile()));
    }

    [Fact]
    public void GroupEstimate_PricesGlm53FlashWithYuanRates()
    {
        // 1M uncached input + 1M output at the GLM-5.3 Flash reference prices:
        // 0.80 + 2.80 = 3.60 yuan. Cached reads would use 0.23.
        // 1M uncached input and 1M output attributed to the model, mirroring
        // how event rows aggregate into a summary bucket's ModelUsage.
        var bucket = new TokenUsageBucket();
        bucket.Add(new TokenUsageEvent(
            DateTimeOffset.Now, InputTokens: 1_000_000, CachedInputTokens: 0, OutputTokens: 1_000_000,
            ReasoningOutputTokens: 0, TotalTokens: 2_000_000, Key: "glm-flash-full", ModelId: "GLM-5.3-Flash"));
        var cost = CodexModelCost.Estimate(bucket, PricePresetGroups.ZCode);

        Assert.True(cost.IsComplete);
        Assert.Equal("¥", cost.CurrencySymbol);
        Assert.Equal(3.60m, cost.KnownCost);
        Assert.Contains("¥3.60", cost.Format());
    }

    [Fact]
    public void GroupEstimate_MatchesCaseInsensitively()
    {
        var lower = CodexModelCost.Estimate(Bucket("glm-5.3-flash", 1_000_000), PricePresetGroups.ZCode);
        var upper = CodexModelCost.Estimate(Bucket("GLM-5.3-Flash", 1_000_000), PricePresetGroups.ZCode);

        Assert.Equal(lower.KnownCost, upper.KnownCost);
        Assert.Equal(lower.CurrencySymbol, upper.CurrencySymbol);
    }

    [Fact]
    public void GroupEstimate_MatchesActualGlm52IdToTheOneMillionPreset()
    {
        var cost = CodexModelCost.Estimate(Bucket("GLM-5.2", 1_000_000), PricePresetGroups.ZCode);

        Assert.True(cost.IsComplete);
        Assert.Equal("¥", cost.CurrencySymbol);
        Assert.Equal(8.00m, cost.KnownCost);
    }

    [Fact]
    public void GroupEstimate_KeepsYuanAndCreditsAsSeparateTotals()
    {
        var bucket = new TokenUsageBucket();
        bucket.Add(new TokenUsageEvent(
            DateTimeOffset.Now, InputTokens: 1_000_000, CachedInputTokens: 0, OutputTokens: 0,
            ReasoningOutputTokens: 0, TotalTokens: 1_000_000, Key: "glm", ModelId: "GLM-5.3-Flash"));
        bucket.Add(new TokenUsageEvent(
            DateTimeOffset.Now.AddSeconds(1), InputTokens: 1, CachedInputTokens: 0, OutputTokens: 0,
            ReasoningOutputTokens: 0, TotalTokens: 1, Key: "mimo", ModelId: "mimo-v2.5-pro"));

        var cost = CodexModelCost.Estimate(bucket, PricePresetGroups.ZCode);

        Assert.True(cost.IsComplete);
        Assert.True(cost.HasMixedUnits);
        Assert.Equal(2, cost.CostTotals.Count);
        Assert.Equal(0m, cost.KnownCost);
        Assert.Null(cost.CompleteCost);
        Assert.Contains("¥0.80", cost.Format());
        Assert.Contains("300.00 Credits", cost.Format());
        Assert.DoesNotContain("¥300.80", cost.Format());
    }

    [Fact]
    public void GroupEstimate_UnknownModel_ReportsUnpriced()
    {
        var cost = CodexModelCost.Estimate(Bucket("totally-unknown-model", 1_000_000), PricePresetGroups.ZCode);

        Assert.False(cost.IsComplete);
        Assert.Equal(1_000_000, cost.UnpricedTokens);
    }

    [Fact]
    public void CodexEstimate_KeepsDollarSymbol()
    {
        // The OpenAI-only catalog path must keep its USD formatting.
        var cost = CodexModelCost.Estimate(Bucket("totally-unknown-model", 1_000_000));

        Assert.Equal("$", cost.CurrencySymbol);
    }

    [Fact]
    public void WorkBuddyGroupEstimate_PricesHy3WithYuanRates()
    {
        // The WorkBuddy logs report Tencent Hunyuan usage as "hy3"; 1M uncached
        // input + 1M output at the Hunyuan Hy3 reference prices: 1.00 + 4.00
        // = 5.00 yuan. Cached reads would use 0.25.
        var bucket = new TokenUsageBucket();
        bucket.Add(new TokenUsageEvent(
            DateTimeOffset.Now, InputTokens: 1_000_000, CachedInputTokens: 0, OutputTokens: 1_000_000,
            ReasoningOutputTokens: 0, TotalTokens: 2_000_000, Key: "workbuddy-hy3-full", ModelId: "hy3"));
        var cost = CodexModelCost.Estimate(bucket, PricePresetGroups.WorkBuddy);

        Assert.True(cost.IsComplete);
        Assert.Equal("¥", cost.CurrencySymbol);
        Assert.Equal(5.00m, cost.KnownCost);
        Assert.Contains("¥5.00", cost.Format());
    }

    [Fact]
    public void WorkBuddyGroupEstimate_EndpointIds_StayUnpriced()
    {
        // Tencent endpoint ids carry no public per-model price; they must stay
        // explicitly unpriced instead of silently matching another preset.
        var cost = CodexModelCost.Estimate(Bucket("ep-i72eb58u", 1_000_000), PricePresetGroups.WorkBuddy);

        Assert.False(cost.IsComplete);
        Assert.Equal(1_000_000, cost.UnpricedTokens);
    }

    [Fact]
    public void WorkBuddyGroupEstimate_PricesPrefixedPreviewIdWithItsFamilyRate()
    {
        // Logs report the same tariff through a gateway prefix and a dated
        // preview build: "tencent/hy3-preview-20260421" is billed like hy3,
        // so 1M uncached input + 1M output costs 1.00 + 4.00 = 5.00 yuan.
        var bucket = new TokenUsageBucket();
        bucket.Add(new TokenUsageEvent(
            DateTimeOffset.Now, InputTokens: 1_000_000, CachedInputTokens: 0, OutputTokens: 1_000_000,
            ReasoningOutputTokens: 0, TotalTokens: 2_000_000,
            Key: "workbuddy-hy3-preview", ModelId: "tencent/hy3-preview-20260421"));
        var cost = CodexModelCost.Estimate(bucket, PricePresetGroups.WorkBuddy);

        Assert.True(cost.IsComplete);
        Assert.Equal("¥", cost.CurrencySymbol);
        Assert.Equal(5.00m, cost.KnownCost);
    }

    [Fact]
    public void WorkBuddyGroupEstimate_PricesHy4PreviewWithItsOwnRate()
    {
        // Hy4 preview is a newer generation than Hy3 and has its own published
        // tariff: 6 yuan / 1M input, 18 yuan / 1M output, 0.30 yuan / 1M cached
        // read. It must not inherit Hy3's cheaper rate (which would understate
        // the bill by ~4.8x on the same tokens).
        var bucket = new TokenUsageBucket();
        bucket.Add(new TokenUsageEvent(
            DateTimeOffset.Now, InputTokens: 1_000_000, CachedInputTokens: 0, OutputTokens: 1_000_000,
            ReasoningOutputTokens: 0, TotalTokens: 2_000_000,
            Key: "workbuddy-hy4-preview", ModelId: "hy4-preview"));
        var cost = CodexModelCost.Estimate(bucket, PricePresetGroups.WorkBuddy);

        Assert.True(cost.IsComplete);
        Assert.Equal("¥", cost.CurrencySymbol);
        Assert.Equal(24.00m, cost.KnownCost);
    }

    [Fact]
    public void WorkBuddyGroupEstimate_PreviewIdWithoutPricedFamily_StaysUnpriced()
    {
        // A future/unnamed preview build has no catalog row and no priced
        // family to inherit from; it must stay pending instead of being
        // quietly billed at another Hunyuan rate.
        var cost = CodexModelCost.Estimate(Bucket("hy9-preview", 1_000_000), PricePresetGroups.WorkBuddy);

        Assert.False(cost.IsComplete);
        Assert.Equal(1_000_000, cost.UnpricedTokens);
    }
}
