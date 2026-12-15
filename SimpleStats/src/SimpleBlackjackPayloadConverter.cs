using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using ECommons.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace sbjStats;

/// <summary>
/// Converts whatever SimpleBlackjack sends over IPC into our StatsRecording.
/// Dalamud hands us the sender's payload as JSON when we subscribe with <c>object</c>.
/// Hand members are matched by name when the expected names are present, and by
/// position and type otherwise, because newer SimpleBlackjack builds ship with
/// obfuscated hand member names that change between releases.
/// </summary>
public static class SimpleBlackjackPayloadConverter
{
    private static readonly string[] ExpectedHandNames =
        [nameof(HandStat.PlayerName), nameof(HandStat.Cards), nameof(HandStat.SplitNum), nameof(HandStat.Bet),
         nameof(HandStat.Payout), nameof(HandStat.IsDoubleDown), nameof(HandStat.Result), nameof(HandStat.Dealer)];

    public static List<StatsRecording> ToRecordings(object? payload, string source)
    {
        switch (payload)
        {
            case null:
                return [];
            case StatsRecording single:
                return [single];
            case IEnumerable<StatsRecording> typed:
                return typed.ToList();
        }

        var token = payload as JToken ?? JToken.FromObject(payload);
        var records = token switch
        {
            JArray array => array.OfType<JObject>().ToList(),
            JObject obj => [obj],
            _ => [],
        };

#if DEBUG
        // Before conversion: ToRecording strips Hands off the record.
        DebugLogRaw(source, records);
#endif

        var fallbackHands = 0;
        var result = new List<StatsRecording>(records.Count);
        foreach (var record in records)
            result.Add(ToRecording(record, ref fallbackHands));

        if (fallbackHands > 0)
            PluginLog.Warning($"SimpleBlackjack {source}: hand member names did not match HandStat, mapped {fallbackHands} hand(s) by position.");

#if DEBUG
        DebugLogConverted(source, result, fallbackHands);
#endif

        return result;
    }

    public static StatsRecording ToRecording(object? payload, string source)
    {
        return ToRecordings(payload, source).FirstOrDefault() ?? new StatsRecording();
    }

    private static StatsRecording ToRecording(JObject record, ref int fallbackHands)
    {
        var handsToken = record[nameof(StatsRecording.Hands)];
        record.Remove(nameof(StatsRecording.Hands));
        var recording = record.ToObject<StatsRecording>() ?? new StatsRecording();
        recording.Hands = [];

        if (handsToken is not JArray hands)
            return recording;

        foreach (var hand in hands.OfType<JObject>())
        {
            if (ExpectedHandNames.Any(name => hand[name] is not null))
            {
                recording.Hands.Add(hand.ToObject<HandStat>() ?? new HandStat());
                continue;
            }

            fallbackHands++;
            recording.Hands.Add(HandFromPosition(hand));
        }

        return recording;
    }

    /// <summary>
    /// Maps an obfuscated hand by position, anchored on its two booleans so fields SimpleBlackjack
    /// inserts between releases do not shift the rest:
    /// PlayerName (string), Cards (array), SplitNum, Bet, Payout (ints), IsDoubleDown (1st bool),
    /// Result (last int before the 2nd bool), Dealer (2nd bool), then any newer fields.
    /// Older builds: ..., IsDoubleDown@5, Result@6, Dealer@7.
    /// 1.3.4.31: ..., IsDoubleDown@5, unknown int@6, Result@7, Dealer@8, unknown int@9.
    /// </summary>
    private static HandStat HandFromPosition(JObject hand)
    {
        var values = hand.Properties().Select(p => p.Value).ToList();
        var stat = new HandStat();

        stat.PlayerName = At(values, 0)?.Type == JTokenType.String ? At(values, 0)!.Value<string>() ?? string.Empty : string.Empty;
        stat.Cards = At(values, 1) is JArray cards
            ? cards.Where(c => c.Type == JTokenType.Integer).Select(c => (Card)c.Value<int>()).ToList()
            : [];
        stat.SplitNum = Int(values, 2);
        stat.Bet = Int(values, 3);
        stat.Payout = Int(values, 4);

        var bools = values
            .Select((v, i) => (v, i))
            .Where(x => x.v.Type == JTokenType.Boolean)
            .Select(x => x.i)
            .ToList();

        if (bools.Count < 2)
        {
            // Not a layout we recognise: fall back to the original fixed positions.
            stat.IsDoubleDown = Bool(values, 5);
            stat.Result = (Result)Int(values, 6);
            stat.Dealer = Bool(values, 7);
            return stat;
        }

        var doubleDownIndex = bools[0];
        var dealerIndex = bools[1];
        stat.IsDoubleDown = Bool(values, doubleDownIndex);
        stat.Dealer = Bool(values, dealerIndex);

        var resultIndex = Enumerable.Range(doubleDownIndex + 1, dealerIndex - doubleDownIndex - 1)
            .LastOrDefault(i => values[i].Type == JTokenType.Integer, -1);
        stat.Result = resultIndex >= 0 ? (Result)Int(values, resultIndex) : default;
        return stat;
    }

#if DEBUG
    private const string DebugTag = "[SBJ-DEBUG]";

    /// <summary>Logs what SimpleBlackjack actually sent, untouched, so its layout can be compared with HandStat.</summary>
    private static void DebugLogRaw(string source, List<JObject> records)
    {
        PluginLog.Information($"{DebugTag} {source}: received {records.Count} record(s).");
        if (records.FirstOrDefault() is not { } first)
            return;

        var recordLayout = string.Join(", ", first.Properties().Select((p, i) => $"{i}:{p.Name}={p.Value.Type}"));
        PluginLog.Information($"{DebugTag} {source} record[0] member layout: {recordLayout}");

        if (first[nameof(StatsRecording.Hands)] is JArray { Count: > 0 } hands && hands[0] is JObject hand)
        {
            var handLayout = string.Join(", ", hand.Properties().Select((p, i) => $"{i}:{p.Name}={p.Value.Type}"));
            var matched = ExpectedHandNames.Where(name => hand[name] is not null).ToList();
            PluginLog.Information($"{DebugTag} {source} hand[0] member layout: {handLayout}");
            PluginLog.Information($"{DebugTag} {source} hand[0] expected names present: " +
                                  $"{(matched.Count == 0 ? "none (positional mapping)" : string.Join(", ", matched))}");
        }

        PluginLog.Information($"{DebugTag} {source} raw record[0]: {first.ToString(Formatting.None)}");
    }

    /// <summary>Logs the converted result, which is what gets uploaded, for comparison with the raw record.</summary>
    private static void DebugLogConverted(string source, List<StatsRecording> result, int fallbackHands)
    {
        var totalHands = result.Sum(r => r.Hands.Count);
        var withoutDealer = result.Count(r => r.Hands.Count > 0 && !r.Hands.Any(h => h.Dealer));
        PluginLog.Information($"{DebugTag} {source}: {totalHands} hand(s), {fallbackHands} mapped by position, " +
                              $"{totalHands - fallbackHands} by name; {withoutDealer}/{result.Count} record(s) have no Dealer=true hand.");

        if (result.FirstOrDefault() is { } first)
            PluginLog.Information($"{DebugTag} {source} converted record[0]: {JsonConvert.SerializeObject(first)}");
    }
#endif

    private static JToken? At(List<JToken> values, int index) => index < values.Count ? values[index] : null;

    private static int Int(List<JToken> values, int index) =>
        At(values, index) is { Type: JTokenType.Integer } t ? t.Value<int>() : 0;

    private static bool Bool(List<JToken> values, int index) =>
        At(values, index) is { Type: JTokenType.Boolean } t && t.Value<bool>();
}
