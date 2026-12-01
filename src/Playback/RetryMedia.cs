namespace LiveStreamGateway;

/// <summary>Serves independently decodable parts of a pre-encoded animation with a continuous transport clock.</summary>
internal static class RetryMedia
{
    // 1024 video frames at 60 fps and 735 AAC frames at 44100 Hz both last 1536000 clock ticks.
    private const int TicksPerFrame = 1500;
    private const int CycleTicks = 1024 * TicksPerFrame;
    private const int PhaseCount = 5;
    private static readonly int[] FrameBoundaries = [0, 205, 410, 614, 819, 1024];
    internal const double NominalDurationSeconds = CycleTicks / (90000d * PhaseCount);

    private const int PacketLength = 188;
    private const long ClockMask = (1L << 33) - 1;
    private sealed record Cycle(byte[][] Parts, byte[] CounterSteps);
    private static readonly Cycle Avc = ReadCycle("retry");
    private static readonly Cycle Hevc = ReadCycle("retry-hevc");
    private static readonly Cycle WaitingAvc = ReadCycle("waiting");
    private static readonly Cycle WaitingHevc = ReadCycle("waiting-hevc");
    private static readonly Lazy<Cycle> ReorderedAvc = new(() => ReadCycle("retry-reorder"));
    private static readonly Lazy<Cycle> ReorderedWaitingAvc = new(() => ReadCycle("waiting-reorder"));

    internal static int GetDurationTicks90k(long slot)
    {
        int phase = Phase(slot);
        return (FrameBoundaries[phase + 1] - FrameBoundaries[phase]) * TicksPerFrame;
    }

    internal static long GetStartTicks90k(long slot) =>
        (FrameBoundaries[Phase(slot)] * TicksPerFrame + CycleShift(slot)) & ClockMask;

    private static long CycleShift(long slot) => (((slot / PhaseCount) & ClockMask) * CycleTicks) & ClockMask;

    private static int Phase(long slot)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        return (int)(slot % PhaseCount);
    }

    internal static byte[] GetSegment(long slot) => GetSegment(slot, hevc: false);

    internal static byte[] GetSegment(long slot, bool hevc) => GetSegment(slot, hevc, waiting: false);

    internal static byte[] GetSegment(long slot, bool hevc, bool waiting) => GetSegment(slot, hevc, waiting, reorder: false);

    internal static byte[] GetSegment(long slot, bool hevc, bool waiting, bool reorder)
    {
        int phase = Phase(slot);
        var cycle = (hevc, waiting, reorder) switch
        {
            (true, true, _) => WaitingHevc,
            (true, false, _) => Hevc,
            (false, true, true) => ReorderedWaitingAvc.Value,
            (false, false, true) => ReorderedAvc.Value,
            (false, true, false) => WaitingAvc,
            _ => Avc
        };
        byte[] result = (byte[])cycle.Parts[phase].Clone();
        int completedCycles = (int)((slot / PhaseCount) & 15);
        for (int i = 0; i < result.Length; i += PacketLength)
        {
            int pid = ((result[i + 1] & 31) << 8) | result[i + 2];
            int counter = (result[i + 3] + completedCycles * cycle.CounterSteps[pid]) & 15;
            result[i + 3] = (byte)((result[i + 3] & 0xF0) | counter);
        }
        return TimedTransportStream.Shift(result, CycleShift(slot));
    }

    private static Cycle ReadCycle(string name)
    {
        var parts = new byte[PhaseCount][];
        var counters = new byte[8192];
        for (int phase = 0; phase < PhaseCount; phase++)
        {
            string suffix = phase == 0 ? "" : FormattableString.Invariant($"-{phase}");
            using var stream = typeof(RetryMedia).Assembly.GetManifestResourceStream($"LiveStreamGateway.{name}{suffix}.ts")
                ?? throw new InvalidDataException("缺少内嵌重试动画。");
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            // Independent muxer files restart their counters. Continue each PID from the
            // previous part and remember the counter advance across the entire cycle.
            for (int i = 0; i < bytes.Length; i += PacketLength)
            {
                int pid = ((bytes[i + 1] & 31) << 8) | bytes[i + 2];
                bool payload = (bytes[i + 3] & 16) != 0;
                int counter = payload ? counters[pid] : (counters[pid] - 1) & 15;
                bytes[i + 3] = (byte)((bytes[i + 3] & 0xF0) | counter);
                if (payload) counters[pid] = (byte)((counter + 1) & 15);
            }
            parts[phase] = bytes;
        }
        return new Cycle(parts, counters);
    }
}
