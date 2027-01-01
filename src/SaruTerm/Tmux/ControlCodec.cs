using System.Buffers;
using System.Text;

namespace SaruTerm;

// Read control lines as Latin-1 to preserve bytes until tmux's octal escapes
// have been expanded. UTF-8 characters may straddle notifications on one pane.
internal sealed class ControlCodec
{
    private readonly Dictionary<string, Decoder> _decoders = new(StringComparer.Ordinal);
    public IEnumerable<string> Panes => _decoders.Keys;

    public bool TryOutput(string line, out string pane, out string text)
    {
        pane = text = "";
        var input = line.AsSpan();
        bool extended = input.StartsWith("%extended-output ", StringComparison.Ordinal);
        if (!extended && !input.StartsWith("%output ", StringComparison.Ordinal)) return false;
        input = input[(extended ? "%extended-output ".Length : "%output ".Length)..];
        int end = input.IndexOf(' ');
        if (end is < 2 or > 11 || input[0] != '%' || input[1..end].ContainsAnyExceptInRange('0', '9'))
            return false;

        var payload = input[(end + 1)..];
        if (extended)
        {
            // Ignore future metadata between the age and the standalone colon.
            int ageEnd = payload.IndexOf(' ');
            if (ageEnd <= 0 || payload[..ageEnd].ContainsAnyExceptInRange('0', '9')) return false;
            int separator = payload.IndexOf(" : ", StringComparison.Ordinal);
            if (separator < 0) return false;
            payload = payload[(separator + 3)..];
        }

        var bytes = ArrayPool<byte>.Shared.Rent(payload.Length);
        try
        {
            int count = 0;
            for (int i = 0; i < payload.Length; i++)
            {
                char c = payload[i];
                if (c is < ' ' or > '\xff') return false;
                if (c == '\\')
                {
                    if (payload.Length - i < 4 || payload[i + 1] is < '0' or > '3' ||
                        payload[i + 2] is < '0' or > '7' || payload[i + 3] is < '0' or > '7') return false;
                    c = (char)((payload[i + 1] - '0') * 64 + (payload[i + 2] - '0') * 8 + payload[i + 3] - '0');
                    i += 3;
                }
                bytes[count++] = (byte)c;
            }

            pane = input[..end].ToString();
            if (!_decoders.TryGetValue(pane, out var decoder))
                _decoders.Add(pane, decoder = Encoding.UTF8.GetDecoder());
            text = Decode(decoder, bytes.AsSpan(0, count), flush: false);
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }

    public string Finish(string pane) =>
        _decoders.Remove(pane, out var decoder) ? Decode(decoder, [], flush: true) : "";

    private static string Decode(Decoder decoder, ReadOnlySpan<byte> bytes, bool flush)
    {
        var chars = ArrayPool<char>.Shared.Rent(Encoding.UTF8.GetMaxCharCount(bytes.Length));
        try { return new string(chars, 0, decoder.GetChars(bytes, chars, flush)); }
        finally { ArrayPool<char>.Shared.Return(chars); }
    }
}
