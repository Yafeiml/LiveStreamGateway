using System.Buffers;

namespace LiveStreamGateway;

/// <summary>Moves the program, audio and video clocks by the same number of 90 kHz ticks.</summary>
internal static class TimedTransportStream
{
    private const int PacketSize = 188;
    private const int BlockSize = PacketSize * 256;
    private const long ClockMask = (1L << 33) - 1;

    internal static bool TryReadVideoClock(string path, out long ticks) =>
        TryReadClocks(path, false, out ticks, out _);

    internal static bool TryReadClocks(string path, out long ticks, out long? audioPts) =>
        TryReadClocks(path, true, out ticks, out audioPts);

    private static bool TryReadClocks(string path, bool wantAudio, out long ticks, out long? audioPts)
    {
        ticks = 0;
        audioPts = null;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length == 0 || file.Length % PacketSize != 0) return false;
            var video = PlaybackSegmentValidation.ReadProgramStream(file);
            if (!video.KnownVideo) return false;
            int limit = (int)Math.Min(PacketSize * 2048L, file.Length - file.Position);
            long start = file.Position;
            // Almost every FFmpeg segment needs only the first few packets. A large video PES
            // can precede the first AAC packet when both anchors were requested.
            for (int size = Math.Min(limit, PacketSize * 32); size > 0; size = Math.Min(limit, size * 2))
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(size);
                try
                {
                    file.Position = start;
                    file.ReadExactly(buffer.AsSpan(0, size));
                    FindClocks(buffer.AsSpan(0, size), video.Pid, wantAudio, out long? picture, out audioPts);
                    if (picture is long clock && (!wantAudio || audioPts.HasValue || size == limit))
                    {
                        ticks = clock;
                        return true;
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
                if (size == limit) break;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }

    private static void FindClocks(Span<byte> data, int videoPid, bool wantAudio, out long? videoClock, out long? audioPts)
    {
        videoClock = audioPts = null;
        Span<byte> split = stackalloc byte[19];
        Span<int> locations = stackalloc int[19];
        for (int i = 0; i < data.Length; i += PacketSize)
        {
            var packet = data.Slice(i, PacketSize);
            if (packet[0] != 0x47) return;
            int pid = Pid(packet);
            if ((packet[1] & 0x40) == 0 || (pid != videoPid && !wantAudio)) continue;
            int offset = PayloadOffset(packet);
            if (offset < 0) continue;
            Span<byte> header = LocatePesHeader(data, i, offset, split, locations, out _);
            if (header.IsEmpty) continue;
            if (pid == videoPid)
                videoClock ??= ReadPts(header[(header.Length == 19 ? 14 : 9)..]);
            else if (header[3] is >= 0xC0 and <= 0xDF)
                audioPts ??= ReadPts(header[9..]);
            if (videoClock.HasValue && (!wantAudio || audioPts.HasValue)) return;
        }
    }

    // The byte[] belongs to the caller. Source files are never opened for writing.
    internal static byte[] Shift(byte[] data, long deltaTicks)
    {
        if ((deltaTicks & ClockMask) != 0) ShiftPackets(data, data.Length, deltaTicks);
        return data;
    }

    internal static async Task CopyShiftedAsync(Stream input, Stream output, long deltaTicks, CancellationToken token)
    {
        if ((deltaTicks & ClockMask) == 0)
        {
            await input.CopyToAsync(output, token);
            return;
        }
        byte[] buffer = ArrayPool<byte>.Shared.Rent(2 * BlockSize);
        try
        {
            int count = 0;
            bool end = false;
            while (true)
            {
                while (!end && count < 2 * BlockSize)
                {
                    int read = await input.ReadAsync(buffer.AsMemory(count, 2 * BlockSize - count), token);
                    end = read == 0;
                    count += read;
                }
                if (count == 0) return;
                int emit = Math.Min(BlockSize, count);
                ShiftPackets(buffer.AsSpan(0, count), emit, deltaTicks);
                await output.WriteAsync(buffer.AsMemory(0, emit), token);
                count -= emit;
                if (count != 0) Buffer.BlockCopy(buffer, emit, buffer, 0, count);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    // The second half of a streaming window supplies lookahead for fragmented PES headers.
    // Changes there are retained when the next block moves to the head of the window.
    private static void ShiftPackets(Span<byte> data, int count, long delta)
    {
        if (count % PacketSize != 0) throw new InvalidDataException("TS 分片不完整。");
        Span<byte> split = stackalloc byte[19];
        Span<int> locations = stackalloc int[19];
        for (int i = 0; i < count; i += PacketSize)
        {
            var packet = data.Slice(i, PacketSize);
            if (packet[0] != 0x47) throw new InvalidDataException("TS 同步字节无效。");
            if ((packet[3] & 0x20) != 0 && packet[4] is >= 1 and <= 183)
            {
                int p = 6;
                if ((packet[5] & 0x10) != 0 && packet[4] >= 7)
                {
                    ShiftPcr(packet[p..], delta);
                    p += 6;
                }
                if ((packet[5] & 0x08) != 0 && p + 6 <= 5 + packet[4])
                    ShiftPcr(packet[p..], delta);
            }
            if ((packet[1] & 0x40) == 0) continue;
            int offset = PayloadOffset(packet);
            if (offset < 0) continue;
            var header = LocatePesHeader(data, i, offset, split, locations, out bool scattered);
            if (header.IsEmpty) continue;
            ShiftPts(header[9..], delta);
            if (header.Length == 19) ShiftPts(header[14..], delta);
            if (scattered)
                for (int n = 9; n < header.Length; n++) data[locations[n]] = header[n];
        }
    }

    private static int Pid(ReadOnlySpan<byte> p) => ((p[1] & 31) << 8) | p[2];

    private static int PayloadOffset(ReadOnlySpan<byte> p)
    {
        if ((p[1] & 0x80) != 0 || (p[3] & 0xD0) != 0x10) return -1;
        int offset = (p[3] & 0x20) != 0 ? 5 + p[4] : 4;
        return offset < PacketSize ? offset : -1;
    }

    private static Span<byte> LocatePesHeader(Span<byte> data, int i, int offset,
        Span<byte> split, Span<int> locations, out bool scattered)
    {
        scattered = false;
        var packet = data.Slice(i, PacketSize);
        var payload = packet[offset..];
        int needed = HeaderLength(payload);
        if (needed == 0) return [];
        if (payload.Length >= needed) return payload[..needed];
        int pid = Pid(packet), counter = packet[3] & 15, filled = 0, start = i;
        int end = start + Math.Min(BlockSize, data.Length - PacketSize - start);
        while (i <= end)
        {
            packet = data.Slice(i, PacketSize);
            if (Pid(packet) == pid && (packet[3] & 0x10) != 0)
            {
                if (i != start && ((packet[1] & 0x40) != 0 || (packet[3] & 15) != ((counter + 1) & 15))) break;
                offset = PayloadOffset(packet);
                if (offset < 0 || packet[0] != 0x47) break;
                counter = packet[3] & 15;
                int copy = Math.Min(PacketSize - offset, split.Length - filled);
                for (int j = 0; j < copy; j++) locations[filled + j] = i + offset + j;
                packet.Slice(offset, copy).CopyTo(split[filled..]);
                filled += copy;
                needed = HeaderLength(split[..filled]);
                if (needed == 0) return [];
                if (filled >= needed)
                {
                    scattered = true;
                    return split[..needed];
                }
            }
            i += PacketSize;
        }
        return [];
    }

    private static int HeaderLength(ReadOnlySpan<byte> h)
    {
        if (h[0] != 0 || (h.Length >= 2 && h[1] != 0) || (h.Length >= 3 && h[2] != 1)) return 0;
        if (h.Length < 9) return 9;
        if (h[3] < 0xBD || h[3] is 0xBE or 0xBF or 0xF0 or 0xF1 or 0xF2 or 0xF8 or 0xFF ||
            (h[6] & 0xC0) != 0x80) return 0;
        return (h[7] >> 6) switch { 2 when h[8] >= 5 => 14, 3 when h[8] >= 10 => 19, _ => 0 };
    }

    private static long ReadPts(ReadOnlySpan<byte> p) => ((long)(p[0] & 14) << 29) | ((long)p[1] << 22) |
        ((long)(p[2] & 0xFE) << 14) | ((long)p[3] << 7) | ((long)p[4] >> 1);

    private static void ShiftPts(Span<byte> p, long delta)
    {
        long clock = (ReadPts(p) + delta) & ClockMask;
        p[0] = (byte)((p[0] & 0xF1) | ((int)(clock >> 29) & 14));
        p[1] = (byte)(clock >> 22);
        p[2] = (byte)(((clock >> 14) & 0xFE) | 1);
        p[3] = (byte)(clock >> 7);
        p[4] = (byte)(((clock << 1) & 0xFE) | 1);
    }

    private static void ShiftPcr(Span<byte> p, long delta)
    {
        long clock = ((long)p[0] << 25) | ((long)p[1] << 17) | ((long)p[2] << 9) |
            ((long)p[3] << 1) | ((long)p[4] >> 7);
        clock = (clock + delta) & ClockMask;
        p[0] = (byte)(clock >> 25);
        p[1] = (byte)(clock >> 17);
        p[2] = (byte)(clock >> 9);
        p[3] = (byte)(clock >> 1);
        p[4] = (byte)((p[4] & 0x7F) | ((int)(clock & 1) << 7));
    }
}
