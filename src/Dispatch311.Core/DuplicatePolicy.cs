using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dispatch311.Core;

/// <summary>
/// Which request types are auto-merged and with what rule. Produced by the replay (tuned on one month of real data)
/// and loaded by the API, so the service runs exactly the rules that were measured.
/// </summary>
public sealed class DuplicatePolicy
{
    public Dictionary<string, PolicyEntry> Types { get; init; } = new();

    /// <summary>The rule for types the service merges on its own (precise enough on the training month).</summary>
    public DuplicateRule? RuleFor(string type) => Rule(type, DuplicateMode.Auto);

    /// <summary>The rule for types where a likely duplicate is only suggested to the dispatcher, who confirms or rejects it.</summary>
    public DuplicateRule? SuggestRuleFor(string type) => Rule(type, DuplicateMode.Suggest);

    public PolicyEntry? EntryFor(string type) => Types.TryGetValue(type, out var e) ? e : null;

    DuplicateRule? Rule(string type, DuplicateMode mode) =>
        Types.TryGetValue(type, out var e) && e.Mode == mode
            ? new DuplicateRule(e.RadiusMeters, TimeSpan.FromHours(e.WindowHours))
            : null;

    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);
    public static DuplicatePolicy FromJson(string json) => JsonSerializer.Deserialize<DuplicatePolicy>(json, Json) ?? new();
}

public enum DuplicateMode { Auto, Suggest }

public sealed record PolicyEntry(DuplicateMode Mode, double RadiusMeters, double WindowHours, double TrainPrecision,
                                 double TrainRecall, int TrainLinkable);
