using Xunit;

namespace CodexTokenMonitor.Tests;

public sealed class PriceSettingsTests
{
    [Fact]
    public void KimiGroup_MigratesMissingPropertyWithoutChangingExistingPricesOrOrder()
    {
        var original = PriceSettingsStore.Defaults();
        original.CodexPresets.Reverse();
        original.CodexPresets[0].UncachedInput = 123.45m;
        var json = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(original))!.AsObject();
        json.Remove(nameof(PriceSettings.KimiPresets));
        var loaded = System.Text.Json.JsonSerializer.Deserialize<PriceSettings>(json.ToJsonString())!;
        var normalized = PriceSettingsStore.Normalize(loaded);
        Assert.Equal(original.CodexPresets.Select(item => item.Model), normalized.CodexPresets.Select(item => item.Model));
        Assert.Equal(123.45m, normalized.CodexPresets[0].UncachedInput);
        Assert.Equal("k2d8-preview", normalized.KimiPresets[0].ModelId);
        Assert.All(normalized.KimiPresets, item => Assert.Equal(PricePresetGroups.Kimi, item.Group));
        var clone = normalized.Clone();
        clone.KimiPresets[0].UncachedInput = 42;
        Assert.Equal(1, normalized.KimiPresets[0].UncachedInput);
        Assert.Equal(42, PriceSettingsStore.Normalize(clone).KimiPresets[0].UncachedInput);
    }

    [Fact]
    public void QoderGroup_MigratesMissingPropertyWithoutChangingExistingPricesOrOrder()
    {
        var original = PriceSettingsStore.Defaults();
        original.CodexPresets.Reverse();
        original.CodexPresets[0].UncachedInput = 123.45m;
        var json = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(original))!.AsObject();
        json.Remove(nameof(PriceSettings.QoderPresets));
        var loaded = System.Text.Json.JsonSerializer.Deserialize<PriceSettings>(json.ToJsonString())!;
        var normalized = PriceSettingsStore.Normalize(loaded);
        Assert.Equal(original.CodexPresets.Select(item => item.Model), normalized.CodexPresets.Select(item => item.Model));
        Assert.Equal(123.45m, normalized.CodexPresets[0].UncachedInput);
        Assert.Equal(PricePreset.DefaultsForGroup(PricePresetGroups.Qoder).Select(item => item.Model),
            normalized.QoderPresets.Select(item => item.Model));
        Assert.All(normalized.QoderPresets, item => Assert.Equal(PricePresetGroups.Qoder, item.Group));
        var clone = normalized.Clone();
        clone.QoderPresets[0].UncachedInput = 42;
        Assert.NotEqual(42, normalized.QoderPresets[0].UncachedInput);
        Assert.Equal(42, PriceSettingsStore.Normalize(clone).QoderPresets[0].UncachedInput);
    }

    [Fact]
    public void KimiPreview_DefaultPriceIdentifiesThirdPartyReferenceAndCurrency()
    {
        var preset = Assert.Single(PriceSettingsStore.Defaults().KimiPresets, item => item.ModelId == "k2d8-preview");
        Assert.Contains("B.AI 第三方参考价", preset.Source);
        Assert.Contains("非 Kimi 官方账单", preset.Source);
        Assert.Equal("$", preset.CurrencySymbol);
        Assert.Equal("USD / 1M tokens", preset.UnitLabel);
        Assert.Equal(1_000_000m, preset.Divisor);
        Assert.Equal(1m, preset.UncachedInput);
        Assert.Equal(0.25m, preset.CachedInput);
        Assert.Equal(1m, preset.CacheWriteInput);
        Assert.Equal(4m, preset.Output);
        Assert.Equal("K2.8 Preview", preset.Model);
    }

    [Fact]
    public void KimiPreview_MigratesOnlyUntouchedPlaceholderWithoutDuplicatingOrReordering()
    {
        var settings = PriceSettingsStore.Defaults();
        settings.KimiPresets.Reverse();
        var placeholder = settings.KimiPresets.Single(item => item.ModelId == "k2d8-preview");
        placeholder.CurrencySymbol = "¥";
        placeholder.UnitLabel = "CNY / 1M tokens";
        placeholder.UncachedInput = placeholder.CachedInput = placeholder.Output = 0;
        placeholder.CacheWriteInput = null;
        placeholder.Source = CodexModelCost.PlaceholderPriceSource;
        var normalized = PriceSettingsStore.Normalize(settings);
        var migrated = Assert.Single(normalized.KimiPresets, item => item.ModelId == "k2d8-preview");
        Assert.Equal(PricePreset.KimiPreviewPriceSource, migrated.Source);
        Assert.Equal("$", migrated.CurrencySymbol);
        Assert.Equal(settings.KimiPresets.Select(item => item.Model), normalized.KimiPresets.Select(item => item.Model));
        var reloaded = System.Text.Json.JsonSerializer.Deserialize<PriceSettings>(System.Text.Json.JsonSerializer.Serialize(normalized))!;
        Assert.Single(PriceSettingsStore.Normalize(reloaded).KimiPresets, item => item.ModelId == "k2d8-preview");

        placeholder.UncachedInput = 7m;
        var edited = PriceSettingsStore.Normalize(settings).KimiPresets.First(item => item.ModelId == "k2d8-preview");
        Assert.Equal(7m, edited.UncachedInput);
        Assert.Equal("¥", edited.CurrencySymbol);
        placeholder.UncachedInput = 0;
        placeholder.Source = "用户报价";
        Assert.Equal("用户报价", PriceSettingsStore.Normalize(settings).KimiPresets.First(item => item.ModelId == "k2d8-preview").Source);
    }

    [Fact]
    public void QoderAuto_DefaultPriceIsTheSubscriptionMarginalRate_AndStaysOutOfOtherGroups()
    {
        // Qoder logs only its internal route ids, so the group needs a price for
        // each one; other groups must not gain rows they can never match.
        var qoder = PriceSettingsStore.Defaults().QoderPresets;
        var routed = qoder.Where(item => item.Provider == "Qoder").ToList();

        Assert.Equal(PricePreset.QoderRoutedModelNames, routed.Select(item => item.Model).ToArray());
        foreach (var preset in routed)
        {
            Assert.Equal(preset.Model, preset.ModelId);
            Assert.Equal(PricePresetGroups.Qoder, preset.Group);
            Assert.Equal("¥", preset.CurrencySymbol);
            Assert.Equal("CNY / 1M tokens", preset.UnitLabel);
            Assert.Equal(1_000_000m, preset.Divisor);
            Assert.Equal(0.0090m, preset.UncachedInput);
            Assert.Equal(0.0090m, preset.CachedInput);
            Assert.Equal(0.0090m, preset.Output);
            Assert.Contains("110亿", preset.Source);
            Assert.False(CodexModelCost.IsPending(preset));
        }
        foreach (var group in new[] { "Codex", "Claude Code", "ZCode", "WorkBuddy", "DSH", "Kimi" })
        {
            Assert.DoesNotContain(PriceSettingsStore.Defaults().PresetsForGroup(group),
                item => item.Provider == "Qoder");
        }
    }

    [Fact]
    public void Normalize_AddsMissingQoderAutoPreset_WithoutOverwritingAnEditedRate()
    {
        var settings = PriceSettingsStore.Defaults();
        settings.DisplayOrderVersion = 20;
        foreach (var group in PricePresetGroups.All)
        {
            settings.PresetsForGroup(group).RemoveAll(item => item.Provider == "Qoder");
        }

        var injected = PriceSettingsStore.Normalize(settings);
        Assert.Equal(21, injected.DisplayOrderVersion);
        Assert.Equal(PricePreset.QoderRoutedModelNames,
            injected.QoderPresets.Where(item => item.Provider == "Qoder").Select(item => item.Model));
        var auto = injected.QoderPresets.Single(item => item.Model == "auto");
        Assert.Equal(0.0090m, auto.UncachedInput);
        Assert.Equal(PricePresetGroups.Qoder, auto.Group);
        Assert.DoesNotContain(injected.KimiPresets, item => item.Provider == "Qoder");

        auto.UncachedInput = 5m;
        auto.Source = "用户报价";
        var kept = PriceSettingsStore.Normalize(injected).QoderPresets.Single(item => item.Model == "auto");
        Assert.Equal(5m, kept.UncachedInput);
        Assert.Equal("用户报价", kept.Source);
    }

    [Fact]
    public void Normalize_InjectsNewCatalogPresetsIntoSavedSettings()
    {
        // Simulate settings saved by an older build (version 18) whose preset
        // list predates the GLM-5.3 Flash catalog entry.
        var settings = new PriceSettings { DisplayOrderVersion = 18 };
        foreach (var group in PricePresetGroups.All)
        {
            ((List<PricePreset>)settings.PresetsForGroup(group)).RemoveAll(item => item.Model == "GLM-5.3 Flash");
        }

        Assert.DoesNotContain(settings.ZCodePresets, item => item.Model == "GLM-5.3 Flash");

        var normalized = PriceSettingsStore.Normalize(settings);

        Assert.Equal(21, normalized.DisplayOrderVersion);
        var flash = Assert.Single(normalized.ZCodePresets, item => item.Model == "GLM-5.3 Flash");
        Assert.Equal(0.80m, flash.UncachedInput);
        Assert.Equal(0.23m, flash.CachedInput);
        Assert.Equal(2.80m, flash.Output);
        Assert.Equal("glm-5.3-flash", flash.ModelId);
        Assert.Equal("GLM-5.3 Flash", normalized.ZCodePresets[0].Model);
    }

    [Fact]
    public void Normalize_AddsActualZCodeModelIdsToExistingPresets()
    {
        var settings = new PriceSettings();
        settings.ZCodePresets.Single(item => item.Model == "GLM-5.2 1M").ModelId = "";
        settings.ZCodePresets.Single(item => item.Model == "MiMo V2.5 Pro").ModelId = "";

        var normalized = PriceSettingsStore.Normalize(settings);

        Assert.Equal("glm-5.2", normalized.ZCodePresets.Single(item => item.Model == "GLM-5.2 1M").ModelId);
        Assert.Equal("mimo-v2.5-pro", normalized.ZCodePresets.Single(item => item.Model == "MiMo V2.5 Pro").ModelId);
    }

    [Fact]
    public void ZCodeDefaults_ListGlm53FlashFirst()
    {
        var presets = PricePreset.DefaultsForGroup(PricePresetGroups.ZCode);

        Assert.NotEmpty(presets);
        Assert.Equal(("智谱/Z.AI", "GLM-5.3 Flash"), (presets[0].Provider, presets[0].Model));
        Assert.Equal(0.80m, presets[0].UncachedInput);
        Assert.Equal(0.23m, presets[0].CachedInput);
        Assert.Equal(2.80m, presets[0].Output);
    }

    [Fact]
    public void CurrentCatalogUpgradeKeepsManualRatesAndSlotsAndFillsKnownZeroAliases()
    {
        var settings = PriceSettingsStore.Defaults();
        var dsh = settings.DshPresets.Single(p => p.ModelId == "deepseek-v4-flash");
        dsh.CachedInput = .123m;
        var gemini = settings.GeminiPresets;
        gemini.RemoveAll(p => p.ModelId == "gemini-helium");
        Assert.Equal(1, CodexModelCost.AddMissingGeminiPresets(settings, ["gemini-helium-tiered-high"]));
        var key = gemini.Last().SelectionKey;
        settings.SetDisplaySlotsForGroup(PricePresetGroups.Gemini, ["", key, dsh.SelectionKey]);
        var migrated = PriceSettingsStore.Normalize(settings);
        Assert.Equal(settings.DisplaySlotsForGroup(PricePresetGroups.Gemini), migrated.DisplaySlotsForGroup(PricePresetGroups.Gemini));
        Assert.Equal(.123m, migrated.DshPresets.Single(p => p.ModelId == dsh.ModelId).CachedInput);
        Assert.Equal(.075m, migrated.GeminiPresets.Single(p => p.SelectionKey == key).CachedInput);
        Assert.Single(migrated.GeminiPresets, p => p.ModelId == "gemini-helium");
        gemini.Last().Output = 42m;
        Assert.Equal(42m, PriceSettingsStore.Normalize(settings).GeminiPresets.Single(p => p.SelectionKey == key).Output);
    }

    [Fact]
    public void OfficialRefreshUpdatesOldBuiltInsAndPreservesEditedPrices()
    {
        var settings = new PriceSettings
        {
            GptUncachedInputPerMillion = 4m, GptCachedInputPerMillion = .4m,
            GptCacheWriteInputPerMillion = 5m, GptOutputPerMillion = 20m
        };
        var sol = settings.CodexPresets.Single(p => p.Model == "GPT-5.6 Sol");
        sol.UncachedInput = 4m; sol.CachedInput = .4m; sol.Output = 20m; sol.CacheWriteInput = 5m;
        sol.Source = PricePreset.OpenAiPriceSource;
        sol.ModelId = "";
        var normalized = PriceSettingsStore.Normalize(settings);
        var refreshed = normalized.CodexPresets.Single(p => p.Model == sol.Model);
        Assert.Equal((5m, .5m, 6.25m, 30m),
            (refreshed.UncachedInput, refreshed.CachedInput, refreshed.EffectiveCacheWriteInput, refreshed.Output));
        Assert.Equal(PricePreset.OpenAiStandardSource, refreshed.Source);
        Assert.Equal(6.25m, normalized.ToGptProfile().CacheWriteInputPerMillion);
        Assert.Equal(30m, normalized.ToGptProfile().OutputPerMillion);
        Assert.Equal(refreshed.ToProfile(), PriceSettingsStore.Normalize(normalized).CodexPresets.Single(p => p.Model == sol.Model).ToProfile());
        sol.Output = 29m;
        Assert.Equal(29m, PriceSettingsStore.Normalize(settings).CodexPresets.Single(p => p.Model == sol.Model).Output);
        sol.Output = 20m; sol.Source = "用户报价";
        Assert.Equal(20m, PriceSettingsStore.Normalize(settings).CodexPresets.Single(p => p.Model == sol.Model).Output);
        sol.Source = PricePreset.OpenAiPriceSource; sol.ModelId = "custom-sol";
        Assert.Equal(20m, PriceSettingsStore.Normalize(settings).CodexPresets.Single(p => p.Model == sol.Model).Output);
    }

    [Fact]
    public void Defaults_IncludeKimiK3OfficialPricing()
    {
        var preset = Assert.Single(PricePreset.Defaults(), item => item.Provider.Contains("Kimi") && item.Model == "K3");

        Assert.Equal("$", preset.CurrencySymbol);
        Assert.Equal(3.00m, preset.UncachedInput);
        Assert.Equal(0.30m, preset.CachedInput);
        Assert.Equal(15.00m, preset.Output);
        Assert.Equal(1_000_000m, preset.Divisor);
    }

    [Fact]
    public void Defaults_IncludeClaudeFable5OfficialPricing()
    {
        var preset = Assert.Single(PricePreset.Defaults(), item => item.Provider == "Claude" && item.Model == "Fable 5 API");

        Assert.Equal("$", preset.CurrencySymbol);
        Assert.Equal(10.00m, preset.UncachedInput);
        Assert.Equal(1.00m, preset.CachedInput);
        Assert.Equal(12.50m, preset.CacheWriteInput);
        Assert.Equal(50.00m, preset.Output);
        Assert.Equal(1_000_000m, preset.Divisor);
    }

    [Theory]
    [InlineData("OpenAI", "GPT-6.3 Astra", "gpt-6.3-astra", 8, .40, 10, 40)]
    [InlineData("OpenAI", "GPT-6.3 Astra Law", "gpt-6.3-astra-law", 8, .40, 10, 40)]
    [InlineData("OpenAI", "GPT-5.6 Sol", "gpt-5.6-sol", 5, .50, 6.25, 30)]
    [InlineData("OpenAI", "GPT-6 Astra", "gpt-6-astra", 10, 1, 12.5, 50)]
    [InlineData("OpenAI", "GPT-6.2 Sol", "gpt-6.2-sol", 2, .10, 2.50, 10)]
    [InlineData("OpenAI", "GPT-6.2 Astra", "gpt-6.2-astra", 8, .40, 10, 40)]
    [InlineData("OpenAI", "GPT-6.1 Sol", "gpt-6.1-sol", 2, .10, 2.50, 10)]
    [InlineData("OpenAI", "GPT-6.1 Terra", "gpt-6.1-terra", 1, .05, 1.25, 5)]
    [InlineData("OpenAI", "GPT-6 Sol", "gpt-6-sol", 2, .20, 2.50, 10)]
    [InlineData("OpenAI", "GPT-6 Luna", "gpt-6-luna", .10, .01, .125, .50)]
    [InlineData("Claude", "Fable 5.1 API", "claude-fable-5-1", 10, .25, 12.50, 50)]
    [InlineData("Claude", "Fable 5.2 API", "claude-fable-5-2", 8, .20, 10, 40)]
    [InlineData("Claude", "Opus 5.6 API", "claude-opus-5-6", 4, .20, 5, 20)]
    [InlineData("Claude", "Sonnet 5.6 API", "claude-sonnet-5-6", 2, .10, 2.5, 10)]
    [InlineData("Claude", "Sonnet 5.5 API", "claude-sonnet-5-5", 2, .10, 2.5, 10)]
    [InlineData("Claude", "Haiku 5.5 API <=100K", "claude-haiku-5-5", .10, .01, .125, .5)]
    [InlineData("Kimi（月之暗面）", "K3.1 Pro HighSpeed", "kimi-k3.1-pro-highspeed", 4, .20, 4, 20)]
    [InlineData("Kimi（月之暗面）", "K3.2 Flash", "kimi-k3.2-flash", .30, .006, .30, 1.20)]
    [InlineData("Claude", "Opus 5.5 API", "claude-opus-5-5", 4, .20, 5, 20)]
    [InlineData("Claude", "Opus 5 API", "claude-opus-5", 5, .50, 6.25, 25)]
    [InlineData("Claude", "Sonnet 5 API", "claude-sonnet-5", 2, .20, 2.50, 10)]
    public void Defaults_IncludeCurrentModelIdsAndStandardPricing(
        string provider, string model, string modelId, double input, double cached, double cacheWrite, double output)
    {
        var preset = Assert.Single(PricePreset.Defaults(), item => item.Provider == provider && item.Model == model);
        Assert.Equal(modelId, preset.ModelId);
        Assert.Equal((decimal)input, preset.UncachedInput);
        Assert.Equal((decimal)cached, preset.CachedInput);
        Assert.Equal((decimal)cacheWrite, preset.CacheWriteInput);
        Assert.Equal((decimal)output, preset.Output);
        Assert.Equal("$", preset.CurrencySymbol);
        Assert.Equal(1_000_000m, preset.Divisor);
    }

    [Fact]
    public void Normalize_AddsNewPricesToSavedSettingsWithoutReplacingEditedRates()
    {
        var settings = PriceSettingsStore.Defaults();
        settings.DisplayOrderVersion = 19;
        foreach (var group in PricePresetGroups.All)
        {
            settings.PresetsForGroup(group).RemoveAll(item =>
                item.Model is "GPT-6 Sol" or "GPT-6 Luna" or "Fable 5.1 API" or
                    "Opus 5.5 API" or "Opus 5 API" or "Sonnet 5 API");
        }
        var edited = settings.ClaudeCodePresets.Single(item => item.Model == "Fable 5 API");
        edited.CachedInput = 3m;
        edited.Source = "用户报价";

        var normalized = PriceSettingsStore.Normalize(settings);

        Assert.Equal(21, normalized.DisplayOrderVersion);
        Assert.Equal("GPT-6.3 Astra", normalized.CodexPresets[0].Model);
        Assert.Equal("Fable 5.2 API", normalized.ClaudeCodePresets[0].Model);
        Assert.Equal(3m, normalized.ClaudeCodePresets.Single(item => item.Model == "Fable 5 API").CachedInput);
        Assert.Equal("用户报价", normalized.ClaudeCodePresets.Single(item => item.Model == "Fable 5 API").Source);
        Assert.Single(normalized.CodexPresets, item => item.ModelId == "gpt-6-sol");
        Assert.Single(normalized.ClaudeCodePresets, item => item.ModelId == "claude-opus-5-5");
    }

    [Fact]
    public void Normalize_ExistingClaudeCatalogGetsFable52WithoutChangingDisplaySlots()
    {
        var settings = PriceSettingsStore.Defaults();
        settings.ClaudeCodePresets.RemoveAll(item => item.ModelId == "claude-fable-5-2");
        var displayBefore = settings.DisplaySlotsForGroup(PricePresetGroups.ClaudeCode).ToArray();

        var normalized = PriceSettingsStore.Normalize(settings);

        Assert.Single(normalized.ClaudeCodePresets, item => item.ModelId == "claude-fable-5-2");
        Assert.Equal(displayBefore, normalized.DisplaySlotsForGroup(PricePresetGroups.ClaudeCode).ToArray());
    }

    [Theory]
    [InlineData("GPT-5.6 Sol", 6.25)]
    [InlineData("GPT-5.6 Terra", 2.5)]
    [InlineData("GPT-5.6 Luna", .25)]
    public void Defaults_IncludeOpenAiCacheWritePricing(string model, double cacheWrite)
    {
        var preset = Assert.Single(
            PricePreset.Defaults(),
            item => item.Provider == "OpenAI" && item.Model == model);

        Assert.Equal((decimal)cacheWrite, preset.CacheWriteInput);
    }

    [Fact]
    public void DisplaySlots_UseNewCodexDefaultsWhenOnlyTheOldCatalogExistsAndKeepCustomPrices()
    {
        var settings = new PriceSettings();
        settings.CodexPresets.RemoveAll(item => item.ModelId == "gpt-6.1-sol");
        var custom = new PricePreset { Provider = "My vendor", Model = "My model", UncachedInput = 7m, Output = 9m };
        settings.CodexPresets.Insert(0, custom);
        var expected = PriceSettingsStore.Defaults().DisplaySlotsForGroup(PricePresetGroups.Codex);

        var normalized = PriceSettingsStore.Normalize(settings);

        Assert.Equal(expected, normalized.DisplaySlotsForGroup(PricePresetGroups.Codex));
        Assert.Equal(10, normalized.DisplayPresetsForGroup(PricePresetGroups.Codex).Count);
        Assert.Equal(7m, normalized.CodexPresets[0].UncachedInput);
        Assert.Single(normalized.CodexPresets, item => item.ModelId == "gpt-6.1-sol");
        var reloaded = PriceSettingsStore.Normalize(normalized.Clone());
        Assert.Equal(expected, reloaded.DisplaySlotsForGroup(PricePresetGroups.Codex));
    }

    [Fact]
    public void DisplaySlots_KeepSourcesIndependentAndUseLivePricesAndUnits()
    {
        var settings = PriceSettingsStore.Defaults();
        var api = settings.CodexPresets.Single(item => item.Model == "MiMo V2.5 Pro API");
        var credits = settings.CodexPresets.Single(item => item.Model == "MiMo V2.5 Pro");
        settings.SetDisplaySlotsForGroup(PricePresetGroups.Codex, [api.SelectionKey, "", credits.SelectionKey]);
        settings.SetDisplaySlotsForGroup(PricePresetGroups.Dsh, []);
        api.Output = 17m;

        var normalized = PriceSettingsStore.Normalize(settings);
        var display = normalized.DisplayPresetsForGroup(PricePresetGroups.Codex);

        Assert.Equal(10, normalized.DisplaySlotsForGroup(PricePresetGroups.Codex).Count);
        Assert.Equal("", normalized.DisplaySlotsForGroup(PricePresetGroups.Codex)[1]);
        Assert.Equal(new[] { "$", "Credits" }, display.Select(item => item.CurrencySymbol));
        Assert.Equal(17m, display[0].Output);
        Assert.Empty(normalized.DisplayPresetsForGroup(PricePresetGroups.Dsh));
        Assert.Equal(10, normalized.DisplayPresetsForGroup(PricePresetGroups.ClaudeCode).Count);
        Assert.True(normalized.DshPresets.Count > 10);
    }

    [Fact]
    public void Gpt61_RemainsPricedWhenHiddenFromComparisonSlots()
    {
        var settings = PriceSettingsStore.Defaults();
        settings.SetDisplaySlotsForGroup(PricePresetGroups.Codex, []);
        var usage = new TokenUsageBucket();
        usage.Add(new TokenUsageEvent(DateTimeOffset.UtcNow, 1_000_000, 500_000, 100_000, 0, 1_100_000, ModelId: "openai/gpt-6.1-sol"));
        var estimate = CodexModelCost.Estimate(usage, settings.CodexPresets);

        Assert.Empty(settings.DisplayPresetsForGroup(PricePresetGroups.Codex));
        Assert.True(estimate.IsComplete);
        Assert.Equal(2.05m, estimate.KnownCost);
        Assert.Equal(2.5m, CodexModelCost.FastQuotaMultiplier("gpt-6.1-sol"));
        Assert.Equal(0, CodexModelCost.AddMissingPresets(settings, new[] { "gpt-6.1-sol" }));
    }

    [Fact]
    public void Gpt61Terra_IsPricedFromExistingSettingsEvenWhenHidden()
    {
        var settings = PriceSettingsStore.Defaults();
        settings.CodexPresets.RemoveAll(item => item.ModelId == "gpt-6.1-terra");
        settings.SetDisplaySlotsForGroup(PricePresetGroups.Codex, []);
        var normalized = PriceSettingsStore.Normalize(settings);
        var usage = new TokenUsageBucket();
        usage.Add(new TokenUsageEvent(DateTimeOffset.UtcNow, 1_000_000, 500_000, 100_000, 0, 1_100_000,
            ModelId: "openai/gpt-6.1-terra", ServiceTier: "fast"));
        var estimate = CodexModelCost.Estimate(usage, normalized.CodexPresets);

        Assert.Empty(normalized.DisplayPresetsForGroup(PricePresetGroups.Codex));
        Assert.True(estimate.IsComplete);
        Assert.Equal(1.025m, estimate.KnownCost);
        Assert.Equal(2.5625m, estimate.QuotaEquivalentCost);
        Assert.Equal(0, CodexModelCost.AddMissingPresets(normalized, new[] { "gpt-6.1-terra" }));
    }

    [Theory]
    [InlineData("gpt-6.1-sol", "GPT-6.1 Sol", 2, .1, 2.5, 10)]
    [InlineData("gpt-6.1-terra", "GPT-6.1 Terra", 1, .05, 1.25, 5)]
    [InlineData("gpt-6.2-sol", "GPT-6.2 Sol", 2, .1, 2.5, 10)]
    [InlineData("gpt-6.2-astra", "GPT-6.2 Astra", 8, .4, 10, 40)]
    [InlineData("gpt-6.3-astra", "GPT-6.3 Astra", 8, .4, 10, 40)]
    public void Normalize_UpgradesUntouchedOpenAiPlaceholderAndRetainsItsSlot(string id, string name, double input, double cached, double write, double output)
    {
        var settings = PriceSettingsStore.Defaults();
        var placeholder = new PricePreset
        {
            Group = PricePresetGroups.Codex, Provider = "OpenAI", Model = id, ModelId = id,
            CurrencySymbol = "$", UnitLabel = "USD / 1M tokens", CacheWriteInput = 0,
            Source = CodexModelCost.PlaceholderPriceSource
        };
        settings.CodexPresets.Insert(0, placeholder);
        settings.SetDisplaySlotsForGroup(PricePresetGroups.Codex, [placeholder.SelectionKey]);
        var normalized = PriceSettingsStore.Normalize(settings);
        var sol = Assert.Single(normalized.CodexPresets, item => item.ModelId == id);
        Assert.Equal((decimal)input, sol.UncachedInput);
        Assert.Equal((decimal)cached, sol.CachedInput);
        Assert.Equal((decimal)write, sol.CacheWriteInput);
        Assert.Equal((decimal)output, sol.Output);
        Assert.Equal(sol.SelectionKey, normalized.DisplaySlotsForGroup(PricePresetGroups.Codex)[0]);
        Assert.Equal(name, Assert.Single(normalized.DisplayPresetsForGroup(PricePresetGroups.Codex)).Model);

        placeholder.Output = 17m;
        var edited = PriceSettingsStore.Normalize(settings);
        Assert.Equal(17m, edited.CodexPresets.First(item => item.ModelId == id).Output);
        Assert.Equal(placeholder.SelectionKey, edited.DisplaySlotsForGroup(PricePresetGroups.Codex)[0]);
    }

    [Theory]
    [InlineData("gpt-6.2-sol", .62, 1.22)]
    [InlineData("gpt-6.2-astra", 2.48, 4.88)]
    [InlineData("gpt-6.3-astra", 2.48, 4.88)]
    public void ExistingCatalogPricesDatedUsageWithoutChangingDisplaySlots(string modelId, double standard, double fastQuota)
    {
        var settings = PriceSettingsStore.Defaults();
        settings.CodexPresets.RemoveAll(item => item.ModelId == modelId);
        settings.SetDisplaySlotsForGroup(PricePresetGroups.Codex, []);
        var normalized = PriceSettingsStore.Normalize(settings);
        var usage = new TokenUsageBucket();
        usage.Add(new TokenUsageEvent(DateTimeOffset.UtcNow, 200_000, 100_000, 40_000, 0, 240_000,
            CacheWriteInputTokens: 20_000, ModelId: $"openai/{modelId}-2026-12-11", ServiceTier: "priority"));

        var estimate = CodexModelCost.Estimate(usage, normalized.CodexPresets);

        Assert.Empty(normalized.DisplayPresetsForGroup(PricePresetGroups.Codex));
        Assert.True(estimate.IsComplete);
        Assert.Equal((decimal)standard, estimate.KnownCost);
        Assert.Equal((decimal)fastQuota, estimate.QuotaEquivalentCost);
    }

    [Theory]
    [InlineData("gpt-6.2-sol", 2)]
    [InlineData("gpt-6.3-astra", 8)]
    public void DatedPlaceholderKeepsTheBaseModelCustomPrice(string modelId, int publishedInput)
    {
        var datedId = $"{modelId}-2026-12-11";
        var settings = PriceSettingsStore.Defaults();
        settings.CodexPresets.Single(item => item.ModelId == modelId).UncachedInput = 3m;
        settings.CodexPresets.Insert(0, new PricePreset
        {
            Provider = "OpenAI", Model = datedId, ModelId = datedId,
            CurrencySymbol = "$", UnitLabel = "USD / 1M tokens",
            Source = CodexModelCost.PlaceholderPriceSource
        });

        var normalized = PriceSettingsStore.Normalize(settings);

        Assert.Equal(3m, Assert.Single(normalized.CodexPresets, item => item.ModelId == modelId).UncachedInput);
        Assert.Equal(publishedInput, Assert.Single(normalized.CodexPresets, item => item.ModelId == datedId).UncachedInput);
        var usage = new TokenUsageBucket();
        usage.Add(new TokenUsageEvent(DateTimeOffset.UtcNow, 100_000, 0, 0, 0, 100_000, ModelId: datedId));
        Assert.Equal(publishedInput / 10m, CodexModelCost.Estimate(usage, normalized.CodexPresets).CompleteCost);
    }

    [Fact]
    public void CodexDefaultsStartWithAstra63Sol62AndDeepSeekFlash()
    {
        foreach (var settings in new[] { new PriceSettings(), PriceSettingsStore.Defaults() })
        {
            var defaults = settings.DisplayPresetsForGroup(PricePresetGroups.Codex);
            Assert.Equal(new[] { "GPT-6.3 Astra", "GPT-6.2 Sol", "V4.1 Flash" },
                defaults.Take(3).Select(item => item.Model));
            Assert.Single(defaults, item => item.ModelId == "gpt-6.3-astra");
            Assert.Single(defaults, item => item.ModelId == "gpt-6.2-astra");
        }
    }

    [Fact]
    public void Defaults_IncludeTencentHy3OfficialPricing()
    {
        var preset = Assert.Single(PricePreset.Defaults(), item => item.Provider == "腾讯混元" && item.Model == "Hy3");

        Assert.Equal("¥", preset.CurrencySymbol);
        Assert.Equal(1.00m, preset.UncachedInput);
        Assert.Equal(0.25m, preset.CachedInput);
        Assert.Equal(4.00m, preset.Output);
        Assert.Equal(1_000_000m, preset.Divisor);
    }

    [Theory]
    [InlineData("M3 <=512K", 0.30, 0.06, 1.20)]
    [InlineData("M3 512K-1M", 0.60, 0.12, 2.40)]
    public void Defaults_IncludeBothMiniMaxM3ContextTiers(string model, double input, double cached, double output)
    {
        var preset = Assert.Single(PricePreset.Defaults(), item => item.Provider == "MiniMax" && item.Model == model);

        Assert.Equal((decimal)input, preset.UncachedInput);
        Assert.Equal((decimal)cached, preset.CachedInput);
        Assert.Equal((decimal)output, preset.Output);
        Assert.Equal(1_000_000m, preset.Divisor);
    }

    [Theory]
    [InlineData("Codex", "OpenAI", "GPT-6.3 Astra")]
    [InlineData("Claude Code", "Claude", "Fable 5.2 API")]
    [InlineData("WorkBuddy", "Kimi（月之暗面）", "K3")]
    public void Defaults_PromoteNewestModelForRelevantSource(string group, string provider, string model)
    {
        var first = PriceSettingsStore.Defaults().PresetsForGroup(group).First();

        Assert.Equal(provider, first.Provider);
        Assert.Equal(model, first.Model);
    }

    [Theory]
    [InlineData("V4.1 Flash", 1.00, 0.02, 4.00)]
    [InlineData("V4 Pro", 4.50, 0.15, 13.50)]
    public void Defaults_UseMergedDeepSeekPeakSchedule(string model, double input, double cached, double output)
    {
        var presets = PricePreset.Defaults()
            .Where(item => string.IsNullOrEmpty(item.Group) &&
                           item.Provider == "DeepSeek" &&
                           item.Model.StartsWith(model, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var preset = Assert.Single(presets);
        Assert.Equal((decimal)input, preset.UncachedInput);
        Assert.Equal((decimal)cached, preset.CachedInput);
        Assert.Equal((decimal)output, preset.Output);
        Assert.Equal(PriceSchedule.DeepSeekBeijingPeakDouble, preset.Schedule);
    }

    [Fact]
    public void Defaults_DshShowsOneMergedPresetPerDeepSeekModel()
    {
        var deepSeek = PriceSettingsStore.Defaults().DshPresets
            .Where(item => item.Provider == "DeepSeek")
            .ToList();

        Assert.Collection(
            deepSeek,
            item => Assert.Equal("V4.1 Flash", item.Model),
            item => Assert.Equal("V4 Pro", item.Model));
    }

    [Fact]
    public void Normalize_MigratesLegacyFlashPricingAndPromotesFlashAsComparisonDefault()
    {
        var settings = new PriceSettings
        {
            DisplayOrderVersion = 17,
            DeepSeekUncachedInputPerMillion = 4.50m,
            DeepSeekCachedInputPerMillion = 0.15m,
            DeepSeekOutputPerMillion = 13.50m
        };
        foreach (var group in PricePresetGroups.All)
        {
            var legacy = settings.PresetsForGroup(group).Single(item => item.Provider == "DeepSeek" && item.Model == "V4.1 Flash");
            legacy.Model = "V4 Flash";
            legacy.UncachedInput = 1.50m;
            legacy.CachedInput = 0.05m;
            legacy.Output = 4.50m;
            legacy.Source = "DeepSeek 官网峰谷定价（空闲价；北京时间高峰 ×2）";
        }

        var normalized = PriceSettingsStore.Normalize(settings);

        Assert.Equal(21, normalized.DisplayOrderVersion);
        Assert.Equal("DeepSeek V4.1 Flash", normalized.ToDeepSeekProfile().Name);
        Assert.Equal(1.00m, normalized.DeepSeekUncachedInputPerMillion);
        Assert.Equal(0.02m, normalized.DeepSeekCachedInputPerMillion);
        Assert.Equal(4.00m, normalized.DeepSeekOutputPerMillion);
        Assert.DoesNotContain(normalized.CodexPresets, item => item.Provider == "DeepSeek" && item.Model == "V4 Flash");
        Assert.Equal("V4.1 Flash", normalized.CodexPresets[2].Model);
        Assert.Equal("V4.1 Flash", normalized.ClaudeCodePresets[1].Model);
        Assert.Equal("V4.1 Flash", normalized.ZCodePresets[1].Model);
        Assert.Equal("V4.1 Flash", normalized.WorkBuddyPresets[1].Model);
        Assert.Equal("V4.1 Flash", normalized.DshPresets[0].Model);
    }
}
