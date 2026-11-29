namespace LiveStreamGateway.Tests;

public class PlaybackSegmentValidationTests
{
    [Fact]
    public void AcceptsEncodedSlateAndRejectsMissingOrTruncatedMedia()
    {
        var ts = RetryMedia.GetSegment(12);
        Assert.True(Check(ts));
        Assert.False(Check(ts[..^1]));
        Assert.False(Check([]));
        Assert.False(PlaybackSegmentValidation.IsIndependent(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".ts")));
    }

    [Theory]
    // First slice is split across two TS packets. A later IDR cannot rescue a first delta frame.
    [InlineData(0x1B, "000001674280FF00000168CEFFF0", "6580FFFF", true)]
    [InlineData(0x1B, "000001674280FF00000168CEFFF0", "4180FF0000016580FFFF", false)]
    [InlineData(0x1B, "000001674280FF00000168CEFFF0", "6540FFFF", false)]
    [InlineData(0x1B, "000001674280FF", "6580FFFF", false)]
    [InlineData(0x24, "0000014001FC0000014201FF0000014401FC", "260180FF", true)]
    [InlineData(0x24, "0000014001FC0000014201FF0000014401FC", "2A0180FF", true)]
    [InlineData(0x24, "0000014001FC0000014201FF0000014401FC", "020180FF000001260180FF", false)]
    [InlineData(0x24, "0000014201FF0000014401FC", "260180FF", false)]
    [InlineData(0x02, "000001B32D01E0", "000008FF", true)]
    [InlineData(0x01, "000001B32D01E0", "000010FF", false)]
    [InlineData(0x10, "00000120008440", "B600FFFF", true)]
    [InlineData(0x10, "00000120008440", "B640FFFF", false)]
    public void ReadsTheFirstPictureAcrossTransportPackets(int type, string initialization, string picture, bool expected)
    {
        var prefix = Convert.FromHexString(initialization + "0000");
        var suffix = Convert.FromHexString("01" + picture);
        Assert.Equal(expected, Check(Fixture(type, prefix, suffix)));
    }

    [Theory]
    [InlineData(0x33, "", true, true)] // VVC
    [InlineData(0x33, "", false, false)]
    [InlineData(0x46, "050441563031", true, true)] // AOM registration descriptor AV01.
    [InlineData(0x06, "050441563031", true, true)]
    [InlineData(0x06, "", true, false)] // Unidentified private data.
    [InlineData(0x0F, "", true, false)] // Audio may carry its own random access indicator.
    public void OnlyIdentifiedVideoCanUseTheTransportRandomAccessIndicator(int type, string descriptors, bool randomAccess, bool expected)
    {
        Assert.Equal(expected, Check(Fixture(type, [1, 2, 3], [4], randomAccess, Convert.FromHexString(descriptors))));
    }

    [Fact]
    public void RejectsLostVideoPacketBeforeOpeningKeyframe()
    {
        byte[] ts = Fixture(0x1B, Convert.FromHexString("000001674280FF00000168CEFFF00000"), [1, 0x65, 0x80, 0xFE, 0xFF]);
        ts[^185]++; // Skip one payload continuity counter in the final video packet.
        Assert.False(Check(ts));
    }

    [Theory]
    [InlineData(0x06)] // Unknown private stream
    [InlineData(0x0F)] // Audio-only program
    public void UnsupportedFormatCanResumeOnlyWithIntactTablesAndActualMedia(int type)
    {
        byte[] ts = Fixture(type, [1, 2, 3], [4]);
        Assert.False(Check(ts));
        Assert.True(Check(ts, PlaybackSegmentValidation.CanResume));
        Assert.False(Check(ts[..(188 * 2)], PlaybackSegmentValidation.CanResume)); // Empty program.
        ts[188 * 2 - 1] ^= 1; // Corrupt the PMT's CRC.
        Assert.False(Check(ts, PlaybackSegmentValidation.CanResume));
    }

    [Fact]
    public void CanResumeStillRequiresAKnownCodecsOpeningKeyframe()
    {
        byte[] ts = Fixture(0x1B, Convert.FromHexString("000001674280FF00000168CEFFF00000"), [1, 0x41, 0x80, 0xFF, 0xFF]);
        Assert.False(Check(ts, PlaybackSegmentValidation.CanResume));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SlateHasSameCodecAsItsSelectedVariantAndStartsWithAnIndependentPicture(bool hevc)
    {
        var ts = RetryMedia.GetSegment(91, hevc);
        Assert.True(Check(ts, path => PlaybackSegmentValidation.GetVideoCodec(path) ==
            (hevc ? PlaybackVideoCodec.Hevc : PlaybackVideoCodec.Avc)));
        Assert.True(Check(ts));
    }

    [Fact]
    public void DistinguishesUnsupportedCodecFromUnidentifiableSegment()
    {
        byte[] unknownVideo = Fixture(0x06, [1, 2, 3], [4]);
        Assert.True(Check(unknownVideo, path => PlaybackSegmentValidation.GetVideoCodec(path) == PlaybackVideoCodec.Unsupported));
        Assert.True(Check(unknownVideo[..188], path => PlaybackSegmentValidation.GetVideoCodec(path) == PlaybackVideoCodec.Unknown));
    }

    private static byte[] Fixture(int type, byte[] prefix, byte[] suffix, bool randomAccess = true, byte[]? descriptors = null)
    {
        descriptors ??= [];
        var pat = Section([0, 0xB0, 13, 0, 1, 0xC1, 0, 0, 0, 1, 0xE1, 0]);
        var pmt = Section([2, 0xB0, (byte)(18 + descriptors.Length), 0, 1, 0xC1, 0, 0,
            0xE1, 1, 0xF0, 0, (byte)type, 0xE1, 1, 0xF0, (byte)descriptors.Length, .. descriptors]);
        byte[] pes = [0, 0, 1, 0xE0, 0, 0, 0x80, 0, 0, .. prefix];
        return [.. Packet(0, true, 0, [0, ..pat]), .. Packet(256, true, 0, [0, ..pmt]),
            .. Packet(257, true, 0, pes, randomAccess), .. Packet(257, false, 1, suffix)];
    }

    private static byte[] Section(byte[] data)
    {
        uint crc = uint.MaxValue;
        foreach (byte b in data)
        {
            crc ^= (uint)b << 24;
            for (int i = 0; i < 8; i++)
                crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7u : crc << 1;
        }
        return [..data, (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc];
    }

    private static byte[] Packet(int pid, bool start, int counter, byte[] payload, bool randomAccess = false)
    {
        byte[] bytes = new byte[188];
        Array.Fill(bytes, (byte)0xFF);
        bytes[0] = 0x47;
        bytes[1] = (byte)((pid >> 8) | (start ? 0x40 : 0));
        bytes[2] = (byte)pid;
        bytes[3] = (byte)(0x30 | counter);
        bytes[4] = (byte)(183 - payload.Length);
        bytes[5] = (byte)(randomAccess ? 0x40 : 0);
        payload.CopyTo(bytes, 188 - payload.Length);
        return bytes;
    }

    private static bool Check(byte[] ts, Func<string, bool>? inspect = null)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".ts");
        try
        {
            File.WriteAllBytes(path, ts);
            return (inspect ?? PlaybackSegmentValidation.IsIndependent)(path);
        }
        finally { File.Delete(path); }
    }
}
