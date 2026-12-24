using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace CodexTokenMonitor;

internal static class PricePresetGroups
{
    public const string Codex = "Codex";
    public const string ClaudeCode = "Claude Code";
    public const string ZCode = "ZCode";
    public const string WorkBuddy = "WorkBuddy";
    public const string Dsh = "DSH";
    public const string Kimi = "Kimi";
    public const string Qoder = "Qoder";
    public const string Gemini = "Gemini";

    public static IReadOnlyList<string> All => UsageSourceRegistry.PriceGroups;

    public static string ForSource(UsageSource source)
    {
        return UsageSourceRegistry.For(source).PriceGroup;
    }

    public static string Normalize(string group)
    {
        return UsageSourceRegistry.ForPriceGroup(group).PriceGroup;
    }
}

internal sealed class PriceSettings
{
    public const int DefaultDisplaySlotCount = 10;
    public Dictionary<string, List<string>> DisplaySlots { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Only the Codex comparison layout changes. The price catalog keeps its original group key.
    private static string DisplaySlotKey(string group) =>
        group == PricePresetGroups.Codex ? "CodexV2" : group;

    public void SetDisplaySlotsForGroup(string group, List<string> slots) =>
        DisplaySlots[DisplaySlotKey(PricePresetGroups.Normalize(group))] = slots;

    public List<string> DisplaySlotsForGroup(string group)
    {
        group = PricePresetGroups.Normalize(group);
        // An older Codex catalog may still start with a previous generation of models.
        var keys = DisplaySlots.TryGetValue(DisplaySlotKey(group), out var saved)
            ? saved.Take(DefaultDisplaySlotCount).ToList()
            : (group == PricePresetGroups.Codex ? PricePreset.DefaultsForGroup(group) : PresetsForGroup(group))
                .Take(DefaultDisplaySlotCount).Select(item => item.SelectionKey).ToList();
        while (keys.Count < DefaultDisplaySlotCount) keys.Add("");
        return keys;
    }

    public IReadOnlyList<PricePreset> DisplayPresetsForGroup(string group)
    {
        var catalog = PresetsForGroup(group);
        return DisplaySlotsForGroup(group)
            .Select(key => catalog.FirstOrDefault(item => string.Equals(item.SelectionKey, key, StringComparison.OrdinalIgnoreCase)))
            .Where(item => item is not null)
            .Select(item => item!.Clone()).ToList();
    }

    public int DisplayOrderVersion { get; set; } = 21;
    public string GptName { get; set; } = "GPT-5.6 Sol";
    public decimal GptUncachedInputPerMillion { get; set; } = 5m;
    public decimal GptCachedInputPerMillion { get; set; } = .50m;
    public decimal? GptCacheWriteInputPerMillion { get; set; } = 6.25m;
    public decimal GptOutputPerMillion { get; set; } = 30m;

    public decimal DeepSeekUncachedInputPerMillion { get; set; } = 1.00m;
    public decimal DeepSeekCachedInputPerMillion { get; set; } = 0.02m;
    public decimal DeepSeekOutputPerMillion { get; set; } = 4.00m;

    public decimal XiaomiUncachedInputCreditsPerToken { get; set; } = 300.00m;
    public decimal XiaomiCachedInputCreditsPerToken { get; set; } = 2.50m;
    public decimal XiaomiOutputCreditsPerToken { get; set; } = 600.00m;
    public List<PricePreset> Presets { get; set; } = new();
    public List<PricePreset> CodexPresets { get; set; } = PricePreset.DefaultsForGroup(PricePresetGroups.Codex).ToList();
    public List<PricePreset> ClaudeCodePresets { get; set; } = PricePreset.DefaultsForGroup(PricePresetGroups.ClaudeCode).ToList();
    public List<PricePreset> ZCodePresets { get; set; } = PricePreset.DefaultsForGroup(PricePresetGroups.ZCode).ToList();
    public List<PricePreset> WorkBuddyPresets { get; set; } = PricePreset.DefaultsForGroup(PricePresetGroups.WorkBuddy).ToList();
    public List<PricePreset> DshPresets { get; set; } = PricePreset.DefaultsForGroup(PricePresetGroups.Dsh).ToList();
    public List<PricePreset> KimiPresets { get; set; } = PricePreset.DefaultsForGroup(PricePresetGroups.Kimi).ToList();
    public List<PricePreset> QoderPresets { get; set; } = PricePreset.DefaultsForGroup(PricePresetGroups.Qoder).ToList();
    public List<PricePreset> GeminiPresets { get; set; } = PricePreset.DefaultsForGroup(PricePresetGroups.Gemini).ToList();

    public PriceProfile ToGptProfile()
    {
        return new PriceProfile(
            string.IsNullOrWhiteSpace(GptName) ? "GPT-5.6 Sol" : GptName.Trim(),
            "$",
            GptUncachedInputPerMillion,
            GptCachedInputPerMillion,
            GptOutputPerMillion,
            1_000_000m,
            CacheWriteInputPerMillion: GptCacheWriteInputPerMillion);
    }

    public PriceProfile ToDeepSeekProfile()
    {
        return new PriceProfile(
            "DeepSeek V4.1 Flash",
            "¥",
            DeepSeekUncachedInputPerMillion,
            DeepSeekCachedInputPerMillion,
            DeepSeekOutputPerMillion,
            1_000_000m,
            PriceSchedule.DeepSeekBeijingPeakDouble);
    }

    public PriceProfile ToXiaomiProfile()
    {
        return new PriceProfile(
            "Xiaomi MiMo V2.5 Pro",
            "Credits",
            XiaomiUncachedInputCreditsPerToken,
            XiaomiCachedInputCreditsPerToken,
            XiaomiOutputCreditsPerToken,
            1m);
    }

    public PriceSettings Clone()
    {
        return new PriceSettings
        {
            DisplaySlots = DisplaySlots.ToDictionary(item => item.Key, item => item.Value.ToList(), StringComparer.OrdinalIgnoreCase),
            DisplayOrderVersion = DisplayOrderVersion,
            GptName = GptName,
            GptUncachedInputPerMillion = GptUncachedInputPerMillion,
            GptCachedInputPerMillion = GptCachedInputPerMillion,
            GptCacheWriteInputPerMillion = GptCacheWriteInputPerMillion,
            GptOutputPerMillion = GptOutputPerMillion,
            DeepSeekUncachedInputPerMillion = DeepSeekUncachedInputPerMillion,
            DeepSeekCachedInputPerMillion = DeepSeekCachedInputPerMillion,
            DeepSeekOutputPerMillion = DeepSeekOutputPerMillion,
            XiaomiUncachedInputCreditsPerToken = XiaomiUncachedInputCreditsPerToken,
            XiaomiCachedInputCreditsPerToken = XiaomiCachedInputCreditsPerToken,
            XiaomiOutputCreditsPerToken = XiaomiOutputCreditsPerToken,
            Presets = Presets.Select(item => item.Clone()).ToList(),
            CodexPresets = CodexPresets.Select(item => item.Clone()).ToList(),
            ClaudeCodePresets = ClaudeCodePresets.Select(item => item.Clone()).ToList(),
            ZCodePresets = ZCodePresets.Select(item => item.Clone()).ToList(),
            WorkBuddyPresets = WorkBuddyPresets.Select(item => item.Clone()).ToList(),
            DshPresets = DshPresets.Select(item => item.Clone()).ToList(),
            KimiPresets = KimiPresets.Select(item => item.Clone()).ToList(),
            QoderPresets = QoderPresets.Select(item => item.Clone()).ToList(),
            GeminiPresets = GeminiPresets.Select(item => item.Clone()).ToList()
        };
    }

    public List<PricePreset> PresetsForGroup(string group)
    {
        return PricePresetGroups.Normalize(group) switch
        {
            PricePresetGroups.ClaudeCode => ClaudeCodePresets,
            PricePresetGroups.ZCode => ZCodePresets,
            PricePresetGroups.WorkBuddy => WorkBuddyPresets,
            PricePresetGroups.Dsh => DshPresets,
            PricePresetGroups.Kimi => KimiPresets,
            PricePresetGroups.Qoder => QoderPresets,
            PricePresetGroups.Gemini => GeminiPresets,
            _ => CodexPresets
        };
    }

    public void SetPresetsForGroup(string group, List<PricePreset> presets)
    {
        switch (PricePresetGroups.Normalize(group))
        {
            case PricePresetGroups.ClaudeCode:
                ClaudeCodePresets = presets;
                break;
            case PricePresetGroups.ZCode:
                ZCodePresets = presets;
                break;
            case PricePresetGroups.WorkBuddy:
                WorkBuddyPresets = presets;
                break;
            case PricePresetGroups.Dsh:
                DshPresets = presets;
                break;
            case PricePresetGroups.Kimi:
                KimiPresets = presets;
                break;
            case PricePresetGroups.Qoder:
                QoderPresets = presets;
                break;
            case PricePresetGroups.Gemini:
                GeminiPresets = presets;
                break;
            default:
                CodexPresets = presets;
                break;
        }
    }
}

internal sealed class PricePreset
{
    internal const string Haiku55Long = "Haiku 5.5 API >100K";
    public const string Gpt61PriceSource = "OpenAI 标准短上下文价（2026-09-30；输入 ≤272K tokens）：https://developers.openai.com/api/docs/pricing";
    public const string KimiPreviewPriceSource = "B.AI 第三方参考价（2026-09-22；非 Kimi 官方账单）：https://docs.b.ai/llmservice/models/kimi-k2.8-preview/";
    public const string OpenAiPriceSource = "OpenAI 标准价（2026-09-05）：https://developers.openai.com/api/docs/pricing";
    internal const string OpenAiStandardSource = "OpenAI 标准短上下文价（2026-12-24，支持写入时按 30 分钟）：https://developers.openai.com/api/docs/pricing";
    private const string ClaudeStandardSource = "Anthropic 标准价（2026-12-24，5 分钟缓存写入）：https://platform.claude.com/docs/en/about-claude/pricing";
    private const string KimiStandardSource = "Kimi API 美元标价（2026-12-24，5 分钟缓存写入）：https://platform.kimi.ai/docs/pricing/chat";
    private const string TokenHubSource = "腾讯云 TokenHub 人民币刊例价（2026-12-24，未计限时折扣）：https://cloud.tencent.com/document/product/1823/133811";
    private const string MiniMaxSource = "MiniMax 标准价（2026-12-24，全球端点）：https://platform.minimax.io/docs/pricing/overview";
    private const string QwenSource = "阿里云百炼模型路由参考价（2026-12-24）：https://help.aliyun.com/zh/model-studio/model-routing";
    private const string GeminiFlashSource = "Google Gemini API 优惠价（截至 2026-12-31）：https://aistudio.google.com/docs/pricing";
    public const string Gpt6PriceSource = "OpenAI 标准价（2026-09-23）：https://developers.openai.com/api/docs/pricing";
    public const string ClaudePriceSource = "Anthropic 标准价（2026-09-23；5 分钟缓存写入）：https://platform.claude.com/docs/en/about-claude/pricing";
    public const string DeepSeekPriceSource = "DeepSeek API 空闲价（2026-12-24，北京时间周一至周五高峰 ×2，节假日除外）：https://api-docs.deepseek.com/zh-cn/quick_start/pricing";
    public const string HunyuanHy4PriceSource = "腾讯混元 Hy4 preview 官方价格（2026-08-28 发布；输入 6 元 / 输出 18 元 / 缓存命中 0.3 元 每百万 tokens）：https://hy.tencent.com/research/hy4-preview";
    public const string QoderAutoPriceSource = "Qoder 会话日志只记录内部路由 id（auto / qfmodel），没有公开 API 单价；按订阅额度折算 ¥99 / 110亿 token = ¥0.009 每百万（可编辑）";
    public const string GeminiPriceSource = "Google Gemini Developer API 标准短上下文价（≤200K tokens）：https://ai.google.dev/gemini-api/docs/pricing";
    public const string Gemini4StandardPriceSource = "Google Gemini Developer API 标准价（2026-12-01 起；仅支持隐式缓存）：https://aistudio.google.com/docs/pricing";
    public string Group { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Model { get; set; } = "";
    public string ModelId { get; set; } = "";
    public string CurrencySymbol { get; set; } = "$";
    public string UnitLabel { get; set; } = "1M tokens";
    public decimal Divisor { get; set; } = 1_000_000m;
    public decimal UncachedInput { get; set; }
    public decimal CachedInput { get; set; }
    public decimal? CacheWriteInput { get; set; }
    public decimal Output { get; set; }
    public string Source { get; set; } = "";
    public PriceSchedule Schedule { get; set; }

    public string DisplayName => string.IsNullOrWhiteSpace(Provider) ? Model : $"{Provider} {Model}".Trim();
    public string SelectionKey => JsonSerializer.Serialize(new[] { Provider, Model, CurrencySymbol, UnitLabel, Divisor.ToString(CultureInfo.InvariantCulture) });
    public string ChoiceLabel => $"{Model} · {CurrencySymbol}";
    public string ScheduleLabel => Schedule == PriceSchedule.DeepSeekBeijingPeakDouble ? "峰谷自动" : "固定价";
    public decimal EffectiveCacheWriteInput => CacheWriteInput ?? UncachedInput;

    public PriceProfile ToProfile()
    {
        return new PriceProfile(
            DisplayName,
            string.IsNullOrWhiteSpace(CurrencySymbol) ? "$" : CurrencySymbol,
            UncachedInput,
            CachedInput,
            Output,
            Divisor <= 0 ? 1_000_000m : Divisor,
            Schedule,
            CacheWriteInput);
    }

    public PricePreset Clone()
    {
        return new PricePreset
        {
            Group = Group,
            Provider = Provider,
            Model = Model,
            ModelId = ModelId,
            CurrencySymbol = CurrencySymbol,
            UnitLabel = UnitLabel,
            Divisor = Divisor,
            UncachedInput = UncachedInput,
            CachedInput = CachedInput,
            CacheWriteInput = CacheWriteInput,
            Output = Output,
            Source = Source,
            Schedule = Schedule
        };
    }

    public static IReadOnlyList<PricePreset> Defaults()
    {
        return new[]
        {
            Preset("OpenAI", "GPT-5.5 Standard Short", "$", "USD / 1M tokens", 1_000_000m, 5.00m, 0.50m, 30.00m, "OpenAI API Pricing"),
            Preset("DeepSeek", "V4.1 Flash", "¥", "CNY / 1M tokens", 1_000_000m, 1.00m, 0.02m, 4.00m, DeepSeekPriceSource, schedule: PriceSchedule.DeepSeekBeijingPeakDouble),
            Preset("DeepSeek", "V4 Pro", "¥", "CNY / 1M tokens", 1_000_000m, 4.50m, 0.15m, 13.50m, DeepSeekPriceSource, schedule: PriceSchedule.DeepSeekBeijingPeakDouble),
            Preset("Xiaomi", "MiMo V2.5 Pro", "Credits", "Credits / token", 1m, 300.00m, 2.50m, 600.00m, "MiMo token plan"),
            Preset("OpenAI", "GPT-6.2 Sol", "$", "USD / 1M tokens", 1_000_000m, 2m, 0.10m, 10m,
                "https://developers.openai.com/api/docs/models/gpt-6.2-sol (Standard, ≤272K, 30m cache write)", cacheWrite: 2.50m),
            Preset("OpenAI", "GPT-6.3 Astra", "$", "USD / 1M tokens", 1_000_000m, 8m, 0.40m, 40m,
                "https://developers.openai.com/api/docs/models/gpt-6.3-astra (Standard, ≤272K, 30m cache write)", cacheWrite: 10m),
            Preset("OpenAI", "GPT-6.2 Astra", "$", "USD / 1M tokens", 1_000_000m, 8m, 0.40m, 40m,
                "https://developers.openai.com/api/docs/models/gpt-6.2-astra (Standard, ≤272K, 30m cache write)", cacheWrite: 10m),
            Preset("OpenAI", "GPT-6 Astra", "$", "USD / 1M tokens", 1_000_000m, 10m, 1m, 50m, "https://developers.openai.com/api/docs/models/gpt-6-astra (Standard)", cacheWrite: 12.5m),
            Preset("OpenAI", "GPT-6 Sol", "$", "USD / 1M tokens", 1_000_000m, 2m, 0.20m, 10m, Gpt6PriceSource, cacheWrite: 2.50m),
            Preset("OpenAI", "GPT-6.1 Sol", "$", "USD / 1M tokens", 1_000_000m, 2m, 0.10m, 10m, Gpt61PriceSource, cacheWrite: 2.50m),
            Preset("OpenAI", "GPT-6.1 Terra", "$", "USD / 1M tokens", 1_000_000m, 1m, 0.05m, 5m, "https://developers.openai.com/api/docs/models/gpt-6.1-terra (Standard, ≤272K)", cacheWrite: 1.25m),
            Preset("OpenAI", "GPT-6 Luna", "$", "USD / 1M tokens", 1_000_000m, 0.10m, 0.01m, 0.50m, Gpt6PriceSource, cacheWrite: 0.125m),
            Preset("OpenAI", "codex-auto-review", "$", "USD / 1M tokens", 1_000_000m, 0.20m, 0.02m, 1.20m, "用户截图参考价（2026-09-05）；未核实为 OpenAI 官方报价，可编辑"),
            Preset("OpenAI", "GPT-5.6 Sol", "$", "USD / 1M tokens", 1_000_000m, 5m, .50m, 30m, OpenAiStandardSource, cacheWrite: 6.25m),
            Preset("OpenAI", "GPT-5.6 Terra", "$", "USD / 1M tokens", 1_000_000m, 2.00m, 0.20m, 12.00m, OpenAiPriceSource, cacheWrite: 2.50m),
            Preset("OpenAI", "GPT-5.6 Luna", "$", "USD / 1M tokens", 1_000_000m, 0.20m, 0.02m, 1.20m, OpenAiPriceSource, cacheWrite: 0.25m),
            Preset("OpenAI", "GPT-5.5 Standard Long", "$", "USD / 1M tokens", 1_000_000m, 10.00m, 1.00m, 45.00m, "历史长上下文对比档"),
            Preset("OpenAI", "GPT-5.5 Priority Short", "$", "USD / 1M tokens", 1_000_000m, 12.50m, 1.25m, 75.00m, "OpenAI priority short context"),
            Preset("OpenAI", "GPT-5.4 Standard Short", "$", "USD / 1M tokens", 1_000_000m, 2.50m, 0.25m, 15.00m, OpenAiPriceSource),
            Preset("OpenAI", "GPT-5.4 mini Short", "$", "USD / 1M tokens", 1_000_000m, 0.75m, 0.075m, 4.50m, OpenAiPriceSource),
            Preset("OpenAI", "GPT-5.4 nano", "$", "USD / 1M tokens", 1_000_000m, .20m, .02m, 1.25m, OpenAiStandardSource),
            Preset("OpenAI", "GPT-5.3 Codex", "$", "USD / 1M tokens", 1_000_000m, 1.75m, .175m, 14m, OpenAiStandardSource),
            Preset("OpenAI", "GPT-5.2 Reference", "$", "USD / 1M tokens", 1_000_000m, 1.75m, 0.175m, 14.00m, "价格库参考档"),
            Preset("OpenAI", "GPT-6.3 Astra Law", "$", "USD / 1M tokens", 1_000_000m, 8m, .40m, 40m, OpenAiStandardSource, cacheWrite: 10m),
            Preset("OpenAI", "GPT-6.3 Astra Healthcare", "$", "USD / 1M tokens", 1_000_000m, 8m, .40m, 40m, OpenAiStandardSource, cacheWrite: 10m),
            Preset("OpenAI", "GPT-6.2 Astra Law", "$", "USD / 1M tokens", 1_000_000m, 8m, .40m, 40m, OpenAiStandardSource, cacheWrite: 10m),
            Preset("OpenAI", "GPT-6.2 Astra Healthcare", "$", "USD / 1M tokens", 1_000_000m, 8m, .40m, 40m, OpenAiStandardSource, cacheWrite: 10m),
            Preset("OpenAI", "GPT-6.2 Sol Healthcare", "$", "USD / 1M tokens", 1_000_000m, 2m, .10m, 10m, OpenAiStandardSource, cacheWrite: 2.50m),
            Preset("OpenAI", "GPT-6.2 Cyber", "$", "USD / 1M tokens", 1_000_000m, 40m, 2m, 200m, OpenAiStandardSource, cacheWrite: 50m),
            Preset("OpenAI", "GPT-6 Cyber", "$", "USD / 1M tokens", 1_000_000m, 20m, 2m, 100m, OpenAiStandardSource, cacheWrite: 25m),
            Preset("OpenAI", "GPT-6 Rosalind", "$", "USD / 1M tokens", 1_000_000m, 10m, 1m, 50m, OpenAiStandardSource, cacheWrite: 12.5m),
            Preset("Xiaomi", "MiMo V2.5 Pro API", "$", "USD / 1M tokens", 1_000_000m, 0.435m, 0.0036m, 0.87m, "MiMo pay-as-you-go"),
            Preset("Xiaomi", "MiMo V2.6 Flash", "¥", "CNY / 1M tokens", 1_000_000m, 1m, .02m, 2m, TokenHubSource),
            Preset("Xiaomi", "Token Plan ¥99 / 110亿", "¥", "CNY / 1M tokens", 1_000_000m, 0.0090m, 0.0090m, 0.0090m, "99元=110亿 token 折算"),
            Preset("Kimi（月之暗面）", "K3.2 Flash", "$", "USD / 1M tokens", 1_000_000m, .30m, .006m, 1.20m, "限销售渠道，" + KimiStandardSource, cacheWrite: .30m),
            Preset("Kimi（月之暗面）", "K3.1 Pro", "$", "USD / 1M tokens", 1_000_000m, 2m, .20m, 10m, KimiStandardSource, cacheWrite: 2m),
            Preset("Kimi（月之暗面）", "K3.1 Pro HighSpeed", "$", "USD / 1M tokens", 1_000_000m, 4m, .20m, 20m, KimiStandardSource, cacheWrite: 4m),
            Preset("Kimi（月之暗面）", "K3", "$", "USD / 1M tokens", 1_000_000m, 3m, .30m, 15m, KimiStandardSource, cacheWrite: 3m),
            Preset("Kimi（月之暗面）", "K2.7 Code", "¥", "CNY / 1M tokens", 1_000_000m, 6.50m, 1.30m, 27.00m, "Kimi API 官方人民币价格"),
            Preset("Kimi（月之暗面）", "K2.7 Code HighSpeed", "¥", "CNY / 1M tokens", 1_000_000m, 13.00m, 2.60m, 54.00m, "Kimi K2.7 Code 官方价格"),
            Preset("Kimi（月之暗面）", "K2.6", "¥", "CNY / 1M tokens", 1_000_000m, 6.50m, 1.10m, 27.00m, "Kimi API 官方人民币价格"),
            Preset("Kimi（月之暗面）", "K2.5", "¥", "CNY / 1M tokens", 1_000_000m, 4.00m, 0.70m, 21.00m, "Kimi API 官方人民币价格"),
            Preset("智谱/Z.AI", "GLM-5.3 Flash", "¥", "CNY / 1M tokens", 1_000_000m, 0.80m, 0.23m, 2.80m, "bigmodel.cn/pricing（2026-09 标准价；缓存存储费暂免）"),
            Preset("智谱/Z.AI", "GLM-5.4", "¥", "CNY / 1M tokens", 1_000_000m, 8m, 2m, 28m, "百炼智谱部署原价（北京）：https://help.aliyun.com/zh/model-studio/glm-5-4-by-zhipu"),
            Preset("智谱/Z.AI", "GLM-5.3", "¥", "CNY / 1M tokens", 1_000_000m, 8m, 2m, 28m, "百炼智谱部署原价（北京）：https://help.aliyun.com/zh/model-studio/glm-5-3-by-zhipu"),
            Preset("智谱/Z.AI", "GLM-5.3 FlashX", "¥", "CNY / 1M tokens", 1_000_000m, 2m, .57m, 7m, "百炼智谱部署原价（北京）：https://help.aliyun.com/zh/model-studio/glm-5-3-flashx-by-zhipu"),
            Preset("智谱/Z.AI", "GLM-5.2 1M", "¥", "CNY / 1M tokens", 1_000_000m, 8.00m, 2.00m, 28.00m, "bigmodel.cn/pricing"),
            Preset("DeepSeek", "V4 Pro", "¥", "CNY / 1M tokens", 1_000_000m, 4.50m, 0.15m, 13.50m, DeepSeekPriceSource, "ZCode", PriceSchedule.DeepSeekBeijingPeakDouble),
            Preset("Xiaomi", "MiMo V2.5 Pro", "Credits", "Credits / token", 1m, 300.00m, 2.50m, 600.00m, "MiMo token plan", "ZCode"),
            Preset("智谱/Z.AI", "GLM-5.1 <=32K", "¥", "CNY / 1M tokens", 1_000_000m, 6.00m, 1.30m, 24.00m, "bigmodel.cn/pricing"),
            Preset("智谱/Z.AI", "GLM-5.1 >32K", "¥", "CNY / 1M tokens", 1_000_000m, 8.00m, 2.00m, 28.00m, "bigmodel.cn/pricing"),
            Preset("智谱/Z.AI", "GLM-4.7 <=32K short out", "¥", "CNY / 1M tokens", 1_000_000m, 2.00m, 0.40m, 8.00m, "bigmodel.cn/pricing"),
            Preset("智谱/Z.AI", "GLM-4.7 <=32K long out", "¥", "CNY / 1M tokens", 1_000_000m, 3.00m, 0.60m, 14.00m, "bigmodel.cn/pricing"),
            Preset("智谱/Z.AI", "GLM-4.7 32K-200K", "¥", "CNY / 1M tokens", 1_000_000m, 4.00m, 0.80m, 16.00m, "bigmodel.cn/pricing"),
            Preset("智谱/Z.AI", "GLM-4.5-Air <=32K short out", "¥", "CNY / 1M tokens", 1_000_000m, 0.80m, 0.16m, 2.00m, "bigmodel.cn/pricing"),
            Preset("智谱/Z.AI", "GLM-4.5-Air <=32K long out", "¥", "CNY / 1M tokens", 1_000_000m, 0.80m, 0.16m, 6.00m, "bigmodel.cn/pricing"),
            Preset("智谱/Z.AI", "GLM-4.5-Air 32K-128K", "¥", "CNY / 1M tokens", 1_000_000m, 1.20m, 0.24m, 8.00m, "bigmodel.cn/pricing"),
            Preset("智谱/Z.AI", "GLM-4.7-FlashX 200K", "¥", "CNY / 1M tokens", 1_000_000m, 0.50m, 0.10m, 3.00m, "bigmodel.cn/pricing"),
            Preset("Doubao", "Seed 2.1 Pro", "¥", "CNY / 1M tokens", 1_000_000m, 6.00m, 1.20m, 30.00m, "Volcano Engine reference"),
            Preset("Doubao", "Seed 2.1 Turbo", "¥", "CNY / 1M tokens", 1_000_000m, 3m, .60m, 15m, "火山方舟标准价（2026-12-24）：https://www.volcengine.com/product/doubao"),
            Preset("Doubao", "Seed 2.0 Pro", "¥", "CNY / 1M tokens", 1_000_000m, 3.20m, 0.80m, 16.00m, "火山方舟模型价格"),
            Preset("MiniMax", "M4", "$", "USD / 1M tokens", 1_000_000m, .80m, .05m, 3.10m, MiniMaxSource),
            Preset("MiniMax", "M4 Highspeed", "$", "USD / 1M tokens", 1_000_000m, 1.60m, .10m, 6.20m, MiniMaxSource),
            Preset("MiniMax", "M3.1 Flash", "$", "USD / 1M tokens", 1_000_000m, .15m, .015m, .60m, MiniMaxSource),
            Preset("MiniMax", "M3 <=512K", "$", "USD / 1M tokens", 1_000_000m, 0.30m, 0.06m, 1.20m, "MiniMax 官方 API 价格"),
            Preset("MiniMax", "M3 512K-1M", "$", "USD / 1M tokens", 1_000_000m, 0.60m, 0.12m, 2.40m, "MiniMax 官方 API 价格"),
            Preset("MiniMax", "M2.7", "$", "USD / 1M tokens", 1_000_000m, 0.30m, 0.06m, 1.20m, "MiniMax / Tencent pricing"),
            Preset("通义千问", "Qwen4 Max", "¥", "CNY / 1M tokens", 1_000_000m, 10m, .50m, 30m, QwenSource + " （5 分钟显式写入按输入价 125% 估算）", cacheWrite: 12.50m),
            Preset("通义千问", "Qwen3.8 Max", "¥", "CNY / 1M tokens", 1_000_000m, 12m, 1.50m, 36m, "阿里云百炼（北京，隐式缓存读取）：https://help.aliyun.com/zh/model-studio/qwen3-8-max", cacheWrite: 15m),
            Preset("通义千问", "Qwen3.8 Flash", "¥", "CNY / 1M tokens", 1_000_000m, .80m, .10m, 2.70m, "阿里云百炼（北京）：https://help.aliyun.com/zh/model-studio/qwen3-8-flash", cacheWrite: 1.25m),
            Preset("通义千问", "Qwen3 Coder Plus <=32K", "¥", "CNY / 1M tokens", 1_000_000m, 4.00m, 0.40m, 16.00m, "阿里云百炼模型价格"),
            Preset("通义千问", "Qwen3 Coder Plus 32K-128K", "¥", "CNY / 1M tokens", 1_000_000m, 6.00m, 0.60m, 24.00m, "阿里云百炼模型价格"),
            Preset("通义千问", "Qwen3 Coder Plus 128K-256K", "¥", "CNY / 1M tokens", 1_000_000m, 10.00m, 1.00m, 40.00m, "阿里云百炼模型价格"),
            Preset("通义千问", "Qwen3 Coder Plus 256K+", "¥", "CNY / 1M tokens", 1_000_000m, 20.00m, 2.00m, 200.00m, "阿里云百炼模型价格"),
            Preset("通义千问", "Qwen3 Coder Flash <=32K", "¥", "CNY / 1M tokens", 1_000_000m, 1.00m, 0.10m, 4.00m, "阿里云百炼模型价格"),
            Preset("通义千问", "Qwen3.7 Plus <=256K", "¥", "CNY / 1M tokens", 1_000_000m, 2.00m, 0.20m, 8.00m, "阿里云百炼模型价格"),
            Preset("通义千问", "Qwen Plus <=128K", "¥", "CNY / 1M tokens", 1_000_000m, 0.80m, 0.08m, 2.00m, "阿里云百炼模型价格"),
            Preset("腾讯混元", "Hunyuan Turbo S", "¥", "CNY / 1M tokens", 1_000_000m, 0.80m, 0.08m, 2.00m, "腾讯混元官方参考"),
            Preset("腾讯混元", "Hunyuan Turbo", "¥", "CNY / 1M tokens", 1_000_000m, 0.70m, 0.07m, 1.40m, "腾讯混元官方参考"),
            Preset("腾讯混元", "Hy3", "¥", "CNY / 1M tokens", 1_000_000m, 1.00m, 0.25m, 4.00m, "腾讯云 TokenHub 官方价格"),
            Preset("腾讯混元", "Hy4 Preview", "¥", "CNY / 1M tokens", 1_000_000m, 6.00m, 0.30m, 18.00m, HunyuanHy4PriceSource),
            Preset("腾讯混元", "Hy4", "¥", "CNY / 1M tokens", 1_000_000m, 6m, .30m, 18m, TokenHubSource),
            Preset("腾讯混元", "Hy4 Flash", "¥", "CNY / 1M tokens", 1_000_000m, .50m, .02m, 2m, TokenHubSource),
            Preset("Claude", "Fable 5 API", "$", "USD / 1M tokens", 1_000_000m, 10.00m, 1.00m, 50.00m, "Anthropic pricing/cache read/write", cacheWrite: 12.50m),
            Preset("Claude", "Fable 5.1 API", "$", "USD / 1M tokens", 1_000_000m, 10m, 0.25m, 50m, ClaudePriceSource, cacheWrite: 12.50m),
            Preset("Claude", "Fable 5.2 API", "$", "USD / 1M tokens", 1_000_000m, 8m, 0.20m, 40m,
                "Anthropic 标准价（2026-11-11；5 分钟缓存写入）：https://platform.claude.com/docs/en/about-claude/pricing", cacheWrite: 10m),
            Preset("Claude", "Opus 5.6 API", "$", "USD / 1M tokens", 1_000_000m, 4m, .20m, 20m, ClaudeStandardSource, cacheWrite: 5m),
            Preset("Claude", "Sonnet 5.6 API", "$", "USD / 1M tokens", 1_000_000m, 2m, .10m, 10m, ClaudeStandardSource, cacheWrite: 2.50m),
            Preset("Claude", "Sonnet 5.5 API", "$", "USD / 1M tokens", 1_000_000m, 2m, .10m, 10m, ClaudeStandardSource, cacheWrite: 2.50m),
            Preset("Claude", "Haiku 5.5 API <=100K", "$", "USD / 1M tokens", 1_000_000m, .10m, .01m, .50m, ClaudeStandardSource, cacheWrite: .125m),
            Preset("Claude", Haiku55Long, "$", "USD / 1M tokens", 1_000_000m, .50m, .05m, 2.50m, ClaudeStandardSource, cacheWrite: .625m),
            Preset("Claude", "Opus 5.5 API", "$", "USD / 1M tokens", 1_000_000m, 4m, 0.20m, 20m, ClaudePriceSource, cacheWrite: 5m),
            Preset("Claude", "Opus 5 API", "$", "USD / 1M tokens", 1_000_000m, 5m, 0.50m, 25m, ClaudePriceSource, cacheWrite: 6.25m),
            Preset("Claude", "Sonnet 5 API", "$", "USD / 1M tokens", 1_000_000m, 2m, 0.20m, 10m, ClaudePriceSource, cacheWrite: 2.50m),
            Preset("Claude", "Opus 4.8 API", "$", "USD / 1M tokens", 1_000_000m, 5.00m, 0.50m, 25.00m, "Anthropic pricing/cache read/write", cacheWrite: 6.25m),
            Preset("DeepSeek", "V4 Pro", "¥", "CNY / 1M tokens", 1_000_000m, 4.50m, 0.15m, 13.50m, DeepSeekPriceSource, "Claude Code", PriceSchedule.DeepSeekBeijingPeakDouble),
            Preset("Xiaomi", "MiMo V2.5 Pro", "Credits", "Credits / token", 1m, 300.00m, 2.50m, 600.00m, "MiMo token plan", "Claude Code"),
            Preset("Claude", "Sonnet 4.8 API", "$", "USD / 1M tokens", 1_000_000m, 3.00m, 0.30m, 15.00m, "Anthropic pricing/cache read/write", cacheWrite: 3.75m),
            Preset("Claude", "Haiku 4.8 API", "$", "USD / 1M tokens", 1_000_000m, 1.00m, 0.10m, 5.00m, "Anthropic pricing/cache read/write", cacheWrite: 1.25m),
            Preset("Claude", "Sonnet 4.6 API", "$", "USD / 1M tokens", 1_000_000m, 3.00m, 0.30m, 15.00m, "Anthropic pricing/cache read/write", cacheWrite: 3.75m),
            Preset("Claude", "Sonnet 4.5 API", "$", "USD / 1M tokens", 1_000_000m, 3.00m, 0.30m, 15.00m, "Anthropic pricing/cache read/write", cacheWrite: 3.75m),
            Preset("Claude", "Opus 4.6 API", "$", "USD / 1M tokens", 1_000_000m, 5.00m, 0.50m, 25.00m, "Anthropic pricing/cache read/write", cacheWrite: 6.25m),
            Preset("Claude", "Haiku 4.5 API", "$", "USD / 1M tokens", 1_000_000m, 1.00m, 0.10m, 5.00m, "Anthropic pricing/cache read/write", cacheWrite: 1.25m),
            Preset("Claude", "Opus 4.6 Fast", "$", "USD / 1M tokens", 1_000_000m, 30.00m, 3.00m, 150.00m, "Anthropic fast mode reference", cacheWrite: 37.50m),
            Preset("xAI", "Grok 4.7", "$", "USD / 1M tokens", 1_000_000m, 2m, .50m, 6m, "Grok 4.7 标准价（2026-12-24）：https://docs.grok.com/developers/models/grok-4.7"),
            Preset("xAI", "Grok 4.3", "$", "USD / 1M tokens", 1_000_000m, 1.25m, 0.25m, 2.50m, "xAI model pricing"),
            Preset("xAI", "Grok Build 0.1", "$", "USD / 1M tokens", 1_000_000m, 1.00m, 0.00m, 2.00m, "xAI coding reference"),
            Preset("Google", "Gemini 4 Carbon", "$", "USD / 1M tokens", 1_000_000m, 4.00m, 0.20m, 20.00m, Gemini4StandardPriceSource),
            Preset("Google", "Gemini 4 Argon", "$", "USD / 1M tokens", 1_000_000m, 4.00m, 0.20m, 20.00m, Gemini4StandardPriceSource),
            Preset("Google", "Gemini 4 Neon", "$", "USD / 1M tokens", 1_000_000m, 3.00m, 0.15m, 15.00m,
                "Google Gemini Developer API 官方定价（2026-11；含隐式缓存读取）：https://ai.google.dev/gemini-api/docs/pricing", cacheWrite: 3.00m),
            Preset("Google", "Gemini 4 Hydrogen", "$", "USD / 1M tokens", 1_000_000m, 1.50m, 0.075m, 7.50m,
                "Google Gemini Developer API 官方定价（2026-11；含隐式缓存读取）：https://ai.google.dev/gemini-api/docs/pricing", cacheWrite: 1.50m),
            Preset("Google", "Gemini Helium", "$", "USD / 1M tokens", 1_000_000m, 1.50m, .075m, 7.50m, "Google Gemini API 标准价（2026-12-24）：https://aistudio.google.com/docs/pricing#gemini-helium"),
            Preset("Google", "Gemini 3.8 Flash", "$", "USD / 1M tokens", 1_000_000m, .75m, .075m, 3.75m, GeminiFlashSource, cacheWrite: .75m),
            Preset("Google", "Gemini 3.6 Flash", "$", "USD / 1M tokens", 1_000_000m, .75m, .075m, 3.75m, GeminiFlashSource, cacheWrite: .75m),
            Preset("Google", "Gemini 3.5 Flash-Lite", "$", "USD / 1M tokens", 1_000_000m, 0.30m, 0.03m, 2.50m, GeminiPriceSource, cacheWrite: 0.30m),
            Preset("Google", "Gemini 3.1 Pro Preview", "$", "USD / 1M tokens", 1_000_000m, 2.00m, 0.20m, 12.00m, GeminiPriceSource, cacheWrite: 2.00m),
            Preset("Google", "Gemini 3 Flash Preview", "$", "USD / 1M tokens", 1_000_000m, 0.50m, 0.05m, 3.00m, GeminiPriceSource, cacheWrite: 0.50m),
            Preset("Google", "Gemini 2.5 Pro", "$", "USD / 1M tokens", 1_000_000m, 1.25m, 0.125m, 10.00m, GeminiPriceSource, cacheWrite: 1.25m),
            Preset("Google", "Gemini 2.5 Flash", "$", "USD / 1M tokens", 1_000_000m, 0.30m, 0.03m, 2.50m, GeminiPriceSource, cacheWrite: 0.30m),
            Preset("Google", "Gemini 2.5 Flash-Lite", "$", "USD / 1M tokens", 1_000_000m, 0.10m, 0.01m, 0.40m, GeminiPriceSource, cacheWrite: 0.10m)
        };
    }

    public static IReadOnlyList<PricePreset> DefaultsForGroup(string group)
    {
        var normalizedGroup = PricePresetGroups.Normalize(group);
        var result = new List<PricePreset>();
        foreach (var extra in GroupExtraPresets(normalizedGroup))
        {
            result.Add(extra.Clone());
        }
        foreach (var preset in Defaults())
        {
            if (result.Any(item => SameCatalogPreset(item, preset)))
            {
                continue;
            }

            var clone = preset.Clone();
            clone.Group = normalizedGroup;
            result.Add(clone);
        }

        return ApplyDefaultDisplayOrder(result, normalizedGroup);
    }

    /// <summary>
    /// Presets that belong to one source group only. Unlike the shared catalog
    /// these are not published API rates: they price a model id the source
    /// actually logs (Qoder's routed "auto", Kimi's preview endpoint id).
    /// </summary>
    public static IEnumerable<PricePreset> GroupExtraPresets(string group)
    {
        var normalizedGroup = PricePresetGroups.Normalize(group);
        if (normalizedGroup == PricePresetGroups.Kimi)
        {
            yield return KimiPreviewReference();
        }
        if (normalizedGroup == PricePresetGroups.Qoder)
        {
            foreach (var route in QoderRoutedModelNames)
            {
                yield return QoderRouteReference(route);
            }
        }
    }

    // Qoder bills through its own subscription and logs opaque route ids instead
    // of published model ids, so each id the session log reports needs a row.
    internal static readonly string[] QoderRoutedModelNames = ["auto", "qfmodel"];

    public static PricePreset QoderAutoReference() => QoderRouteReference("auto");

    public static PricePreset QoderRouteReference(string model) => new()
    {
        Group = PricePresetGroups.Qoder, Provider = "Qoder",
        Model = model, ModelId = model,
        CurrencySymbol = "¥", UnitLabel = "CNY / 1M tokens",
        UncachedInput = 0.0090m, CachedInput = 0.0090m, Output = 0.0090m,
        Source = QoderAutoPriceSource
    };

    // Keep the observed runtime ID while identifying the third-party tariff.
    public static PricePreset KimiPreviewReference() => new()
    {
        Group = PricePresetGroups.Kimi, Provider = "Kimi（月之暗面）",
        Model = "K2.8 Preview", ModelId = "k2d8-preview",
        CurrencySymbol = "$", UnitLabel = "USD / 1M tokens",
        UncachedInput = 1m, CachedInput = 0.25m, CacheWriteInput = 1m, Output = 4m,
        Source = KimiPreviewPriceSource
    };

    private static bool ContainsIgnoreCase(string value, string pattern)
    {
        return value.Contains(pattern, StringComparison.OrdinalIgnoreCase);
    }

    internal static List<PricePreset> ApplyDefaultDisplayOrder(List<PricePreset> presets, string group)
    {
        (string Provider, string Model)[] preferred = PricePresetGroups.Normalize(group) switch
        {
            PricePresetGroups.ClaudeCode => [("Claude", "Fable 5.2 API")],
            PricePresetGroups.ZCode => [("智谱/Z.AI", "GLM-5.3 Flash")],
            PricePresetGroups.WorkBuddy => [("Kimi（月之暗面）", "K3")],
            PricePresetGroups.Dsh => [("DeepSeek", "V4.1 Flash")],
            PricePresetGroups.Kimi => [("Kimi（月之暗面）", "K2.8 Preview")],
            PricePresetGroups.Qoder => [("通义千问", "Qwen3 Coder Plus <=32K")],
            PricePresetGroups.Gemini => [("Google", "Gemini 4 Carbon")],
            _ => [
                ("OpenAI", "GPT-6.3 Astra"),
                ("OpenAI", "GPT-6.2 Sol"),
                ("DeepSeek", "V4.1 Flash"),
                ("Xiaomi", "MiMo V2.5 Pro"),
                ("OpenAI", "GPT-6.2 Astra")
            ]
        };
        var ordered = new List<PricePreset>();
        foreach (var key in preferred)
        {
            var match = presets.FirstOrDefault(item =>
                string.Equals(item.Provider, key.Provider, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.Model, key.Model, StringComparison.OrdinalIgnoreCase));
            if (match is not null) ordered.Add(match);
        }

        ordered.AddRange(presets.Where(item => !ordered.Any(existing => SameCatalogPreset(existing, item))));
        return ordered;
    }

    private static bool SameCatalogPreset(PricePreset first, PricePreset second)
    {
        return string.Equals(first.Provider, second.Provider, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(first.Model, second.Model, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(first.CurrencySymbol, second.CurrencySymbol, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(first.UnitLabel, second.UnitLabel, StringComparison.OrdinalIgnoreCase) &&
               first.Divisor == second.Divisor;
    }

    private static PricePreset Preset(
        string provider,
        string model,
        string currency,
        string unit,
        decimal divisor,
        decimal input,
        decimal cached,
        decimal output,
        string source,
        string group = "",
        PriceSchedule schedule = PriceSchedule.Flat,
        decimal? cacheWrite = null)
    {
        return new PricePreset
        {
            Group = group,
            Provider = provider,
            Model = model,
            ModelId = CodexModelCost.DefaultModelId(provider, model),
            CurrencySymbol = currency,
            UnitLabel = unit,
            Divisor = divisor,
            UncachedInput = input,
            CachedInput = cached,
            CacheWriteInput = cacheWrite,
            Output = output,
            Source = source,
            Schedule = schedule
        };
    }
}

internal static class PriceSettingsStore
{
    private const string FolderName = "CodexTokenMonitor";
    private const string FileName = "price-settings.json";
    private const string Hy4PreviewModelName = "Hy4 Preview";
    private const string CarbonIntroPriceSource = "Google Gemini Developer API 官方定价（2026-11；含隐式缓存读取；12月1日起标准价 $4/$0.20/$20）：https://ai.google.dev/gemini-api/docs/pricing";
    private const string ArgonIntroPriceSource = "Google Gemini Developer API 官方定价（2026-11；含隐式缓存读取）：https://ai.google.dev/gemini-api/docs/pricing";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly object SyncRoot = new();
    private static readonly Dictionary<string, SettingsState> States = new(StringComparer.OrdinalIgnoreCase);

    public static PriceSettings Current => Load();

    public static PriceSettings Defaults()
    {
        var settings = new PriceSettings
        {
            DisplayOrderVersion = 21,
            Presets = new(),
            CodexPresets = ApplyDefaultDisplayOrder(
                NormalizeGroupPresets(PricePreset.DefaultsForGroup(PricePresetGroups.Codex), PricePresetGroups.Codex),
                PricePresetGroups.Codex),
            ClaudeCodePresets = ApplyDefaultDisplayOrder(
                NormalizeGroupPresets(PricePreset.DefaultsForGroup(PricePresetGroups.ClaudeCode), PricePresetGroups.ClaudeCode),
                PricePresetGroups.ClaudeCode),
            ZCodePresets = ApplyDefaultDisplayOrder(
                NormalizeGroupPresets(PricePreset.DefaultsForGroup(PricePresetGroups.ZCode), PricePresetGroups.ZCode),
                PricePresetGroups.ZCode),
            WorkBuddyPresets = ApplyDefaultDisplayOrder(
                NormalizeGroupPresets(PricePreset.DefaultsForGroup(PricePresetGroups.WorkBuddy), PricePresetGroups.WorkBuddy),
                PricePresetGroups.WorkBuddy),
            DshPresets = ApplyDefaultDisplayOrder(
                NormalizeGroupPresets(PricePreset.DefaultsForGroup(PricePresetGroups.Dsh), PricePresetGroups.Dsh),
                PricePresetGroups.Dsh),
            KimiPresets = ApplyDefaultDisplayOrder(
                NormalizeGroupPresets(PricePreset.DefaultsForGroup(PricePresetGroups.Kimi), PricePresetGroups.Kimi),
                PricePresetGroups.Kimi),
            QoderPresets = ApplyDefaultDisplayOrder(
                NormalizeGroupPresets(PricePreset.DefaultsForGroup(PricePresetGroups.Qoder), PricePresetGroups.Qoder),
                PricePresetGroups.Qoder),
            GeminiPresets = ApplyDefaultDisplayOrder(
                NormalizeGroupPresets(PricePreset.DefaultsForGroup(PricePresetGroups.Gemini), PricePresetGroups.Gemini),
                PricePresetGroups.Gemini)
        };
        return settings;
    }

    public static void Save(PriceSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var normalized = Normalize(settings);
        var path = GetPath();
        lock (SyncRoot)
        {
            var state = GetState(path);
            try
            {
                // A default/fallback editor snapshot is not permission to replace
                // an unreadable user file. Validate before the atomic replacement.
                state.HadFile |= File.Exists(path);
                var existing = ReadFile(path);
                if (existing is null && state.HadFile)
                    throw new FileNotFoundException("Previously observed price settings are missing.", path);
                if (existing is not null) _ = Normalize(Deserialize(existing));
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
                var json = JsonSerializer.Serialize(normalized, JsonOptions);
                WriteAtomically(path, json);
                state.LastGood = normalized;
                state.LastJson = json;
                state.HadFile = true;
                state.Failure = null;
                RememberOperation(state);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                state.Failure = ex;
                RememberOperation(state);
                CacheOperationDiagnostics.Report(path, nameof(Save), ex);
                throw;
            }
        }
    }

    public static string GptSubtitle()
    {
        var name = Current.ToGptProfile().Name;
        const string prefix = "GPT-5.5 ";
        return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? name[prefix.Length..]
            : name;
    }

    public static IReadOnlyList<PricePreset> DisplayPresetsForSource(UsageSource source, int count)
    {
        return DisplayPresetsForGroup(PricePresetGroups.ForSource(source), count);
    }

    public static IReadOnlyList<PricePreset> DisplayPresetsForGroup(string group, int count)
    {
        var candidates = Current.DisplayPresetsForGroup(group);
        return count <= 0 ? candidates : candidates.Take(count).ToList();
    }

    private static bool ContainsIgnoreCase(string value, string pattern)
    {
        return value.Contains(pattern, StringComparison.OrdinalIgnoreCase);
    }

    public static PriceSettings Load(bool forceReload = false)
    {
        var path = GetPath();
        lock (SyncRoot)
        {
            var state = GetState(path);
            var operation = CacheOperationDiagnostics.CurrentOperation;
            if (!forceReload && operation is not null && state.Operations.TryGetValue(operation, out var snapshot))
            {
                if (snapshot.Failure is not null)
                    CacheOperationDiagnostics.Report(path, nameof(Load), snapshot.Failure);
                return snapshot.Settings;
            }
            if (!forceReload && operation is null && (state.LastGood is not null || state.Failure is not null))
            {
                if (state.Failure is not null)
                    CacheOperationDiagnostics.Report(path, nameof(Load), state.Failure);
                return state.LastGood ?? state.Fallback;
            }

            try
            {
                state.HadFile |= File.Exists(path);
                var json = ReadFile(path);
                if (json is null)
                {
                    if (state.HadFile)
                        throw new FileNotFoundException("Previously loaded price settings are missing.", path);
                    state.LastGood ??= Defaults();
                    state.LastJson = null;
                }
                else if (state.LastGood is null || !string.Equals(json, state.LastJson, StringComparison.Ordinal))
                {
                    var normalized = Normalize(Deserialize(json));
                    var normalizedJson = JsonSerializer.Serialize(normalized, JsonOptions);
                    if (!string.Equals(json.Trim(), normalizedJson.Trim(), StringComparison.Ordinal))
                    {
                        WriteAtomically(path, normalizedJson);
                        json = normalizedJson;
                    }
                    state.LastGood = normalized;
                    state.LastJson = json;
                    state.HadFile = true;
                }

                state.Failure = null;
                RememberOperation(state);
                return state.LastGood!;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                state.Failure = ex;
                RememberOperation(state);
                CacheOperationDiagnostics.Report(path, nameof(Load), ex);
                // Keep a stable last-good object for model-cost catalogs. Failed
                // reads are never installed as a successful pricing configuration.
                return state.LastGood ?? state.Fallback;
            }
        }
    }

    private static PriceSettings Deserialize(string json)
    {
        var settings = JsonSerializer.Deserialize<PriceSettings>(json)
            ?? throw new JsonException("Price settings must contain a settings object.");
        List<PricePreset>?[] groups = [settings.Presets, settings.CodexPresets, settings.ClaudeCodePresets,
            settings.ZCodePresets, settings.WorkBuddyPresets, settings.DshPresets, settings.KimiPresets,
            settings.QoderPresets, settings.GeminiPresets];
        if (groups.Any(group => group is null || group.Any(preset => preset is null)))
            throw new JsonException("Price preset collections and their entries must not be null.");
        if (settings.DisplaySlots is null || settings.DisplaySlots.Values.Any(slots => slots is null || slots.Any(key => key is null)))
            throw new JsonException("Price display slots and their entries must not be null.");
        return settings;
    }

    private static string? ReadFile(string path)
    {
        try { return File.ReadAllText(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static SettingsState GetState(string path)
    {
        if (!States.TryGetValue(path, out var state)) States[path] = state = new SettingsState();
        return state;
    }

    private static void RememberOperation(SettingsState state)
    {
        if (CacheOperationDiagnostics.CurrentOperation is not { } operation) return;
        state.Operations.Remove(operation);
        state.Operations.Add(operation, new ReadSnapshot(state.LastGood ?? state.Fallback, state.Failure));
    }

    private sealed record ReadSnapshot(PriceSettings Settings, Exception? Failure);

    private sealed class SettingsState
    {
        public PriceSettings? LastGood { get; set; }
        private PriceSettings? fallback;
        public PriceSettings Fallback => fallback ??= Defaults();
        public string? LastJson { get; set; }
        public bool HadFile { get; set; }
        public ConditionalWeakTable<CacheOperationDiagnostics, ReadSnapshot> Operations { get; } = new();
        public Exception? Failure { get; set; }
    }

    private static void WriteAtomically(string path, string contents)
    {
        var temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, contents);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    internal static PriceSettings Normalize(PriceSettings settings)
    {
        var defaults = Defaults();
        var codexPresets = NormalizeGroupPresets(SelectConfiguredPresets(settings, PricePresetGroups.Codex), PricePresetGroups.Codex);
        var claudePresets = NormalizeGroupPresets(SelectConfiguredPresets(settings, PricePresetGroups.ClaudeCode), PricePresetGroups.ClaudeCode);
        var zCodePresets = NormalizeGroupPresets(SelectConfiguredPresets(settings, PricePresetGroups.ZCode), PricePresetGroups.ZCode);
        var workBuddyPresets = NormalizeGroupPresets(SelectConfiguredPresets(settings, PricePresetGroups.WorkBuddy), PricePresetGroups.WorkBuddy);
        var dshPresets = NormalizeGroupPresets(SelectConfiguredPresets(settings, PricePresetGroups.Dsh), PricePresetGroups.Dsh);
        var kimiPresets = NormalizeGroupPresets(SelectConfiguredPresets(settings, PricePresetGroups.Kimi), PricePresetGroups.Kimi);
        var qoderPresets = NormalizeGroupPresets(SelectConfiguredPresets(settings, PricePresetGroups.Qoder), PricePresetGroups.Qoder);
        var geminiPresets = NormalizeGroupPresets(SelectConfiguredPresets(settings, PricePresetGroups.Gemini), PricePresetGroups.Gemini);
        var shouldRefreshDefaults = settings.DisplayOrderVersion < defaults.DisplayOrderVersion;
        if (shouldRefreshDefaults)
        {
            // A version bump may add catalog presets; merge them into saved
            // settings before re-applying the default display order.
            MergeMissingDefaults(codexPresets, PricePresetGroups.Codex);
            MergeMissingDefaults(claudePresets, PricePresetGroups.ClaudeCode);
            MergeMissingDefaults(zCodePresets, PricePresetGroups.ZCode);
            MergeMissingDefaults(workBuddyPresets, PricePresetGroups.WorkBuddy);
            MergeMissingDefaults(dshPresets, PricePresetGroups.Dsh);
            MergeMissingDefaults(kimiPresets, PricePresetGroups.Kimi);
            MergeMissingDefaults(qoderPresets, PricePresetGroups.Qoder);
            MergeMissingDefaults(geminiPresets, PricePresetGroups.Gemini);
            codexPresets = ApplyDefaultDisplayOrder(codexPresets, PricePresetGroups.Codex);
            claudePresets = ApplyDefaultDisplayOrder(claudePresets, PricePresetGroups.ClaudeCode);
            zCodePresets = ApplyDefaultDisplayOrder(zCodePresets, PricePresetGroups.ZCode);
            workBuddyPresets = ApplyDefaultDisplayOrder(workBuddyPresets, PricePresetGroups.WorkBuddy);
            dshPresets = ApplyDefaultDisplayOrder(dshPresets, PricePresetGroups.Dsh);
            kimiPresets = ApplyDefaultDisplayOrder(kimiPresets, PricePresetGroups.Kimi);
            qoderPresets = ApplyDefaultDisplayOrder(qoderPresets, PricePresetGroups.Qoder);
            geminiPresets = ApplyDefaultDisplayOrder(geminiPresets, PricePresetGroups.Gemini);
        }

        // Hy4 preview shipped as an unfilled 0x row before Tencent published its
        // tariff. Saved settings never absorb changed defaults, so fill the
        // official rate into rows the user never priced. A non-zero (edited)
        // row always wins.
        var hy4Official = defaults.CodexPresets.FirstOrDefault(item =>
            string.Equals(item.Model, Hy4PreviewModelName, StringComparison.OrdinalIgnoreCase));
        if (hy4Official is not null)
        {
            FillPublishedRate(codexPresets, hy4Official);
            FillPublishedRate(claudePresets, hy4Official);
            FillPublishedRate(zCodePresets, hy4Official);
            FillPublishedRate(workBuddyPresets, hy4Official);
            FillPublishedRate(dshPresets, hy4Official);
            FillPublishedRate(kimiPresets, hy4Official);
            FillPublishedRate(qoderPresets, hy4Official);
            FillPublishedRate(geminiPresets, hy4Official);
        }

        var gptName = string.IsNullOrWhiteSpace(settings.GptName)
            ? defaults.GptName
            : settings.GptName.Trim();
        if (string.Equals(gptName, "GPT-5.5 Standard Short", StringComparison.OrdinalIgnoreCase) ||
            IsRetiredTieredPresetName(gptName))
        {
            gptName = defaults.GptName;
        }

        var oldGptDefault = gptName == "GPT-5.6 Sol" && settings.GptUncachedInputPerMillion == 4m &&
            settings.GptCachedInputPerMillion == .4m && settings.GptOutputPerMillion == 20m &&
            settings.GptCacheWriteInputPerMillion is null or 5m;

        var normalized = new PriceSettings
        {
            DisplayOrderVersion = defaults.DisplayOrderVersion,
            GptName = gptName,
            GptUncachedInputPerMillion = oldGptDefault ? defaults.GptUncachedInputPerMillion : PositiveOrDefault(settings.GptUncachedInputPerMillion, defaults.GptUncachedInputPerMillion),
            GptCachedInputPerMillion = oldGptDefault ? defaults.GptCachedInputPerMillion : PositiveOrDefault(settings.GptCachedInputPerMillion, defaults.GptCachedInputPerMillion),
            GptCacheWriteInputPerMillion = !oldGptDefault && settings.GptCacheWriteInputPerMillion is >= 0m
                ? settings.GptCacheWriteInputPerMillion
                : defaults.GptCacheWriteInputPerMillion,
            GptOutputPerMillion = oldGptDefault ? defaults.GptOutputPerMillion : PositiveOrDefault(settings.GptOutputPerMillion, defaults.GptOutputPerMillion),
            DeepSeekUncachedInputPerMillion = shouldRefreshDefaults
                ? defaults.DeepSeekUncachedInputPerMillion
                : PositiveOrDefault(settings.DeepSeekUncachedInputPerMillion, defaults.DeepSeekUncachedInputPerMillion),
            DeepSeekCachedInputPerMillion = shouldRefreshDefaults
                ? defaults.DeepSeekCachedInputPerMillion
                : PositiveOrDefault(settings.DeepSeekCachedInputPerMillion, defaults.DeepSeekCachedInputPerMillion),
            DeepSeekOutputPerMillion = shouldRefreshDefaults
                ? defaults.DeepSeekOutputPerMillion
                : PositiveOrDefault(settings.DeepSeekOutputPerMillion, defaults.DeepSeekOutputPerMillion),
            XiaomiUncachedInputCreditsPerToken = PositiveOrDefault(settings.XiaomiUncachedInputCreditsPerToken, defaults.XiaomiUncachedInputCreditsPerToken),
            XiaomiCachedInputCreditsPerToken = PositiveOrDefault(settings.XiaomiCachedInputCreditsPerToken, defaults.XiaomiCachedInputCreditsPerToken),
            XiaomiOutputCreditsPerToken = PositiveOrDefault(settings.XiaomiOutputCreditsPerToken, defaults.XiaomiOutputCreditsPerToken),
            Presets = new(),
            CodexPresets = codexPresets,
            ClaudeCodePresets = claudePresets,
            ZCodePresets = zCodePresets,
            WorkBuddyPresets = workBuddyPresets,
            DshPresets = dshPresets,
            KimiPresets = kimiPresets,
            QoderPresets = qoderPresets,
            GeminiPresets = geminiPresets
        };
        foreach (var group in PricePresetGroups.All)
        {
            // Capture the saved ordering before any legacy catalog-order migration.
            // Selection keys carry identity only; costs always come from the live catalog.
            var keys = settings.DisplaySlotsForGroup(group);
            var catalog = normalized.PresetsForGroup(group);
            normalized.SetDisplaySlotsForGroup(group, keys.Select(key =>
            {
                if (catalog.Any(item => string.Equals(item.SelectionKey, key, StringComparison.OrdinalIgnoreCase))) return key;
                var original = settings.PresetsForGroup(group).FirstOrDefault(item =>
                    string.Equals(item.SelectionKey, key, StringComparison.OrdinalIgnoreCase));
                var migratedKey = original is null ? "" : NormalizePreset(original, group).SelectionKey;
                return catalog.Any(item => string.Equals(item.SelectionKey, migratedKey, StringComparison.OrdinalIgnoreCase))
                    ? migratedKey : "";
            }).ToList());
        }
        return normalized;
    }

    // Overwrites only placeholder rows: every rate is still 0, so the user has
    // never entered a price for that model.
    private static void FillPublishedRate(List<PricePreset> presets, PricePreset published)
    {
        foreach (var preset in presets)
        {
            if (!string.Equals(preset.Model, Hy4PreviewModelName, StringComparison.OrdinalIgnoreCase)) continue;
            if (preset.UncachedInput != 0 || preset.CachedInput != 0 || preset.Output != 0 || (preset.CacheWriteInput ?? 0) != 0) continue;
            preset.UncachedInput = published.UncachedInput;
            preset.CachedInput = published.CachedInput;
            preset.Output = published.Output;
            preset.CacheWriteInput = published.CacheWriteInput;
            preset.CurrencySymbol = published.CurrencySymbol;
            preset.UnitLabel = published.UnitLabel;
            preset.Divisor = published.Divisor;
            preset.Source = published.Source;
        }
    }

    private static IReadOnlyList<PricePreset> SelectConfiguredPresets(PriceSettings settings, string group)
    {
        if (settings.DisplayOrderVersion < 7 && settings.Presets.Count > 0)
        {
            return SplitLegacyPresets(settings.Presets, group);
        }

        var direct = settings.PresetsForGroup(group);
        if (direct.Count > 0)
        {
            return direct;
        }

        if (settings.Presets.Count > 0)
        {
            return settings.Presets.Where(item =>
                PricePresetGroups.Normalize(string.IsNullOrWhiteSpace(item.Group) ? InferGroup(item) : item.Group) ==
                PricePresetGroups.Normalize(group)).ToList();
        }

        return PricePreset.DefaultsForGroup(group);
    }

    private static IReadOnlyList<PricePreset> SplitLegacyPresets(IReadOnlyList<PricePreset> presets, string group)
    {
        var normalizedGroup = PricePresetGroups.Normalize(group);
        var groupDefaults = PricePreset.DefaultsForGroup(normalizedGroup);
        var allDefaults = PricePreset.Defaults();

        return presets
            .Where(item => PricePresetGroups.Normalize(item.Group) == normalizedGroup)
            .Where(item =>
                PricePresetGroups.Normalize(InferGroup(item)) == normalizedGroup ||
                groupDefaults.Any(defaultItem => SameCatalogPreset(defaultItem, item)) ||
                !allDefaults.Any(defaultItem => SameCatalogPreset(defaultItem, item)))
            .ToList();
    }

    private static void MergeMissingDefaults(List<PricePreset> saved, string group)
    {
        var normalizedGroup = PricePresetGroups.Normalize(group);
        foreach (var preset in PricePreset.GroupExtraPresets(normalizedGroup).Concat(PricePreset.Defaults()))
        {
            if (saved.Any(item => SameCatalogPreset(item, preset)))
            {
                continue;
            }

            var clone = preset.Clone();
            clone.Group = normalizedGroup;
            saved.Add(clone);
        }
    }

    private static List<PricePreset> ApplyDefaultDisplayOrder(List<PricePreset> presets, string group)
    {
        if (PricePresetGroups.Normalize(group) == PricePresetGroups.Codex)
            return PricePreset.ApplyDefaultDisplayOrder(presets, group);

        var preferred = new (string Group, string Provider, string Model)[]
        {
            ("Claude Code", "Claude", "Fable 5.2 API"),
            ("Claude Code", "DeepSeek", "V4.1 Flash"),
            ("Claude Code", "Xiaomi", "MiMo V2.5 Pro"),
            ("Claude Code", "Claude", "Opus 5.6 API"),
            ("Claude Code", "Claude", "Sonnet 5.6 API"),
            ("Claude Code", "Claude", "Haiku 5.5 API <=100K"),
            ("ZCode", "智谱/Z.AI", "GLM-5.3 Flash"),
            ("ZCode", "DeepSeek", "V4.1 Flash"),
            ("ZCode", "智谱/Z.AI", "GLM-5.4"),
            ("ZCode", "智谱/Z.AI", "GLM-5.3"),
            ("ZCode", "智谱/Z.AI", "GLM-5.2 1M"),
            ("ZCode", "Xiaomi", "MiMo V2.5 Pro"),
            ("WorkBuddy", "Kimi（月之暗面）", "K3"),
            ("WorkBuddy", "DeepSeek", "V4.1 Flash"),
            ("WorkBuddy", "腾讯混元", "Hy4"),
            ("WorkBuddy", "腾讯混元", "Hy4 Flash"),
            ("WorkBuddy", "智谱/Z.AI", "GLM-5.2 1M"),
            ("DSH", "DeepSeek", "V4.1 Flash"),
            ("DSH", "DeepSeek", "V4 Pro"),
            ("DSH", "Xiaomi", "MiMo V2.5 Pro"),
            ("DSH", "OpenAI", "GPT-5.6 Sol"),
            ("Kimi", "Kimi（月之暗面）", "K2.8 Preview"),
            ("Kimi", "DeepSeek", "V4.1 Flash"),
            ("Kimi", "Xiaomi", "MiMo V2.5 Pro"),
            ("Kimi", "Kimi（月之暗面）", "K3.1 Pro"),
            ("Kimi", "Kimi（月之暗面）", "K3.2 Flash"),
            ("Qoder", "通义千问", "Qwen3 Coder Plus <=32K"),
            ("Qoder", "DeepSeek", "V4.1 Flash"),
            ("Qoder", "通义千问", "Qwen4 Max"),
            ("Gemini", "Google", "Gemini 4 Carbon"),
            ("Gemini", "Google", "Gemini 4 Neon"),
            ("Gemini", "Google", "Gemini Helium"),
            ("Gemini", "Google", "Gemini 4 Hydrogen"),
            ("Gemini", "Google", "Gemini 3.8 Flash"),
            ("Gemini", "Google", "Gemini 3.1 Pro Preview"),
            ("Gemini", "Google", "Gemini 2.5 Pro"),
            ("Gemini", "DeepSeek", "V4.1 Flash"),
            ("Gemini", "OpenAI", "GPT-6.2 Sol")
        };

        var ordered = new List<PricePreset>();
        foreach (var key in preferred)
        {
            if (PricePresetGroups.Normalize(key.Group) != PricePresetGroups.Normalize(group))
            {
                continue;
            }

            var match = presets.FirstOrDefault(item =>
                PricePresetGroups.Normalize(item.Group) == PricePresetGroups.Normalize(key.Group) &&
                string.Equals(item.Provider, key.Provider, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.Model, key.Model, StringComparison.OrdinalIgnoreCase));
            if (match is not null && !ordered.Any(item => SameCatalogPreset(item, match)))
            {
                ordered.Add(match);
            }
        }

        ordered.AddRange(presets.Where(item => !ordered.Any(existing => SameCatalogPreset(existing, item))));
        return ordered;
    }

    private static List<PricePreset> NormalizeGroupPresets(IEnumerable<PricePreset>? presets, string group)
    {
        var normalizedGroup = PricePresetGroups.Normalize(group);
        var input = presets?.ToList();
        var source = (input is { Count: > 0 } ? input : PricePreset.DefaultsForGroup(normalizedGroup))
            .Concat(PricePreset.DefaultsForGroup(normalizedGroup))
            .Where(item => !string.IsNullOrWhiteSpace(item.Model))
            .Where(item => !IsRetiredPreset(item))
            .Select(item => NormalizePreset(item, normalizedGroup))
            .ToList();

        var result = new List<PricePreset>();
        foreach (var preset in source)
        {
            if (!result.Any(item => SameCatalogPreset(item, preset)))
            {
                result.Add(preset);
            }
        }

        return result;
    }

    private static PricePreset NormalizePreset(PricePreset item, string group)
    {
        var normalized = new PricePreset
        {
            Group = PricePresetGroups.Normalize(group),
            Provider = item.Provider.Trim(),
            Model = item.Model.Trim(),
            ModelId = string.IsNullOrWhiteSpace(item.ModelId)
                ? CodexModelCost.DefaultModelId(item.Provider, item.Model)
                : item.ModelId.Trim(),
            CurrencySymbol = string.IsNullOrWhiteSpace(item.CurrencySymbol) ? "$" : item.CurrencySymbol.Trim(),
            UnitLabel = string.IsNullOrWhiteSpace(item.UnitLabel) ? "1M tokens" : item.UnitLabel.Trim(),
            Divisor = item.Divisor <= 0 ? 1_000_000m : item.Divisor,
            UncachedInput = PositiveOrDefault(item.UncachedInput, 0),
            CachedInput = PositiveOrDefault(item.CachedInput, 0),
            CacheWriteInput = item.CacheWriteInput is >= 0m ? item.CacheWriteInput : null,
            Output = PositiveOrDefault(item.Output, 0),
            Source = item.Source.Trim(),
            Schedule = item.Schedule
        };

        RefreshOldOpenAiDefault(normalized);
        RefreshGemini4IntroPrice(normalized);
        // Earlier builds discover new model ids as zero-price placeholders.
        // Replace only untouched placeholders so they cannot shadow the published tariff.
        if (normalized.Source == CodexModelCost.PlaceholderPriceSource && CodexModelCost.IsPending(normalized) &&
            !string.IsNullOrEmpty(normalized.ModelId) && !CodexModelCost.HasNoPublicPrice(normalized.ModelId))
        {
            var key = CodexModelCost.ModelKey(normalized.ModelId);
            var family = CodexModelCost.FamilyKey(key);
            var candidates = PricePreset.Defaults().Where(p => p.Provider == normalized.Provider && p.ModelId.Length > 0).ToList();
            var published = candidates.FirstOrDefault(p => p.ModelId == key)
                ?? candidates.FirstOrDefault(p => p.ModelId == family);
            if (published is not null)
            {
                published.Group = normalized.Group;
                if (CodexModelCost.NormalizeModelId(normalized.ModelId) != published.ModelId)
                {
                    published.ModelId = normalized.ModelId;
                    published.Model = normalized.Model;
                }
                normalized = published;
            }
        }
        // Upgrade only the untouched placeholder; retain user prices and order.
        if (normalized.Group == PricePresetGroups.Kimi &&
            normalized.Provider == "Kimi（月之暗面）" && normalized.Model == "K2.8 Preview" &&
            normalized.ModelId == "k2d8-preview" && normalized.CurrencySymbol == "¥" &&
            normalized.UnitLabel == "CNY / 1M tokens" && normalized.Divisor == 1_000_000m &&
            normalized.Schedule == PriceSchedule.Flat &&
            normalized.Source == CodexModelCost.PlaceholderPriceSource &&
            normalized.UncachedInput == 0 && normalized.CachedInput == 0 && normalized.Output == 0 &&
            (normalized.CacheWriteInput ?? 0) == 0)
            normalized = PricePreset.KimiPreviewReference();
        if (TryGetKnownCacheWritePrice(normalized, out var knownCacheWritePrice) &&
            normalized.CacheWriteInput is null)
        {
            normalized.CacheWriteInput = knownCacheWritePrice;
        }

        if (CodexModelCost.HasNoPublicPrice(normalized.ModelId) &&
            normalized.Source == CodexModelCost.PlaceholderPriceSource &&
            normalized.UncachedInput == 0 && normalized.CachedInput == 0 && normalized.Output == 0 &&
            (normalized.CacheWriteInput ?? 0) == 0)
            normalized.Source = CodexModelCost.NoPublicPriceSource;

        if (IsOfficialDeepSeekModel(normalized, "V4 Flash") &&
            normalized.Source == "DeepSeek 官网峰谷定价（空闲价；北京时间高峰 ×2）" &&
            normalized.UncachedInput == 1.50m && normalized.CachedInput == .05m && normalized.Output == 4.50m)
        {
            normalized.Model = "V4.1 Flash";
            normalized.UncachedInput = 1.00m;
            normalized.CachedInput = 0.02m;
            normalized.Output = 4.00m;
            normalized.Source = PricePreset.DeepSeekPriceSource;
            normalized.Schedule = PriceSchedule.DeepSeekBeijingPeakDouble;
        }
        else if (normalized.Source == "DeepSeek API 官方定价（2026-09-10；空闲价；北京时间工作日高峰 ×2）：https://api-docs.deepseek.com/zh-cn/quick_start/pricing" &&
            normalized.Schedule == PriceSchedule.DeepSeekBeijingPeakDouble && normalized.CacheWriteInput is null &&
            (IsOfficialDeepSeekModel(normalized, "V4.1 Flash") && normalized.UncachedInput == 1m && normalized.CachedInput == .02m && normalized.Output == 4m ||
             IsOfficialDeepSeekModel(normalized, "V4 Pro") && normalized.UncachedInput == 4.5m && normalized.CachedInput == .15m && normalized.Output == 13.5m))
        {
            normalized.Source = PricePreset.DeepSeekPriceSource;
        }

        return normalized;
    }

    private static void RefreshGemini4IntroPrice(PricePreset preset)
    {
        // Match the complete shipped tariff, including its source. Older builds
        // also copied it to discovered effort aliases with their original IDs.
        if (preset.Provider != "Google" || preset.CurrencySymbol != "$" || preset.UnitLabel != "USD / 1M tokens" ||
            preset.Divisor != 1_000_000m || preset.Schedule != PriceSchedule.Flat ||
            preset.UncachedInput != 2m || preset.CachedInput != 0.10m || preset.Output != 10m || preset.CacheWriteInput != 2m)
        {
            return;
        }

        var family = CodexModelCost.FamilyKey(preset.ModelId);
        var previousSource = family switch
        {
            "gemini-4-carbon" => CarbonIntroPriceSource,
            "gemini-4-argon" => ArgonIntroPriceSource,
            _ => null
        };
        if (preset.Source != previousSource) return;

        var current = PricePreset.Defaults().Single(item => item.ModelId == family);
        preset.UncachedInput = current.UncachedInput;
        preset.CachedInput = current.CachedInput;
        preset.CacheWriteInput = current.CacheWriteInput;
        preset.Output = current.Output;
        preset.Source = current.Source;
    }

    private static void RefreshOldOpenAiDefault(PricePreset preset)
    {
        if (preset.Provider != "OpenAI" || preset.CurrencySymbol != "$" || preset.Divisor != 1_000_000m ||
            preset.Source is not ("OpenAI API Pricing" or "OpenAI Help Center GPT-5.6 preview" or PricePreset.OpenAiPriceSource)) return;
        if (preset.Source == PricePreset.OpenAiPriceSource && (preset.Model != "GPT-5.6 Sol" ||
            preset.UnitLabel != "USD / 1M tokens" || preset.Schedule != PriceSchedule.Flat)) return;
        var expectedId = CodexModelCost.DefaultModelId(preset.Provider, preset.Model);
        if (!string.IsNullOrEmpty(preset.ModelId) && CodexModelCost.NormalizeModelId(preset.ModelId) != expectedId) return;
        (decimal Input, decimal Cached, decimal Output, decimal? Write) previous = preset.Model switch
        {
            "GPT-5.6 Sol" when preset.Source == PricePreset.OpenAiPriceSource => (4m, .4m, 20m, (decimal?)5m),
            "GPT-5.6 Sol" => (5m, .5m, 30m, (decimal?)6.25m),
            "GPT-5.6 Terra" => (2.5m, .25m, 15m, (decimal?)3.125m),
            "GPT-5.6 Luna" => (1m, .1m, 6m, (decimal?)1.25m),
            "GPT-5.4 Standard Short" => (5m, .5m, 30m, (decimal?)null),
            "GPT-5.4 mini Short" => (1.5m, .15m, 9m, (decimal?)null),
            _ => (0m, 0m, 0m, (decimal?)null)
        };
        if (previous.Input == 0 || preset.UncachedInput != previous.Input || preset.CachedInput != previous.Cached ||
            preset.Output != previous.Output || (preset.CacheWriteInput is not null && preset.CacheWriteInput != previous.Write)) return;
        var current = PricePreset.Defaults().First(p => p.Provider == preset.Provider && p.Model == preset.Model);
        preset.UncachedInput = current.UncachedInput;
        preset.CachedInput = current.CachedInput;
        preset.CacheWriteInput = current.CacheWriteInput;
        preset.Output = current.Output;
        preset.Source = current.Source;
    }

    private static bool TryGetKnownCacheWritePrice(PricePreset preset, out decimal price)
    {
        price = 0m;
        if (preset.Provider.Equals("OpenAI", StringComparison.OrdinalIgnoreCase))
        {
            price = preset.Model switch
            {
                "GPT-5.6 Sol" => 6.25m,
                "GPT-5.6 Terra" => 2.5m,
                "GPT-5.6 Luna" => .25m,
                _ => 0m
            };
            return price > 0m;
        }

        if (!preset.Provider.Equals("Claude", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Claude's standard 5-minute prompt-cache write rate is 1.25x input.
        price = preset.UncachedInput * 1.25m;
        return true;
    }

    private static bool IsRetiredPreset(PricePreset preset)
    {
        if (IsRetiredTieredPresetName(preset.Model))
        {
            return true;
        }

        if (!preset.Provider.Contains("DeepSeek", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var model = preset.Model.Trim();
        return model.EndsWith(" 高峰", StringComparison.OrdinalIgnoreCase) ||
               model.EndsWith(" 空闲", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(model, "V4 Pro API", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsOfficialDeepSeekModel(PricePreset preset, string model)
    {
        return preset.Provider.Contains("DeepSeek", StringComparison.OrdinalIgnoreCase) &&
               string.Equals(preset.Model, model, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(preset.CurrencySymbol, "¥", StringComparison.OrdinalIgnoreCase) &&
               preset.Divisor == 1_000_000m;
    }

    private static bool IsRetiredTieredPresetName(string? model)
    {
        return string.Equals(model?.Trim(), "GPT-5.6 API", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(model?.Trim(), "GPT-5.6 Sol Auto Context", StringComparison.OrdinalIgnoreCase);
    }

    private static string InferGroup(PricePreset preset)
    {
        if (ContainsIgnoreCase(preset.Provider, "Claude") ||
            ContainsIgnoreCase(preset.Model, "Claude") ||
            ContainsIgnoreCase(preset.Model, "Opus") ||
            ContainsIgnoreCase(preset.Model, "Sonnet") ||
            ContainsIgnoreCase(preset.Model, "Haiku"))
        {
            return PricePresetGroups.ClaudeCode;
        }

        if (ContainsIgnoreCase(preset.Provider, "智谱") ||
            ContainsIgnoreCase(preset.Provider, "Z.AI") ||
            ContainsIgnoreCase(preset.Model, "GLM"))
        {
            return PricePresetGroups.ZCode;
        }

        if (ContainsIgnoreCase(preset.Provider, "WorkBuddy") ||
            ContainsIgnoreCase(preset.Model, "WorkBuddy") ||
            ContainsIgnoreCase(preset.Model, "Buddy"))
        {
            return PricePresetGroups.WorkBuddy;
        }

        if (ContainsIgnoreCase(preset.Provider, "Google") ||
            ContainsIgnoreCase(preset.Model, "Gemini"))
        {
            return PricePresetGroups.Gemini;
        }

        return PricePresetGroups.Codex;
    }

    private static bool SameCatalogPreset(PricePreset first, PricePreset second)
    {
        return string.Equals(first.CurrencySymbol, second.CurrencySymbol, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(first.UnitLabel, second.UnitLabel, StringComparison.OrdinalIgnoreCase) &&
               first.Divisor == second.Divisor &&
               string.Equals(first.Provider, second.Provider, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(first.Model, second.Model, StringComparison.OrdinalIgnoreCase);
    }

    private static decimal PositiveOrDefault(decimal value, decimal fallback)
    {
        return value >= 0 ? value : fallback;
    }

    private static string GetPath()
    {
        return Path.Combine(MonitorCachePaths.LocalAppData, FolderName, FileName);
    }
}
