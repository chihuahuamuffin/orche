using System.Text;

namespace LocalWorkbench.Core;

// A regular answer is public text. A legacy JSON decision exposes only its report.
// A coordinator can also speak first, then append a fenced orche command on a new line.
internal sealed class CoordinatorReply
{
    private const string CommandFence = "```orche";
    private readonly StreamingReportExtractor decision = new();
    private readonly StringBuilder opening = new(), prose = new(), pendingFence = new(), command = new();
    private enum Format { Unknown, Header, FenceBody, Array, AfterArrayFence, Invalid, Public, Decision, Command }
    private Format format;
    private enum ArrayState
    {
        FirstValue, Value, AfterValue, AfterString, String, Escape, UnicodeEscape, Literal,
        Minus, Zero, Integer, DecimalPoint, Fraction, Exponent, ExponentSign, ExponentDigits
    }
    private ArrayState arrayState;
    private int headerStart, matched, arrayDepth, literalOffset, unicodeRemaining, closingTicks;
    private string literal = "";
    private bool bareFence, afterArrayNewline;
    private bool lineStart = true, lastWasCr, headerPadding, fencedDecision;
    private int lineOffset, codeFenceLength;
    private char codeFenceChar;
    private string? publicSnapshot;

    private string PublicText => publicSnapshot ??= prose.ToString().TrimEnd();
    public string ConversationPreview => format is Format.Public or Format.Command ? PublicText : "";
    public string Preview => format switch
    {
        Format.Public => PublicText,
        Format.Command => Join(PublicText, decision.CurrentReport),
        _ => decision.CurrentReport
    };

    internal static string Join(string intro, string? report)
    {
        if (string.IsNullOrWhiteSpace(report)) return intro;
        if (intro.Length == 0 || report.StartsWith(intro, StringComparison.Ordinal)) return report;
        if (intro.StartsWith(report, StringComparison.Ordinal)) return intro;
        return intro + "\n\n" + report;
    }

    public void Append(string chunk)
    {
        foreach (char c in chunk)
        {
            bool pairedLf = lastWasCr && c == '\n';
            lastWasCr = c == '\r';
            if (pairedLf)
            {
                // CR already ended the line. Preserve the LF in the original text.
                switch (format)
                {
                    case Format.Public:
                        prose.Append(c);
                        lineOffset = prose.Length;
                        break;
                    case Format.FenceBody or Format.Array or Format.AfterArrayFence:
                        opening.Append(c);
                        break;
                    case Format.Command when command.Length > 0:
                        command.Append(c);
                        decision.Append("\n");
                        break;
                    case Format.Decision:
                        decision.Append("\n");
                        break;
                }
                continue;
            }
            switch (format)
            {
                case Format.Unknown:
                    if (char.IsWhiteSpace(c))
                    {
                        // Only the indentation on the first content line matters to Markdown.
                        if (c is '\r' or '\n') opening.Clear();
                        else opening.Append(c);
                        break;
                    }
                    headerStart = opening.Length;
                    opening.Append(c);
                    if (c == '`') format = Format.Header;
                    else ClassifyBody(c);
                    break;
                case Format.Header:
                    opening.Append(c);
                    if (opening.Length - headerStart <= 3 && c != '`') ReleaseOpening();
                    else if (c is '\r' or '\n')
                    {
                        string header = opening.ToString(headerStart, opening.Length - 1 - headerStart).TrimEnd(' ', '\t');
                        bareFence = header == "```";
                        if (header == CommandFence)
                        {
                            format = Format.Command;
                            opening.Clear();
                        }
                        else if (bareFence || header.Equals("```json", StringComparison.OrdinalIgnoreCase))
                        {
                            fencedDecision = true;
                            format = Format.FenceBody;
                        }
                        else ReleaseOpening();
                    }
                    break;
                case Format.FenceBody:
                    opening.Append(c);
                    if (!char.IsWhiteSpace(c)) ClassifyBody(c);
                    break;
                case Format.Array:
                    opening.Append(c);
                    ScanArray(c);
                    if (format == Format.Public) ReleaseOpening();
                    break;
                case Format.AfterArrayFence:
                    opening.Append(c);
                    if (!char.IsWhiteSpace(c)) ReleaseOpening();
                    break;
                case Format.Public:
                    ReadPublic(c);
                    break;
                case Format.Command:
                    command.Append(c);
                    decision.Append(c.ToString());
                    break;
                case Format.Decision:
                    decision.Append(c.ToString());
                    break;
                case Format.Invalid:
                    return;
            }
        }
    }

    private void ClassifyBody(char c)
    {
        if (c == '{')
        {
            format = Format.Decision;
            decision.Append("{");
            opening.Clear();
        }
        else if (c == '[')
        {
            format = fencedDecision && !bareFence ? Format.Invalid : Format.Array;
            arrayDepth = 1;
        }
        else ReleaseOpening();
    }

    private void ReleaseOpening()
    {
        string buffered = opening.ToString();
        opening.Clear();
        format = Format.Public;
        lastWasCr = false;
        Append(buffered);
    }

    private void ReadPublic(char c)
    {
        if (lineStart && codeFenceLength == 0)
        {
            if ((matched == 0 || matched >= 3) && c is ' ' or '\t')
            {
                headerPadding = matched >= 3;
                pendingFence.Append(c);
                return;
            }
            if (!headerPadding && matched < CommandFence.Length && c == CommandFence[matched])
            {
                pendingFence.Append(c);
                matched++;
                return;
            }
            if (matched == CommandFence.Length && c is '\r' or '\n')
            {
                pendingFence.Clear();
                format = Format.Command;
                return;
            }
            prose.Append(pendingFence);
            pendingFence.Clear();
            matched = 0;
            headerPadding = false;
        }
        prose.Append(c);
        publicSnapshot = null;
        lineStart = c is '\r' or '\n';
        if (lineStart)
        {
            TrackCodeFence();
            lineOffset = prose.Length;
        }
    }

    private void ScanArray(char c)
    {
        if (arrayDepth == 0)
        {
            if (closingTicks > 0)
            {
                if (c == '`') { closingTicks++; return; }
                if (closingTicks >= 3 && c is ' ' or '\t') return;
                format = closingTicks >= 3 && c is '\r' or '\n' ? Format.AfterArrayFence : Format.Public;
                return;
            }
            if (char.IsWhiteSpace(c)) { afterArrayNewline |= c is '\r' or '\n'; return; }
            // A closing code fence is framing, not public text following the array.
            if (bareFence && afterArrayNewline && c == '`') { closingTicks = 1; return; }
            format = Format.Public;
            return;
        }
        bool digit = char.IsAsciiDigit(c);
        switch (arrayState)
        {
            case ArrayState.FirstValue:
            case ArrayState.Value:
                if (c is ' ' or '\t' or '\r' or '\n') return;
                if (c == ']' && arrayState == ArrayState.FirstValue) break;
                switch (c)
                {
                    case '{': format = Format.Invalid; return;
                    case '[': arrayDepth++; arrayState = ArrayState.FirstValue; return;
                    case '"': arrayState = ArrayState.String; return;
                    case '-': arrayState = ArrayState.Minus; return;
                    case '0': arrayState = ArrayState.Zero; return;
                    case >= '1' and <= '9': arrayState = ArrayState.Integer; return;
                    case 't' or 'f' or 'n':
                        literal = c switch { 't' => "true", 'f' => "false", _ => "null" };
                        literalOffset = 1;
                        arrayState = ArrayState.Literal;
                        return;
                    default: format = Format.Public; return;
                }
            case ArrayState.String:
                if (c == '"') arrayState = ArrayState.AfterString;
                else if (c == '\\') arrayState = ArrayState.Escape;
                else if (c < ' ') format = Format.Public;
                return;
            case ArrayState.Escape:
                if (c == 'u') { unicodeRemaining = 4; arrayState = ArrayState.UnicodeEscape; }
                else if (c is '"' or '\\' or '/' or 'b' or 'f' or 'n' or 'r' or 't') arrayState = ArrayState.String;
                else format = Format.Public;
                return;
            case ArrayState.UnicodeEscape:
                if (!char.IsAsciiHexDigit(c)) format = Format.Public;
                else if (--unicodeRemaining == 0) arrayState = ArrayState.String;
                return;
            case ArrayState.Literal:
                if (c != literal[literalOffset]) format = Format.Public;
                else if (++literalOffset == literal.Length) arrayState = ArrayState.AfterValue;
                return;
            case ArrayState.Minus:
                if (!digit) format = Format.Public;
                else arrayState = c == '0' ? ArrayState.Zero : ArrayState.Integer;
                return;
            case ArrayState.Integer:
            case ArrayState.Zero:
            case ArrayState.Fraction:
                if (digit && arrayState != ArrayState.Zero) return;
                if (c == '.' && arrayState != ArrayState.Fraction) { arrayState = ArrayState.DecimalPoint; return; }
                if (c is 'e' or 'E') { arrayState = ArrayState.Exponent; return; }
                break;
            case ArrayState.DecimalPoint:
                if (digit) arrayState = ArrayState.Fraction;
                else format = Format.Public;
                return;
            case ArrayState.Exponent:
                if (c is '+' or '-') { arrayState = ArrayState.ExponentSign; return; }
                goto case ArrayState.ExponentSign;
            case ArrayState.ExponentSign:
                if (digit) arrayState = ArrayState.ExponentDigits;
                else format = Format.Public;
                return;
            case ArrayState.ExponentDigits:
                if (digit) return;
                break;
            case ArrayState.AfterString:
                if (c == ':') { format = Format.Invalid; return; }
                break;
        }

        // A complete element accepts whitespace, a comma, or its array's closing bracket.
        if (c is ' ' or '\t' or '\r' or '\n')
        {
            if (arrayState != ArrayState.AfterString) arrayState = ArrayState.AfterValue;
        }
        else if (c == ',') arrayState = ArrayState.Value;
        else if (c == ']') { arrayDepth--; arrayState = ArrayState.AfterValue; }
        else format = Format.Public;
    }

    private void TrackCodeFence()
    {
        int pos = lineOffset;
        while (pos < prose.Length && pos - lineOffset < 3 && prose[pos] == ' ') pos++;
        if (pos == prose.Length || prose[pos] is not ('`' or '~')) return;
        char marker = prose[pos];
        int end = pos;
        while (end < prose.Length && prose[end] == marker) end++;
        if (end - pos < 3) return;
        if (codeFenceLength == 0)
        {
            // Backtick fence info strings cannot themselves contain a backtick.
            if (marker == '`')
                for (int i = end; i < prose.Length; i++)
                    if (prose[i] == '`') return;
            codeFenceLength = end - pos;
            codeFenceChar = marker;
        }
        else if (codeFenceChar == marker && end - pos >= codeFenceLength)
        {
            while (end < prose.Length && prose[end] is ' ' or '\t') end++;
            if (end == prose.Length - 1) codeFenceLength = 0;
        }
    }

    // Called only at end_turn. A partial or malformed command must go through decision validation.
    public (string? PublicText, string? Decision) Finish(string raw)
    {
        if (format is Format.Invalid or Format.Array or Format.AfterArrayFence or Format.Header or Format.FenceBody ||
            format == Format.Public && matched >= 3)
            return (null, "");

        if (format == Format.Command || format == Format.Decision && fencedDecision)
        {
            string block = format == Format.Command ? command.ToString() : raw;
            var trimmed = block.AsSpan().TrimEnd(" \t\r\n");
            int lastLine = trimmed.LastIndexOfAny('\r', '\n');
            if (lastLine < 0 || !trimmed[(lastLine + 1)..].Trim(" \t").SequenceEqual("```"))
                return (null, "");
            var payload = trimmed[..lastLine].Trim();
            var lines = payload.EnumerateLines();
            if (format == Format.Decision) lines.MoveNext(); // Skip the legacy opening fence.
            while (lines.MoveNext())
                if (lines.Current.Trim(" \t").SequenceEqual("```")) return (null, "");
            if (format == Format.Command)
                return (prose.Length == 0 ? null : PublicText, payload.ToString());
        }
        if (format == Format.Decision) return (null, raw);
        var body = raw.AsSpan().TrimEnd();
        int start = 0;
        for (int i = 0; i < body.Length && char.IsWhiteSpace(body[i]); i++)
            if (body[i] is '\r' or '\n') start = i + 1;
        return (body[start..].ToString(), null);
    }
}
