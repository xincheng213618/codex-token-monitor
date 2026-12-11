using System.Text.RegularExpressions;

namespace CodexTokenMonitor;

internal sealed record ModelCostLine(
    string ModelId,
    TokenUsageBucket Usage,
    decimal? Cost,
    string CurrencySymbol = "",
    string UnitLabel = "");

internal sealed record ModelCostTotal(string CurrencySymbol, string UnitLabel, decimal Amount);

internal sealed record ModelCostEstimate(decimal KnownCost, long UnpricedTokens, long UnpricedEvents,
    IReadOnlyList<ModelCostLine> Models)
{
    // Single-unit estimates keep the legacy scalar properties. Source groups
    // may contain incompatible units (for example CNY and plan Credits), so
    // callers must use CostTotals/Format instead of adding those amounts.
    public string CurrencySymbol { get; init; } = "$";
    public IReadOnlyList<ModelCostTotal> CostTotals { get; init; } = Array.Empty<ModelCostTotal>();
    public decimal QuotaBaseCost { get; init; } = KnownCost;
    public decimal FastSurcharge { get; init; }
    public decimal UltrafastSurcharge { get; init; }
    public long FastEvents { get; init; }
    public long UltrafastEvents { get; init; }
    public long UnknownTierEvents { get; init; }
    public long UnknownFastRateEvents { get; init; }
    public long UnknownUltrafastRateEvents { get; init; }
    public decimal QuotaEquivalentCost =>
        CodexModelCost.AddCosts(CodexModelCost.AddCosts(QuotaBaseCost, FastSurcharge), UltrafastSurcharge);
    public bool IsComplete => UnpricedTokens == 0 && UnpricedEvents == 0;
    public bool HasMixedUnits => EffectiveCostTotals.Count > 1;
    public decimal? CompleteCost => IsComplete && !HasMixedUnits ? KnownCost : null;
    public long MissingModelEvents => Math.Max(0, UnpricedEvents - Models.Where(item => item.Cost is null).Sum(item => item.Usage.Events));
    private string MissingSummary => string.Join("、", new[]
    {
        MissingModelEvents > 0 ? "缺模型名" : null,
        Models.Any(item => item.Cost is null && CodexModelCost.HasNoPublicPrice(item.ModelId)) ? "Spark 未计价" : null,
        Models.Any(item => item.Cost is null && !CodexModelCost.HasNoPublicPrice(item.ModelId)) ? "含 0x 待填" : null
    }.Where(item => item is not null));
    public string Format(string format = "N2") => IsComplete
        ? FormatKnownCosts(format)
        : $"{FormatKnownCosts(format)}（{MissingSummary}）";

    public string FormatQuotaCost(string format = "N2")
    {
        if (HasMixedUnits) return Format(format);
        var details = new List<string>();
        if (!IsComplete) details.Add(MissingSummary);
        if (UnknownFastRateEvents > 0) details.Add("Fast 倍率待补");
        if (UnknownUltrafastRateEvents > 0) details.Add("Ultrafast 倍率待补");
        return $"{CurrencySymbol}{QuotaEquivalentCost.ToString(format, CultureInfo.InvariantCulture)}" +
            (details.Count > 0 ? $"（{string.Join("、", details)}）" : "");
    }
    public string SpeedDescription => $"Fast / priority {FastEvents:N0} 条，按 ChatGPT Fast 倍率增加参考费用 ${FastSurcharge:N2}。" +
        (UltrafastEvents > 0 ? $" Ultrafast {UltrafastEvents:N0} 条，按 ChatGPT Ultrafast 倍率增加参考费用 ${UltrafastSurcharge:N2}。" : "") +
        (UnknownTierEvents > 0 ? $" {UnknownTierEvents:N0} 条没有明确速度记录，默认按普速 1x 估算；Token 已计入，若另一台电脑有速度标记，同步可补全。" : "") +
        (UnknownFastRateEvents > 0 ? $" {UnknownFastRateEvents:N0} 条 Fast 记录尚无对应倍率，暂按普速基准估算。" : "") +
        (UnknownUltrafastRateEvents > 0 ? $" {UnknownUltrafastRateEvents:N0} 条 Ultrafast 记录尚无对应倍率，暂按普速基准估算。" : "") +
        " 此项用于额度消耗比较；API Priority 单价是另一种计费口径。\n" + CodexSubscriptionPricing.Description;

    public string MissingPriceDescription
    {
        get
        {
            var missing = Models.Where(item => item.Cost is null)
                .Select(item => $"{item.ModelId}（{item.Usage.Events:N0} 条；{(CodexModelCost.HasNoPublicPrice(item.ModelId) ? "暂无公开 API 单价" : "0x 待填价格")}）").ToList();
            var namedEvents = Models.Where(item => item.Cost is null).Sum(item => item.Usage.Events);
            if (UnpricedEvents > namedEvents) missing.Add($"缺模型名称（{UnpricedEvents - namedEvents:N0} 条；已有 Token，无法选择对应单价。若来自旧版同步数据，请在来源电脑更新程序、完成统计后同步全部历史）");
            return IsComplete ? "" : $"未计价：{UnpricedEvents:N0} 条 / {UnpricedTokens:N0} Token：{string.Join("、", missing)}";
        }
    }

    private IReadOnlyList<ModelCostTotal> EffectiveCostTotals => CostTotals.Count > 0
        ? CostTotals
        : new[] { new ModelCostTotal(CurrencySymbol, "", KnownCost) };

    private string FormatKnownCosts(string format)
    {
        var totals = EffectiveCostTotals;
        var repeatedSymbols = totals.GroupBy(item => item.CurrencySymbol, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return string.Join(" + ", totals.Select(item =>
            FormatAmount(item.Amount, item.CurrencySymbol, format) +
            (repeatedSymbols.Contains(item.CurrencySymbol) && !string.IsNullOrWhiteSpace(item.UnitLabel)
                ? $" [{item.UnitLabel}]"
                : "")));
    }

    internal static string FormatAmount(decimal amount, string currencySymbol, string format)
    {
        var value = amount.ToString(format, CultureInfo.InvariantCulture);
        return string.Equals(currencySymbol, "Credits", StringComparison.OrdinalIgnoreCase)
            ? $"{value} Credits"
            : $"{currencySymbol}{value}";
    }
}

internal static class CodexModelCost
{
    public const string ReserveModelId = "gpt-reserve";
    private const string LunaModelId = "gpt-5.6-luna";

    public static bool IsFastTier(string tier) => tier is "fast" or "priority";
    private static bool IsUltrafastTier(string tier) => tier is "ultrafast" or "ultra_fast";

    // Rates for included ChatGPT usage: https://learn.chatgpt.com/docs/pricing.md
    public static decimal? FastQuotaMultiplier(string modelId) => ModelKey(modelId) switch
    {
        "gpt-6-astra" or "gpt-6.1-sol" or "gpt-6.1-terra" or "gpt-6-sol" or "gpt-6-luna" or "gpt-5.6-sol" or "gpt-5.6-terra" or "gpt-5.6-luna" or "gpt-5.5" or ReserveModelId => 2.5m,
        "gpt-6.3-astra" or "gpt-6.2-sol" or "gpt-6.2-astra" or "gpt-5.4" => 2m,
        _ => null
    };

    private static decimal? UltrafastQuotaMultiplier(string modelId) => ModelKey(modelId) switch
    {
        "gpt-6.2-sol" or "gpt-6.2-astra" => 6m,
        _ => null
    };
    public const string PlaceholderPriceSource = "新模型默认 0x（待填写）；当前按 0 费用统计";
    public const string NoPublicPriceSource = "暂无公开 API 单价（研究预览，不代表免费）：https://learn.chatgpt.com/docs/pricing";
    public static bool HasNoPublicPrice(string modelId) => NormalizeModelId(modelId) == "gpt-5.3-codex-spark";
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PriceSettings, Dictionary<string, PricePreset>> Catalogs = new();

    private static Dictionary<string, PricePreset> BuildCatalog(IEnumerable<PricePreset> catalog, bool openAiOnly = true) => catalog
        .Where(p => !openAiOnly ||
                    (string.Equals(p.Provider, "OpenAI", StringComparison.OrdinalIgnoreCase) && p.CurrencySymbol == "$"))
        .GroupBy(p => NormalizeModelId(string.IsNullOrWhiteSpace(p.ModelId) ? p.Model : p.ModelId))
        .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
    // The catalog is independent of which comparison cards are currently visible.
    // Explicit API ids are preferred; display names of existing presets remain compatible.
    public static ModelCostEstimate Estimate(TokenUsageBucket usage, IEnumerable<PricePreset>? catalog = null)
    {
        var prices = catalog is null
            ? Catalogs.GetValue(PriceSettingsStore.Current, settings => BuildCatalog(settings.CodexPresets))
            : BuildCatalog(catalog);
        return EstimateWith(prices, usage);
    }

    /// <summary>
    /// Estimates a source-group bucket against that group's own presets, so
    /// non-Codex sources (ZCode/DSH/...) price their actual model ids.
    /// </summary>
    public static ModelCostEstimate Estimate(TokenUsageBucket usage, string priceGroup)
    {
        var catalog = PriceSettingsStore.Current.PresetsForGroup(PricePresetGroups.Normalize(priceGroup));
        return EstimateWith(BuildCatalog(catalog, openAiOnly: false), usage);
    }

    private static ModelCostEstimate EstimateWith(Dictionary<string, PricePreset> prices, TokenUsageBucket usage)
    {
        long pricedTokens = 0, pricedEvents = 0;
        decimal quotaBaseCost = 0;
        decimal fastSurcharge = 0, ultrafastSurcharge = 0;
        long fastEvents = 0, ultrafastEvents = 0, knownTierEvents = 0;
        long unknownFastRateEvents = 0, unknownUltrafastRateEvents = 0;
        var models = new List<ModelCostLine>();
        var costTotals = new List<ModelCostTotal>();
        foreach (var (model, tokens) in usage.ModelUsage.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            TryFindPrice(prices, model, out var preset);
            var pending = IsPending(preset);
            decimal? amount = pending ? null : tokens.EstimateCost(preset!.ToProfile());
            var quotaProfile = pending ? null : CodexSubscriptionPricing.GetProfile(model, preset!.ToProfile());
            foreach (var (tier, tierUsage) in tokens.ServiceTierUsage)
            {
                var fast = IsFastTier(tier);
                var ultrafast = IsUltrafastTier(tier);
                if (fast || ultrafast || tier is "default" or "standard")
                    knownTierEvents = TokenCountMath.AddNonNegative(knownTierEvents, tierUsage.Events);
                if (!fast && !ultrafast) continue;

                var factor = fast ? FastQuotaMultiplier(model) : UltrafastQuotaMultiplier(model);
                var surcharge = 0m;
                if (factor is { } multiplier && quotaProfile is not null)
                {
                    var baseline = tierUsage.EstimateCost(quotaProfile);
                    var extraFactor = multiplier - 1;
                    surcharge = baseline > decimal.MaxValue / extraFactor ? decimal.MaxValue : baseline * extraFactor;
                }

                if (fast)
                {
                    fastEvents = TokenCountMath.AddNonNegative(fastEvents, tierUsage.Events);
                    fastSurcharge = AddCosts(fastSurcharge, surcharge);
                    if (factor is null)
                        unknownFastRateEvents = TokenCountMath.AddNonNegative(unknownFastRateEvents, tierUsage.Events);
                }
                else
                {
                    ultrafastEvents = TokenCountMath.AddNonNegative(ultrafastEvents, tierUsage.Events);
                    ultrafastSurcharge = AddCosts(ultrafastSurcharge, surcharge);
                    if (factor is null)
                        unknownUltrafastRateEvents = TokenCountMath.AddNonNegative(unknownUltrafastRateEvents, tierUsage.Events);
                }
            }
            models.Add(new ModelCostLine(model, tokens, amount,
                pending ? "" : preset!.CurrencySymbol,
                pending ? "" : preset!.UnitLabel));
            if (amount is null) continue;
            AddCostTotal(costTotals, preset!.CurrencySymbol, preset.UnitLabel, amount.Value);
            var quotaAmount = tokens.EstimateCost(quotaProfile!);
            quotaBaseCost = AddCosts(quotaBaseCost, quotaAmount);
            pricedTokens = TokenCountMath.AddNonNegative(pricedTokens, tokens.TotalTokens);
            pricedEvents = TokenCountMath.AddNonNegative(pricedEvents, tokens.Events);
        }
        var scalarCost = costTotals.Count == 1 ? costTotals[0].Amount : 0m;
        var hasMixedUnits = costTotals.Count > 1;
        return new ModelCostEstimate(scalarCost, TokenCountMath.SubtractNonNegative(usage.TotalTokens, pricedTokens),
            TokenCountMath.SubtractNonNegative(usage.Events, pricedEvents), models)
        {
            CurrencySymbol = costTotals.Count == 1 ? costTotals[0].CurrencySymbol : hasMixedUnits ? "" : "$",
            CostTotals = costTotals,
            QuotaBaseCost = hasMixedUnits ? 0m : quotaBaseCost,
            FastSurcharge = hasMixedUnits ? 0m : fastSurcharge,
            UltrafastSurcharge = hasMixedUnits ? 0m : ultrafastSurcharge,
            FastEvents = fastEvents,
            UltrafastEvents = ultrafastEvents,
            UnknownTierEvents = TokenCountMath.SubtractNonNegative(usage.Events, knownTierEvents),
            UnknownFastRateEvents = unknownFastRateEvents,
            UnknownUltrafastRateEvents = unknownUltrafastRateEvents
        };
    }

    internal static decimal AddCosts(decimal total, decimal amount) =>
        total > decimal.MaxValue - amount ? decimal.MaxValue : total + amount;

    private static void AddCostTotal(List<ModelCostTotal> totals, string currencySymbol, string unitLabel, decimal amount)
    {
        var index = totals.FindIndex(item =>
            string.Equals(item.CurrencySymbol, currencySymbol, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(item.UnitLabel, unitLabel, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            totals.Add(new ModelCostTotal(currencySymbol, unitLabel, amount));
            return;
        }

        var current = totals[index];
        totals[index] = current with
        {
            Amount = AddCosts(current.Amount, amount)
        };
    }

    public static string NormalizeModelId(string? model)
    {
        var value = (model ?? "").Trim().ToLowerInvariant();
        // Logs report the same model through different gateways ("tencent/hy3",
        // "openai/gpt-6-sol"). The provider prefix is routing, not identity.
        var separator = value.IndexOf('/');
        if (separator > 0 && separator < value.Length - 1)
        {
            value = value[(separator + 1)..];
        }
        value = Regex.Replace(value, @"\s+", "-");
        return value switch
        {
            "gpt-5.6" => "gpt-5.6-sol",
            // The harness reports its own short route id ("deepseek-flash",
            // "deepseek-pro") while the price catalog and older transcripts use
            // the model's published API id, so pricing needs the alias to hit.
            "deepseek-flash" => "deepseek-v4-flash",
            "deepseek-pro" => "deepseek-v4-pro",
            "gemini-3-pro" or "gemini-3-pro-preview" => "gemini-3.1-pro-preview",
            "gemini-3-flash" => "gemini-3-flash-preview",
            _ => value
        };
    }

    public static bool IsReserveModel(string? modelId) => ModelKey(modelId) == ReserveModelId;

    public static TokenUsageBucket? FindModelUsage(TokenUsageBucket usage, string modelId)
    {
        ArgumentNullException.ThrowIfNull(usage);
        var key = ModelKey(modelId);
        var matches = usage.ModelUsage
            .Where(pair => ModelKey(pair.Key) == key)
            .Select(pair => pair.Value)
            .ToArray();
        if (matches.Length == 0)
        {
            return null;
        }

        if (matches.Length == 1)
        {
            return matches[0];
        }

        var aggregate = new TokenUsageBucket { StartLocal = usage.StartLocal };
        foreach (var match in matches)
        {
            aggregate.MergeFrom(match);
        }

        return aggregate;
    }

    public static string DefaultModelId(string provider, string model) =>
        string.Equals(provider, "OpenAI", StringComparison.OrdinalIgnoreCase) ? model switch
        {
            "GPT-6.3 Astra" => "gpt-6.3-astra",
            "GPT-6.2 Sol" => "gpt-6.2-sol",
            "GPT-6.2 Astra" => "gpt-6.2-astra",
            "GPT-6.1 Sol" => "gpt-6.1-sol",
            "GPT-6.1 Terra" => "gpt-6.1-terra",
            "GPT-6 Sol" => "gpt-6-sol",
            "GPT-6 Luna" => "gpt-6-luna",
            "GPT-5.5 Standard Short" => "gpt-5.5",
            "GPT-5.4 Standard Short" => "gpt-5.4",
            "GPT-5.4 mini Short" => "gpt-5.4-mini",
            "GPT-5.2 Reference" => "gpt-5.2",
            _ => ""
        } : model switch
        {
            "Fable 5.1 API" => "claude-fable-5-1",
            "Fable 5.2 API" => "claude-fable-5-2",
            "Opus 5.5 API" => "claude-opus-5-5",
            "Opus 5 API" => "claude-opus-5",
            "Sonnet 5 API" => "claude-sonnet-5",
            "GLM-5.3 Flash" => "glm-5.3-flash",
            "GLM-5.2 1M" => "glm-5.2",
            "MiMo V2.5 Pro" => "mimo-v2.5-pro",
            "V4.1 Flash" or "V4 Flash" when provider.Contains("DeepSeek", StringComparison.OrdinalIgnoreCase) => "deepseek-v4-flash",
            "V4 Pro" when provider.Contains("DeepSeek", StringComparison.OrdinalIgnoreCase) => "deepseek-v4-pro",
            "Gemini 4 Carbon" when provider.Contains("Google", StringComparison.OrdinalIgnoreCase) => "gemini-4-carbon",
            "Gemini 4 Argon" when provider.Contains("Google", StringComparison.OrdinalIgnoreCase) => "gemini-4-argon",
            "Gemini 4 Neon" when provider.Contains("Google", StringComparison.OrdinalIgnoreCase) => "gemini-4-neon",
            "Gemini 4 Hydrogen" when provider.Contains("Google", StringComparison.OrdinalIgnoreCase) => "gemini-4-hydrogen",
            "Gemini 3.8 Flash" when provider.Contains("Google", StringComparison.OrdinalIgnoreCase) => "gemini-3.8-flash",
            "Gemini 3.5 Flash-Lite" when provider.Contains("Google", StringComparison.OrdinalIgnoreCase) => "gemini-3.5-flash-lite",
            "Gemini 3.1 Pro Preview" when provider.Contains("Google", StringComparison.OrdinalIgnoreCase) => "gemini-3.1-pro-preview",
            "Gemini 3 Flash Preview" when provider.Contains("Google", StringComparison.OrdinalIgnoreCase) => "gemini-3-flash-preview",
            "Gemini 2.5 Pro" when provider.Contains("Google", StringComparison.OrdinalIgnoreCase) => "gemini-2.5-pro",
            "Gemini 2.5 Flash" when provider.Contains("Google", StringComparison.OrdinalIgnoreCase) => "gemini-2.5-flash",
            "Gemini 2.5 Flash-Lite" when provider.Contains("Google", StringComparison.OrdinalIgnoreCase) => "gemini-2.5-flash-lite",
            _ => ""
        };

    public static string DescribeModels(TokenUsageBucket usage)
    {
        var models = usage.ModelUsage.OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase).Select(pair =>
        {
            var fast = pair.Value.ServiceTierUsage.Where(p => IsFastTier(p.Key)).Sum(p => p.Value.Events);
            var ultrafast = pair.Value.ServiceTierUsage.Where(p => IsUltrafastTier(p.Key)).Sum(p => p.Value.Events);
            var name = pair.Key;
            if (fast > 0) name += fast == pair.Value.Events ? " · Fast" : $" · Fast {fast:N0} 条";
            if (ultrafast > 0) name += ultrafast == pair.Value.Events ? " · Ultrafast" : $" · Ultrafast {ultrafast:N0} 条";
            return name;
        }).ToList();
        var identified = usage.ModelUsage.Values.Aggregate(0L, (n, b) => TokenCountMath.AddNonNegative(n, b.Events));
        if (identified < usage.Events) models.Add("未识别");
        return models.Count == 0 ? "未识别" : string.Join(" / ", models);
    }

    public static decimal? EstimateQuotaValue(TokenUsageBucket usage, decimal usedPercent) =>
        QuotaMath.EstimateLimit(Estimate(usage).QuotaEquivalentCost, usedPercent);

    public static int AddMissingPresets(PriceSettings settings, IEnumerable<string> models)
    {
        var catalog = BuildCatalog(settings.CodexPresets);
        var count = 0;
        foreach (var model in models.Where(m => !string.IsNullOrWhiteSpace(m)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var key = NormalizeModelId(model);
            if (IsReserveModel(model) || catalog.ContainsKey(key) || catalog.ContainsKey(ModelKey(key))) continue;
            var preset = new PricePreset { Group = PricePresetGroups.Codex, Provider = "OpenAI",
                Model = model, ModelId = model, CurrencySymbol = "$", UnitLabel = "USD / 1M tokens",
                Divisor = 1_000_000m, UncachedInput = 0, CachedInput = 0, CacheWriteInput = 0, Output = 0,
                Source = HasNoPublicPrice(model) ? NoPublicPriceSource : PlaceholderPriceSource };
            settings.CodexPresets.Add(preset);
            catalog[key] = preset;
            count++;
        }
        return count;
    }

    public static int AddMissingGeminiPresets(PriceSettings settings, IEnumerable<string> models)
    {
        var catalog = BuildCatalog(settings.GeminiPresets, openAiOnly: false);
        var count = 0;
        foreach (var model in models.Where(m => !string.IsNullOrWhiteSpace(m)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var key = NormalizeModelId(model);
            if (catalog.ContainsKey(key) || catalog.ContainsKey(ModelKey(key)) || catalog.ContainsKey(FamilyKey(key))) continue;
            var preset = new PricePreset
            {
                Group = PricePresetGroups.Gemini,
                Provider = "Google",
                Model = model,
                ModelId = model,
                CurrencySymbol = "$",
                UnitLabel = "USD / 1M tokens",
                Divisor = 1_000_000m,
                UncachedInput = 0,
                CachedInput = 0,
                CacheWriteInput = 0,
                Output = 0,
                Source = PlaceholderPriceSource
            };
            settings.GeminiPresets.Add(preset);
            catalog[key] = preset;
            count++;
        }
        return count;
    }

    internal static string ModelKey(string? model) => Regex.Replace(NormalizeModelId(model), @"-\d{4}-\d{2}-\d{2}$", "");

    // "hy3-preview-20260421" -> "hy3-preview" (ModelKey drops the date) -> "hy3".
    // Antigravity appends reasoning-effort suffixes ("gemini-4-carbon-medium" -> "gemini-4-carbon").
    internal static string FamilyKey(string? model)
    {
        var stripped = Regex.Replace(ModelKey(model), @"-preview(-.*)?$", "");
        if (stripped.StartsWith("gemini-", StringComparison.Ordinal))
        {
            stripped = Regex.Replace(stripped, @"-(minimal|low|medium|high|extra-high|xhigh|thinking)$", "");
        }
        return stripped;
    }

    internal static bool IsPending(PricePreset? preset) => preset is null ||
        (preset.Source == PlaceholderPriceSource || preset.Source == NoPublicPriceSource) &&
        preset.UncachedInput == 0 && preset.CachedInput == 0 && preset.Output == 0 && (preset.CacheWriteInput ?? 0) == 0;

    private static bool TryFindPrice(Dictionary<string, PricePreset> prices, string model, out PricePreset? preset)
    {
        var key = NormalizeModelId(model);
        if (!prices.TryGetValue(key, out preset))
        {
            prices.TryGetValue(ModelKey(key), out preset);
        }

        // Preview and dated builds are the same tariff family as the priced
        // base model ("tencent/hy3-preview-20260421" -> "hy3"). Endpoint ids
        // ("ep-…") have no family to fall back to and stay unpriced.
        if (preset is null)
        {
            prices.TryGetValue(FamilyKey(key), out preset);
        }

        // Codex reports the post-limit fallback as gpt-reserve. It is not a
        // separately billed API model, so use Luna's four-part price. A
        // non-zero user-supplied reserve price still takes precedence.
        if (IsReserveModel(key) && IsPending(preset))
        {
            prices.TryGetValue(LunaModelId, out preset);
        }

        return preset is not null;
    }
}
