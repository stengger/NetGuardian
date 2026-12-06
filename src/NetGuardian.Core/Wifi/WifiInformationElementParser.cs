namespace NetGuardian.Core.Wifi;

internal static class WifiInformationElementParser
{
    internal const string Band24 = "2.4 GHz";
    internal const string Band5 = "5 GHz";
    internal const string Band6 = "6 GHz";
    internal const string UnknownBand = "未知";

    internal readonly record struct ChannelLayout(int Width, int Center, int Start, int End, int? SecondaryCenter = null);

    internal static (string Band, int Channel) GetChannel(int frequencyMhz) => frequencyMhz switch
    {
        2484 => (Band24, 14),
        >= 2412 and <= 2472 when (frequencyMhz - 2407) % 5 == 0 => (Band24, (frequencyMhz - 2407) / 5),
        >= 4910 and <= 4980 when frequencyMhz % 5 == 0 => (Band5, (frequencyMhz - 4000) / 5),
        >= 5005 and <= 5895 when frequencyMhz % 5 == 0 => (Band5, (frequencyMhz - 5000) / 5),
        5935 => (Band6, 2),
        >= 5955 and <= 7115 when frequencyMhz % 5 == 0 => (Band6, (frequencyMhz - 5950) / 5),
        _ => (UnknownBand, 0)
    };

    internal static ChannelLayout Parse(string band, int primary, ReadOnlySpan<byte> elements)
    {
        var basic = new ChannelLayout(20, primary, primary, primary);
        if (primary <= 0 || band == UnknownBand) return basic;

        ChannelLayout? ht = null, vht = null, he = null, eht = null;
        while (elements.Length >= 2)
        {
            var id = elements[0];
            var length = elements[1];
            elements = elements[2..];
            if (length > elements.Length) break;
            var data = elements[..length];
            elements = elements[length..];
            if (id == 61 && data.Length >= 22 && data[0] == primary && band is Band24 or Band5)
            {
                var secondaryOffset = data[1] & 3;
                if (secondaryOffset is 1 or 3)
                    ht = CreateLayout(band, primary, 40, primary + (secondaryOffset == 1 ? 2 : -2)) ?? ht;
            }
            else if (id == 192 && data.Length >= 5 && band == Band5)
            {
                vht = ParseVht(primary, data) ?? vht;
            }
            else if (id == 255 && !data.IsEmpty)
            {
                if (data[0] == 36 && band == Band6) he = ParseHe(primary, data) ?? he;
                if (data[0] == 106) eht = ParseEht(band, primary, data) ?? eht;
            }
        }

        return eht ?? he ?? vht ?? ht ?? basic;
    }

    private static ChannelLayout? ParseVht(int primary, ReadOnlySpan<byte> data)
    {
        int seg0 = data[1], seg1 = data[2];
        return data[0] switch
        {
            1 => ParseWideLayout(Band5, primary, seg0, seg1),
            2 => CreateLayout(Band5, primary, 160, seg0),
            3 when Math.Abs(seg0 - seg1) > 16 => CreateLayout(Band5, primary, 80, seg0, seg1),
            _ => null
        };
    }

    private static ChannelLayout? ParseHe(int primary, ReadOnlySpan<byte> data)
    {
        // 扩展 ID 之后是 HE 参数、BSS 颜色与基本 MCS/NSS，再按位跳过可选字段。
        if (data.Length < 7 || (data[3] & 0x02) == 0) return null;
        var offset = 7 + ((data[2] & 0x40) != 0 ? 3 : 0) + ((data[2] & 0x80) != 0 ? 1 : 0);
        if (data.Length < offset + 5 || data[offset] != primary) return null;
        var width = data[offset + 1] & 3;
        int seg0 = data[offset + 2], seg1 = data[offset + 3];
        return width switch
        {
            0 => CreateLayout(Band6, primary, 20, primary),
            1 => CreateLayout(Band6, primary, 40, seg0),
            2 => CreateLayout(Band6, primary, 80, seg0),
            _ => seg1 == 0 ? null : ParseWideLayout(Band6, primary, seg0, seg1)
        };
    }

    private static ChannelLayout? ParseEht(string band, int primary, ReadOnlySpan<byte> data)
    {
        if (data.Length < 9 || (data[1] & 1) == 0 || ((data[1] & 2) != 0 && data.Length < 11)) return null;
        var width = data[6] & 7;
        if (width > 4 || (width == 4 && band != Band6)) return null;
        var center = width >= 3 ? data[8] : data[7];
        return CreateLayout(band, primary, 20 << width, center);
    }

    private static ChannelLayout? ParseWideLayout(string band, int primary, int seg0, int seg1) =>
        (seg1 == 0 ? 0 : Math.Abs(seg1 - seg0)) switch
        {
            0 when seg1 == 0 => CreateLayout(band, primary, 80, seg0),
            8 => CreateLayout(band, primary, 160, seg1),
            > 16 => CreateLayout(band, primary, 80, seg0, seg1),
            _ => null
        };

    private static ChannelLayout? CreateLayout(string band, int primary, int width, int center, int? secondaryCenter = null)
    {
        var halfSpan = (width / 20 - 1) * 2;
        var start = center - halfSpan;
        var end = center + halfSpan;
        if (!IsValidRange(start, end) || primary < start || primary > end || (primary - start) % 4 != 0)
            return null;
        if (secondaryCenter is int other && !IsValidRange(other - halfSpan, other + halfSpan))
            return null;

        return new(width, center, start, end, secondaryCenter);

        bool IsValidRange(int first, int last) => band switch
        {
            Band24 => width == 20 ? first >= 1 && last <= 14 : width == 40 && first >= 1 && last <= 13,
            Band5 => first > 0 && last <= 196,
            Band6 => first == 2 && last == 2 || first >= 1 && last <= 233 && (first - 1) % 4 == 0,
            _ => false
        };
    }
}
