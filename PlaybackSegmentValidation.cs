namespace LiveStreamGateway;

internal enum PlaybackVideoCodec { Unknown, Unsupported, Avc, Hevc }

/// <summary>Check the first coded picture of the locally muxed TS before joining a new decoder timeline.</summary>
internal static class PlaybackSegmentValidation
{
    private const int PacketSize = 188;
    private const int MaxPackets = 2048; // Bound I/O even for a stalled, sparse or unsupported input.

    private enum Opening { Rejected, Independent, Unsupported }

    internal static bool IsIndependent(string path) => Inspect(path, checkOpening: true).Opening == Opening.Independent;

    // Keep the normal player handoff for audio-only / private streams we cannot inspect.
    // The caller still requires two fresh, consecutive, completed source segments.
    internal static bool CanResume(string path) => Inspect(path, checkOpening: true).Opening != Opening.Rejected;

    // A completed source segment usually declares its codec within the first three TS packets.
    internal static PlaybackVideoCodec GetVideoCodec(string path) => Inspect(path, checkOpening: false).Codec;

    private static (Opening Opening, PlaybackVideoCodec Codec) Inspect(string path, bool checkOpening)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete | FileShare.Write);
            if (file.Length >= PacketSize && file.Length % PacketSize == 0)
            {
                var stream = ReadProgramStream(file);
                if (stream.Pid >= 0)
                {
                    var codec = stream.Type switch
                    {
                        0x1B => PlaybackVideoCodec.Avc,
                        0x24 => PlaybackVideoCodec.Hevc,
                        _ => PlaybackVideoCodec.Unsupported
                    };
                    return (checkOpening ? ReadOpening(file, stream) : Opening.Rejected, codec);
                }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return (Opening.Rejected, PlaybackVideoCodec.Unknown);
    }

    internal static (int Pid, byte Type, bool KnownVideo) ReadProgramStream(FileStream file)
    {
        var pat = new PsiSection();
        var pmt = new PsiSection();
        int pmtPid = -1;
        Span<byte> packet = stackalloc byte[PacketSize];
        long count = Math.Min(MaxPackets, file.Length / PacketSize);
        for (int i = 0; i < count; i++)
        {
            file.ReadExactly(packet);
            if (packet[0] != 0x47) break;
            int pid = ((packet[1] & 31) << 8) | packet[2];
            if (pid != 0 && pid != pmtPid) continue;
            if ((packet[1] & 0x80) != 0 || (packet[3] & 0xC0) != 0) break;
            if ((packet[3] & 0x10) == 0) continue;
            int offset = (packet[3] & 0x20) == 0 ? 4 : 5 + packet[4];
            if (offset >= PacketSize) break;
            bool start = (packet[1] & 0x40) != 0;
            if (pid == 0 && pmtPid < 0)
            {
                var section = pat.Consume(packet[offset..], start);
                if (section.Length >= 16 && section[0] == 0 && (section[5] & 1) != 0) pmtPid = FirstProgram(section);
            }
            else if (pid == pmtPid)
            {
                var section = pmt.Consume(packet[offset..], start);
                if (section.Length >= 16 && section[0] == 2 && (section[5] & 1) != 0) return SelectStream(section);
            }
        }
        return (-1, 0, false);
    }

    private static Opening ReadOpening(FileStream file, (int Pid, byte Type, bool KnownVideo) stream)
    {
        int previousCounter = -1;
        var headers = new VideoHeaders { StreamType = stream.Type };
        Span<byte> packet = stackalloc byte[PacketSize];
        Span<byte> pes = stackalloc byte[9];
        int prefix = -1, optionalHeader = 0;
        bool randomAccess = false;
        Span<byte> scan = stackalloc byte[PacketSize + 6];
        int carry = 0;
        long count = Math.Min(MaxPackets, file.Length / PacketSize);
        for (long i = file.Position / PacketSize; i < count; i++)
        {
            file.ReadExactly(packet);
            if (packet[0] != 0x47) return Opening.Rejected;
            int pid = ((packet[1] & 31) << 8) | packet[2];
            if (pid != stream.Pid) continue;
            if ((packet[1] & 0x80) != 0 || (packet[3] & 0xC0) != 0) return Opening.Rejected;
            if ((packet[3] & 0x10) == 0) continue;
            int offset = (packet[3] & 0x20) == 0 ? 4 : 5 + packet[4];
            if (offset >= PacketSize) return Opening.Rejected;
            var payload = packet[offset..];
            bool start = (packet[1] & 0x40) != 0;

            int counter = packet[3] & 15;
            if (previousCounter >= 0 && counter != ((previousCounter + 1) & 15)) return Opening.Rejected;
            previousCounter = counter;
            if (start)
            {
                if (headers.UseTransportIndicator && prefix >= 0) return Opening.Rejected;
                randomAccess = (packet[3] & 0x20) != 0 && packet[4] >= 1 && (packet[5] & 0x40) != 0;
                prefix = 0;
            }
            if (prefix < 0) return Opening.Rejected; // Stream starts in the middle of a PES.
            if (prefix < pes.Length)
            {
                int n = Math.Min(payload.Length, pes.Length - prefix);
                payload[..n].CopyTo(pes[prefix..]);
                payload = payload[n..];
                prefix += n;
                if (prefix < pes.Length) continue;
                if (pes[0] != 0 || pes[1] != 0 || pes[2] != 1 || (pes[6] & 0xC0) != 0x80)
                    return Opening.Rejected;
                optionalHeader = pes[8];
            }
            int skip = Math.Min(optionalHeader, payload.Length);
            optionalHeader -= skip;
            payload = payload[skip..];
            if (!payload.IsEmpty)
            {
                if (!stream.KnownVideo) return Opening.Unsupported;
                if (headers.UseTransportIndicator) return randomAccess ? Opening.Independent : Opening.Rejected;
            }
            payload.CopyTo(scan[carry..]);
            var bytes = scan[..(carry + payload.Length)];
            if (headers.Scan(bytes) is bool independent) return independent ? Opening.Independent : Opening.Rejected;
            // A start code and the following picture-type bits can straddle TS/PES packets.
            carry = Math.Min(6, bytes.Length);
            bytes[^carry..].CopyTo(scan);
        }
        return Opening.Rejected;
    }

    private static int FirstProgram(ReadOnlySpan<byte> section)
    {
        for (int i = 8; i + 4 <= section.Length - 4; i += 4)
            if (section[i] != 0 || section[i + 1] != 0)
                return ((section[i + 2] & 31) << 8) | section[i + 3];
        return -1;
    }

    private static (int Pid, byte Type, bool KnownVideo) SelectStream(ReadOnlySpan<byte> section)
    {
        int index = 12 + ((section[10] & 15) << 8) + section[11];
        (int Pid, byte Type, bool KnownVideo) other = (-1, 0, false);
        while (index + 5 <= section.Length - 4)
        {
            byte type = section[index];
            int descriptorLength = ((section[index + 3] & 15) << 8) + section[index + 4];
            if (index + 5 + descriptorLength > section.Length - 4) return (-1, 0, false);
            var descriptors = section.Slice(index + 5, descriptorLength);
            bool registeredAv1 = type is 0x06 or 0x46 && descriptors.StartsWith("\u0005\u0004AV01"u8);
            int pid = ((section[index + 1] & 31) << 8) | section[index + 2];
            if (type is 0x01 or 0x02 or 0x10 or 0x1B or 0x24 or 0x21 or 0x32 or 0x33
                or 0x42 or 0xD1 or 0xD2 or 0xD4 or 0xEA || registeredAv1)
                return (pid, type, true);
            // A complete PMT with no recognized video still needs a real PES on a declared PID.
            if (other.Pid < 0 || type is 0x03 or 0x04 or 0x0F or 0x11) other = (pid, type, false);
            index += 5 + descriptorLength;
        }
        return index == section.Length - 4 ? other : (-1, (byte)0, false);
    }

    private sealed class PsiSection
    {
        private readonly byte[] _bytes = new byte[1024];
        private int _count;

        internal ReadOnlySpan<byte> Consume(ReadOnlySpan<byte> payload, bool start)
        {
            if (start)
            {
                _count = 0;
                if (payload[0] + 1 >= payload.Length) return [];
                payload = payload[(payload[0] + 1)..];
            }
            else if (_count == 0) return [];
            int n = Math.Min(payload.Length, _bytes.Length - _count);
            payload[..n].CopyTo(_bytes.AsSpan(_count));
            _count += n;
            if (_count < 3) return [];
            int length = 3 + ((_bytes[1] & 15) << 8) + _bytes[2];
            if (length < 4 || length > _count) return [];
            var section = _bytes.AsSpan(0, length);
            uint crc = uint.MaxValue;
            foreach (byte b in section)
            {
                crc ^= (uint)b << 24;
                for (int i = 0; i < 8; i++)
                    crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7u : crc << 1;
            }
            return crc == 0 ? section : [];
        }
    }

    private sealed class VideoHeaders
    {
        internal byte StreamType;
        // For a known video format without a bitstream parser, trust only the muxer's
        // random_access_indicator on the first video PES, never a flag on audio/PSI.
        internal bool UseTransportIndicator => StreamType is not (0x01 or 0x02 or 0x10 or 0x1B or 0x24);
        private bool _vps, _sps, _pps;

        internal bool? Scan(ReadOnlySpan<byte> data)
        {
            for (int i = 0; i + 6 < data.Length; i++)
            {
                if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1) continue;
                byte code = data[i + 3];
                switch (StreamType)
                {
                    case 0x1B: // AVC Annex B. The first MB of the very first slice must be 0.
                        if ((code & 0x80) != 0) return false;
                        int nal = code & 31;
                        if (nal == 7) _sps = true;
                        if (nal == 8) _pps = true;
                        if (nal is >= 1 and <= 5)
                            return nal == 5 && _sps && _pps && (code & 0x60) != 0 && (data[i + 4] & 0x80) != 0;
                        if (nal is 19 or 20 or 21) return false;
                        break;
                    case 0x24: // HEVC. BLA, IDR and CRA are random access points.
                        if ((code & 0x80) != 0 || (data[i + 4] & 7) == 0) return false;
                        int unit = (code >> 1) & 63;
                        if (unit == 32) _vps = true;
                        if (unit == 33) _sps = true;
                        if (unit == 34) _pps = true;
                        if (unit <= 31)
                            return unit is >= 16 and <= 21 && _vps && _sps && _pps && (data[i + 5] & 0x80) != 0;
                        break;
                    case 0x01 or 0x02: // MPEG sequence header followed by an I-picture.
                        if (code == 0xB3) _sps = true;
                        if (code == 0) return _sps && ((data[i + 5] >> 3) & 7) == 1;
                        break;
                    case 0x10: // MPEG-4 Visual Object Layer followed by an intra VOP.
                        if (code is >= 0x20 and <= 0x2F) _sps = true;
                        if (code == 0xB6) return _sps && (data[i + 4] >> 6) == 0;
                        break;
                }
            }
            return null;
        }
    }
}
