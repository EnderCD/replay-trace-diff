using System.Text.Json;

namespace ReplayTraceDiff;

internal static class Program
{
    private static readonly JsonSerializerOptions ReportJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static int Main(string[] args)
    {
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine("Usage: replay-trace-diff <baseline.ndjson> <candidate.ndjson>");
            return 0;
        }
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Usage: replay-trace-diff <baseline.ndjson> <candidate.ndjson>");
            return 2;
        }
        try
        {
            using var baseline = new TraceReader(args[0], "baseline");
            using var candidate = new TraceReader(args[1], "candidate");
            return Compare(baseline, candidate);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine(e.Message);
            return 2;
        }
    }

    private static int Compare(TraceReader baseline, TraceReader candidate)
    {
        long compared = 0, missingBaseline = 0, missingCandidate = 0;
        long inputDrift = 0, stateDrift = 0, reconvergences = 0;
        long? divergenceStart = null;
        Frame? left = baseline.Next(), right = candidate.Next();
        while (left is not null || right is not null)
        {
            if (left is null || (right is not null && right.Tick < left.Tick))
            {
                Write(new { kind = "missing_baseline", tick = right!.Tick });
                missingBaseline++;
                right = candidate.Next();
            }
            else if (right is null || left.Tick < right.Tick)
            {
                Write(new { kind = "missing_candidate", tick = left.Tick });
                missingCandidate++;
                left = baseline.Next();
            }
            else
            {
                compared++;
                if (!InputsEqual(left.Inputs, right.Inputs))
                {
                    Write(new { kind = "input_drift", tick = left.Tick });
                    inputDrift++;
                }
                var changes = StateChanges(left.State, right.State);
                if (changes.Count != 0)
                {
                    Write(new { kind = "state_drift", tick = left.Tick, subsystems = changes });
                    stateDrift++;
                    divergenceStart ??= left.Tick;
                }
                else if (divergenceStart is long start)
                {
                    Write(new { kind = "state_reconverged", tick = left.Tick, firstDivergentTick = start });
                    divergenceStart = null;
                    reconvergences++;
                }
                left = baseline.Next();
                right = candidate.Next();
            }
        }

        bool identical = missingBaseline == 0 && missingCandidate == 0 && inputDrift == 0 && stateDrift == 0;
        Write(new { kind = "summary", identical, compared, missingBaseline, missingCandidate, inputDrift, stateDrift,
            reconvergences, unresolvedStateDriftFrom = divergenceStart });
        return identical ? 0 : 1;
    }

    private static void Write<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, ReportJson));

    private sealed record StateChange(string subsystem, string kind);

    private static List<StateChange> StateChanges(Dictionary<string, string> a, Dictionary<string, string> b)
    {
        var result = new List<StateChange>();
        foreach (string key in a.Keys.Union(b.Keys, StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal))
        {
            bool inA = a.TryGetValue(key, out string? left);
            bool inB = b.TryGetValue(key, out string? right);
            if (!inA) result.Add(new(key, "missing_baseline"));
            else if (!inB) result.Add(new(key, "missing_candidate"));
            else if (!StringComparer.Ordinal.Equals(left, right)) result.Add(new(key, "changed"));
        }
        return result;
    }

    private static bool InputsEqual(JsonElement a, JsonElement b)
    {
        if (a.ValueKind != b.ValueKind) return false;
        switch (a.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var ap = a.EnumerateObject().ToArray();
                var bp = b.EnumerateObject().ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal);
                return ap.Length == bp.Count && ap.All(p => bp.TryGetValue(p.Name, out var v) && InputsEqual(p.Value, v));
            }
            case JsonValueKind.Array:
            {
                var aa = a.EnumerateArray().ToArray();
                var ba = b.EnumerateArray().ToArray();
                return aa.Length == ba.Length && aa.Zip(ba, InputsEqual).All(equal => equal);
            }
            case JsonValueKind.String:
                return StringComparer.Ordinal.Equals(a.GetString(), b.GetString());
            case JsonValueKind.Number:
                return StringComparer.Ordinal.Equals(a.GetRawText(), b.GetRawText());
            default:
                return true;
        }
    }

    private sealed record Frame(long Tick, JsonElement Inputs, Dictionary<string, string> State);

    private sealed class TraceReader : IDisposable
    {
        private readonly StreamReader reader;
        private readonly string side;
        private long lineNumber;
        private long previousTick = -1;

        public TraceReader(string path, string side)
        {
            this.side = side;
            reader = new StreamReader(path, new System.Text.UTF8Encoding(false, true),
                detectEncodingFromByteOrderMarks: false);
        }

        public Frame? Next()
        {
            while (true)
            {
                string? line;
                try { line = reader.ReadLine(); }
                catch (System.Text.DecoderFallbackException e) { throw new IOException($"{side}: invalid UTF-8", e); }
                if (line is null) return null;
                lineNumber++;
                if (lineNumber == 1 && line.StartsWith('\uFEFF')) line = line[1..];
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    JsonElement root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) throw Bad("expected an object");
                    ValidateJsonContent(root);
                    if (!root.TryGetProperty("tick", out var t) || t.ValueKind != JsonValueKind.Number ||
                        !t.TryGetInt64(out long tick) || tick < 0)
                        throw Bad("tick must be a nonnegative 64-bit integer");
                    if (tick <= previousTick) throw Bad("ticks must be strictly increasing");
                    if (!root.TryGetProperty("inputs", out var inputs)) throw Bad("missing inputs property");
                    if (!root.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.Object)
                        throw Bad("state must be an object of string fingerprints");
                    var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (JsonProperty property in state.EnumerateObject())
                    {
                        if (property.Value.ValueKind != JsonValueKind.String)
                            throw Bad("state fingerprints must be strings");
                        hashes.Add(property.Name, property.Value.GetString()!);
                    }
                    previousTick = tick;
                    return new(tick, inputs.Clone(), hashes);
                }
                catch (JsonException e) { throw Bad("invalid JSON", e); }
                catch (InvalidOperationException e) { throw Bad("invalid JSON string encoding", e); }
            }
        }

        private void ValidateJsonContent(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var p in value.EnumerateObject())
                {
                    if (!keys.Add(p.Name)) throw Bad("duplicate object property");
                    ValidateJsonContent(p.Value);
                }
            }
            else if (value.ValueKind == JsonValueKind.Array)
                foreach (JsonElement v in value.EnumerateArray()) ValidateJsonContent(v);
            else if (value.ValueKind == JsonValueKind.String)
                _ = value.GetString(); // Validate escaped Unicode before a frame is emitted.
        }

        private IOException Bad(string message, Exception? inner = null) => new($"{side} line {Math.Max(1, lineNumber)}: {message}", inner);
        public void Dispose() => reader.Dispose();
    }
}
