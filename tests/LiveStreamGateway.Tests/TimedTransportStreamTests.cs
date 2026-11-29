namespace LiveStreamGateway.Tests;

public class TimedTransportStreamTests
{
    private const long Mask = (1L << 33) - 1;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BothEncodedSlatesRetainEveryByteAfterRoundTrip(bool hevc)
    {
        // The first slice of each five-slice loop begins on both an AAC and a video boundary.
        const long slot = 27960;
        var bytes = RetryMedia.GetSegment(slot, hevc);
        byte[] expected = [.. bytes];
        long original = RetryMedia.GetStartTicks90k(slot);
        TimedTransportStream.Shift(bytes, -original - 37);
        AssertClocks(bytes, Mask - 36, Mask - 36);
        TimedTransportStream.Shift(bytes, original + 37);
        Assert.Equal(expected, bytes);
    }

    [Theory]
    [InlineData(-32000L, 2)]
    [InlineData(32000L, 11)]
    [InlineData(8589934593L, 17)]
    public async Task FragmentedPtsDtsAndPcrCrossTheOutputBlockBoundary(long delta, int split)
    {
        byte[] original = BuildFragmented(0, split);
        byte[] expected = BuildFragmented(delta, split);
        AssertClocks(original, 500, 4000);
        Assert.Equal(expected, TimedTransportStream.Shift([.. original], delta));
        AssertClocks(expected, (500 + delta) & Mask, (4000 + delta) & Mask);

        using var input = new ShortReads(original);
        using var output = new MemoryStream();
        await TimedTransportStream.CopyShiftedAsync(input, output, delta, TestContext.Current.CancellationToken);
        Assert.Equal(expected, output.ToArray());
    }

    private static void AssertClocks(byte[] data, long expectedVideoDts, long expectedAudioPts)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, data);
            Assert.True(TimedTransportStream.TryReadVideoClock(path, out long video));
            Assert.Equal(expectedVideoDts, video);
            Assert.True(TimedTransportStream.TryReadClocks(path, out video, out long? audio));
            Assert.Equal(expectedVideoDts, video);
            Assert.Equal(expectedAudioPts, audio);
        }
        finally { File.Delete(path); }
    }

    private static byte[] BuildFragmented(long delta, int split)
    {
        // Use the real FFmpeg program tables, then interleave a B-frame PES and an AAC PES.
        var template = RetryMedia.GetSegment(0);
        var bytes = new List<byte>();
        foreach (int i in Enumerable.Range(0, template.Length / 188).Select(n => n * 188))
        {
            int pid = ((template[i + 1] & 31) << 8) | template[i + 2];
            if (pid == 0 || pid == 0x1000) bytes.AddRange(template.AsSpan(i, 188));
            if (pid == 0x1000) break;
        }
        byte[] empty = [0x47, 0x1F, 0xFF, 0x10, .. new byte[184]];
        while (bytes.Count < 188 * 255) bytes.AddRange(empty);
        byte[] pes = [0, 0, 1, 0xE0, 0, 0, 0x80, 0xC0, 10, .. Pts(3, 8000 + delta), .. Pts(1, 500 + delta), 0xCC];
        bytes.AddRange(Packet(256, 0, true, pes[..split], delta));
        byte[] audio = [0, 0, 1, 0xC0, 0, 0, 0x80, 0x80, 5, .. Pts(2, 4000 + delta), 0xAB];
        bytes.AddRange(Packet(257, 0, true, audio));
        bytes.AddRange(Packet(256, 1, false, pes[split..]));
        return bytes.ToArray();
    }

    private static byte[] Packet(int pid, int counter, bool start, byte[] payload, long? clock = null)
    {
        byte[] packet = Enumerable.Repeat((byte)0xFF,188).ToArray();
        packet[0] = 0x47;
        packet[1] = (byte)((pid >> 8) | (start ? 0x40 : 0));
        packet[2] = (byte)pid;
        packet[3] = (byte)(0x30 | counter);
        packet[4] = (byte)(183 - payload.Length);
        packet[5] = (byte)(clock.HasValue ? 0x18 : 0);
        if (clock is long shift)
        {
            Pcr(shift, 287).CopyTo(packet, 6);
            Pcr(shift + 92194, 111).CopyTo(packet, 12);
        }
        payload.CopyTo(packet, 188 - payload.Length);
        return packet;
    }

    private static byte[] Pts(int prefix, long t) =>
        [(byte)((prefix << 4) | (int)((t >> 29) & 14) | 1), (byte)(t >> 22), (byte)((t >> 14) | 1),
         (byte)(t >> 7), (byte)((t << 1) | 1)];

    private static byte[] Pcr(long t, int extension) =>
        [(byte)(t >> 25), (byte)(t >> 17), (byte)(t >> 9), (byte)(t >> 1),
         (byte)(((int)(t & 1) << 7) | 0x7E | (extension >> 8)), (byte)extension];

    private sealed class ShortReads(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 137)], token);
    }
}
