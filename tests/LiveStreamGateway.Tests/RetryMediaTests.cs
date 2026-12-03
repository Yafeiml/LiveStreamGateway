using LiveStreamGateway;

namespace LiveStreamGateway.Tests;

public class RetryMediaTests
{
    [Theory]
    [InlineData(0L, false, false)]
    [InlineData(0L, true, false)]
    [InlineData(27962L, false, false)] // The next segment passes the MPEG 33-bit clock wrap.
    [InlineData(27962L, true, false)]
    [InlineData(27962L, false, true)]
    [InlineData(27962L, true, true)]
    [InlineData(1795938556L, false, false)] // A normal epoch-sized HLS sequence number.
    [InlineData(1795938556L, true, false)]
    [InlineData(1795938556L, false, true)]
    [InlineData(1795938556L, true, true)]
    [InlineData(27962L, false, false, true)]
    [InlineData(27962L, false, true, true)]
    [InlineData(27962L, false, false, false, true)]
    [InlineData(27962L, true, false, false, true)]
    [InlineData(27962L, false, false, true, true)]
    public void ConsecutiveLoopsKeepTransportCountersAndMediaClocks(long slot, bool hevc, bool waiting,
        bool reorder = false, bool waking = false)
    {
        var lastCounter = new Dictionary<int, int>();
        long clockMask = (1L << 33) - 1;
        long? lastVideo = null, lastAudio = null;
        int videoCount = 0, audioCount = 0;
        for (long n = slot; n < slot + 5; n++)
        {
            var slate = waking ? PlaybackSlate.Waking : waiting ? PlaybackSlate.Waiting : PlaybackSlate.Retry;
            byte[] data = RetryMedia.GetSegment(n, hevc, slate, reorder);
            long? firstVideo = null, firstAudio = null;
            long? firstPcr = null;
            var presentationTimes = new List<long>();
            long expected = RetryMedia.GetStartTicks90k(n);
            Assert.Equal(0, data.Length % 188);
            for (int i = 0; i < data.Length; i += 188)
            {
                Assert.Equal(0x47, data[i]);
                int pid = ((data[i + 1] & 31) << 8) | data[i + 2];
                int counter = data[i + 3] & 15;
                bool hasPayload = (data[i + 3] & 16) != 0;
                if (lastCounter.TryGetValue(pid, out int previous))
                    Assert.Equal((previous + (hasPayload ? 1 : 0)) & 15, counter);
                lastCounter[pid] = counter;

                int payload = i + 4;
                if ((data[i + 3] & 32) != 0)
                {
                    if (data[i + 4] >= 7 && (data[i + 5] & 16) != 0)
                        firstPcr ??= (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(i + 6)) * 2 + (data[i + 10] >> 7);
                    payload += data[i + 4] + 1;
                }
                if (!hasPayload || (data[i + 1] & 64) == 0 || payload + 14 > i + 188) continue;
                if (data[payload] != 0 || data[payload + 1] != 0 || data[payload + 2] != 1 ||
                    (data[payload + 7] & 128) == 0) continue;
                long pts = ReadTimestamp(data.AsSpan(payload + 9, 5));
                if ((data[payload + 3] & 0xF0) == 0xE0)
                {
                    long dts = (data[payload + 7] & 64) != 0 ? ReadTimestamp(data.AsSpan(payload + 14, 5)) : pts;
                    firstVideo ??= dts;
                    if (lastVideo.HasValue) Assert.Equal(1500L, (dts - lastVideo.Value) & clockMask);
                    lastVideo = dts;
                    presentationTimes.Add((pts - expected) & clockMask);
                    videoCount++;
                }
                else if ((data[payload + 3] & 0xE0) == 0xC0)
                {
                    firstAudio ??= pts;
                    // 1024 AAC samples correspond to 2089.7959 transport ticks.
                    if (lastAudio.HasValue) Assert.InRange((pts - lastAudio.Value) & clockMask, 2089, 2090);
                    lastAudio = pts;
                    audioCount++;
                }
            }
            Assert.Equal(expected, firstPcr);
            Assert.Equal(expected, firstVideo);
            Assert.NotNull(firstAudio);
            // B-frames delay the first displayed frame by two ticks of the frame clock.
            long presentationOffset = reorder ? 3000L : 0L;
            Assert.InRange((firstAudio.Value - expected) & clockMask, 0, presentationOffset + 2089);
            int phaseFrames = RetryMedia.GetDurationTicks90k(n) / 1500;
            Assert.Equal(Enumerable.Range(0, phaseFrames).Select(f => presentationOffset + f * 1500L),
                presentationTimes.Order());
            Assert.Equal(reorder, !presentationTimes.SequenceEqual(presentationTimes.Order()));
            Assert.Equal(RetryMedia.GetDurationTicks90k(n), (RetryMedia.GetStartTicks90k(n + 1) - expected) & clockMask);
        }
        Assert.Equal(1024, videoCount);
        Assert.Equal(735, audioCount);
    }

    // Three fields (3 + 15 + 15 bits), each followed by a marker.
    private static long ReadTimestamp(ReadOnlySpan<byte> p) => ((long)((p[0] >> 1) & 7) << 30) +
        (((p[1] << 7) | (p[2] >> 1)) * (1L << 15)) + (p[3] << 7) + (p[4] >> 1);

    [Fact]
    public void ConcurrentViewersGetIndependentRepeatableSegments()
    {
        var one = RetryMedia.GetSegment(1);
        var another = RetryMedia.GetSegment(1);
        Assert.Equal(one, another);
        one[0] = 0;
        Assert.Equal(0x47, another[0]);
        Assert.Throws<ArgumentOutOfRangeException>(() => RetryMedia.GetSegment(-1));
    }
}
