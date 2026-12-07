using LocalWorkbench.Core;

internal static class CoordinatorReplyCases
{
    private static IEnumerable<string[]> Chunkings(string text)
    {
        yield return [text];
        yield return text.Select(c => c.ToString()).ToArray();
        yield return text.Chunk(3).Select(chars => new string(chars)).ToArray();
        for (int i = 1; i < text.Length; i++)
            yield return [text[..i], text[i..]];
    }

    private static void CheckReply(string text, string preview, (string?, string?) expected, bool structured = true)
    {
        foreach (var chunks in Chunkings(text))
        {
            var reply = new CoordinatorReply();
            foreach (string chunk in chunks)
            {
                reply.Append(chunk);
                if (!preview.StartsWith(reply.Preview, StringComparison.Ordinal) ||
                    structured && reply.Preview.Contains("private"))
                    throw new Exception("Unexpected preview: " + reply.Preview);
            }
            if (reply.Preview != preview || reply.Finish(text) != expected)
                throw new Exception("Unexpected final reply for " + text);
        }
    }

    private static void VerifyIndentedFences()
    {
        const string json = """{"action":"edit","task":"private","report":"ok"}""";
        const string partial = "{\"action\":\"edit\",\"task\":\"private\"";
        const string noReport = """{"action":"edit","task":"private"}""";
        foreach (string nl in new[] { "\n", "\r\n", "\r" })
        {
            foreach (string indent in new[] { " ", "\t", "    " })
            {
                string header = indent + "```orche" + nl;
                CheckReply(header + json + nl + "```", "ok", (null, json));
                CheckReply(header + json + nl + "``` ", "ok", (null, json));
                CheckReply("intro" + nl + header + json + nl + "```", "intro\n\nok", ("intro", json));
                CheckReply("intro" + nl + header + json + nl + "``` ", "intro\n\nok", ("intro", json));
                CheckReply("intro" + nl + header + noReport + nl + "``` ", "intro", ("intro", noReport));
                CheckReply("intro" + nl + header + partial, "intro", (null, ""));
                CheckReply("intro" + nl + indent + "```orche", "intro", (null, ""));
            }
            string close = nl + "  ```";
            CheckReply(nl + "  ```orche" + nl + json + close, "ok", (null, json));
            CheckReply("intro" + nl + "  ```orche \t" + nl + json + close + "\t" + nl,
                "intro\n\nok", ("intro", json));
            string legacy = " ```json" + nl + json + nl + "```";
            CheckReply(legacy, "ok", (null, legacy));
            CheckReply(legacy + nl + "suffix", "ok", (null, ""));
            CheckReply(legacy + nl + "suffix" + close, "ok", (null, ""));
            CheckReply("intro" + nl + " ```orche" + nl + json + close + nl + "suffix", "intro\n\nok", (null, ""));
            CheckReply("intro" + nl + " ```orche" + nl + json + close + nl + "suffix" + close,
                "intro\n\nok", (null, ""));
            string ordinary = "    ordinary" + nl + "    next";
            CheckReply(nl + ordinary, ordinary, (ordinary, null));
            CheckReply(ordinary, ordinary, (ordinary, null));
            CheckReply("```" + nl + "[1]" + nl + "```" + nl, "", (null, ""));
            string sample = "```md" + nl + "```orche" + nl + json + nl + "```";
            CheckReply(sample, sample, (sample, null), structured: false);
            CheckReply(sample + nl + "```", sample, (null, ""), structured: false);
            foreach (var prefix in new[] { "```", "```o", "```or", "```orc", "```orch", "```orche" })
            foreach (var tail in new[] { "", " ", "\t" })
            {
                CheckReply("intro" + nl + "  " + prefix + tail, "intro", (null, ""));
                CheckReply("  " + prefix + tail, "", (null, ""));
            }
            foreach (var prefix in new[] { "```j", "```js", "```jso", "```json" })
                CheckReply(nl + "  " + prefix, "", (null, ""));
            CheckReply(legacy + "\t" + nl, "ok", (null, legacy + "\t" + nl));
            string indentedClose = " ```json" + nl + json + nl + "\t``` \t" + nl;
            CheckReply(indentedClose, "ok", (null, indentedClose));
            CheckReply(" ```json" + nl + json, "ok", (null, ""));
            CheckReply(" ```orche" + nl + json, "ok", (null, ""));
            CheckReply(" ```json" + nl + "[" + partial, "", (null, ""));
            foreach (string marker in new[] { "````", "~~~" })
            {
                string example = "intro" + nl + "   " + marker + "markdown" + nl + "  ```orche" + nl +
                    json + close + nl + "   " + marker + "\t" + nl + "끝";
                CheckReply(example, example, (example, null), structured: false);
                example = example.Replace("private", "example");
                CheckReply(example + nl + "  ```orche" + nl + json + close,
                    example + "\n\nok", (example, json));
            }
        }
        CheckReply("  " + json, "ok", (null, "  " + json));
        CheckReply("  [" + json + "]", "", (null, ""));
        CheckReply("intro\n  일반 문장", "intro\n  일반 문장", ("intro\n  일반 문장", null));
    }

    private static void VerifyBoundaries()
    {
        const string array = "[{\"action\":\"edit\",\"task\":\"private\"";
        foreach (string text in new[] { array, "[ { \"action\": \"edit\", \"task\": \"private\"", "[\n" + array[1..],
            "[{\"action\":\"reply\",\"report\":\"hi\"}]", "[]", "[ ]", "[", "[1, 2", "[1, 2]",
            "[\"edit\",\"private\"", "[\"edit\",\"task\":\"private\"", "[1, {}] suffix",
            "[1, {\"action\":\"edit\",\"task\":\"private\"", "[\"action\":\"edit\",\"task\":\"private\"",
            "[[{\"task\":\"private\"", "[true]", "[null]", "[\"private\"",
            "```json\n" + array, "```json\n[]\n```", "```json\n[1] suffix\n```", "```\n" + array, "```\n[1]\n```",
            "```orche", "```json", "```", "```\r\n", "```csharp", "앞말\n```orche", "앞말\n```orche \r" })
        foreach (var chunks in Chunkings(text))
        {
            var reply = new CoordinatorReply();
            foreach (var chunk in chunks)
            {
                reply.Append(chunk);
                string allowed = text.StartsWith("앞말") ? "앞말" : "";
                if (!allowed.StartsWith(reply.Preview, StringComparison.Ordinal))
                    throw new Exception("Structured prefix exposed: " + reply.Preview);
            }
            if (reply.Finish(text) != (null, ""))
                throw new Exception("Structured prefix accepted at EOF: " + text);
        }

        foreach (var (held, released) in new[] { ("[", "안내] 확인했습니다"), ("[", "문서](https://example.com)"),
            ("[1", "단계](url)"), ("[2026", "-12-04] 요약"), ("[1.5", "배] 향상"),
            ("[true", "/false] 비교"), ("[null", "값] 처리"), ("[-", "주의] 안내"), ("[1", ":00] 시작"),
            ("    [1", "단계](url)"), (" ```\n[1", "단계](url)\n```"),
            ("```\n[1]\n```\n", "설명"),
            ("[[", "위키]]"), ("[1] ", "첫 번째 항목"), ("[1, 2] ", "범위입니다"), ("[ ] ", "체크 항목"),
            ("[\"인용\"] ", "설명"), ("[[true, false, null, -1.2e+3], \"{]\\\"\" ] ", "설명") })
        {
            string text = held + released;
            foreach (var chunks in Chunkings(text))
            {
                int length = 0;
                var reply = new CoordinatorReply();
                foreach (var chunk in chunks)
                {
                    length += chunk.Length;
                    reply.Append(chunk);
                    if (reply.Preview != (length <= held.Length ? "" : text[..length].TrimEnd()))
                        throw new Exception("Incorrect preview boundary for " + text[..length]);
                }
                if (reply.Finish(text) != (text, null)) throw new Exception("Lost public answer: " + text);
            }
        }
        var prose = new CoordinatorReply();
        prose.Append("intro\n  ");
        prose.Append("일");
        if (prose.Preview != "intro\n  일") throw new Exception("Indented prose was buffered");
    }

    public static void Verify()
    {
        VerifyBoundaries();
        VerifyIndentedFences();
        const string indented = "    ordinary\n    next";
        CheckReply(indented, indented, (indented, null));
        CheckReply("\n\n" + indented + "\n", indented, (indented, null));
        CheckReply(" \t\r\n\tordinary\n", "\tordinary", ("\tordinary", null));
        const string intro = "두 기준을 비교하겠습니다.";
        const string decision = """{"task":"private work","report":"보고","action":"inspect"}""";
        var stream = new CoordinatorReply();
        stream.Append("두 기준");
        if (stream.Preview != "두 기준") throw new Exception("Ordinary reply was buffered");
        stream.Append("을 비교하겠습니다.");
        foreach (var ch in "\r\n```orche\r\n" + decision + "\r\n```")
        {
            stream.Append(ch.ToString());
            if (stream.Preview.Contains("orche") || stream.Preview.Contains("private"))
                throw new Exception("Control data in the visible text");
        }
        if (stream.Preview != intro+"\n\n보고" || stream.Finish("") != (intro, decision))
            throw new Exception("A prefaced command lost its report or executable payload");
        foreach (string text in new[]{ intro,"[문서](url)","```\nconsole.log(1)\n```",
            "```\n[1]\n`code`\n```", "```\n[안내] 예시\n```",
            "예시\n````markdown\n```orche\n"+decision+"\n```\n````\n끝" })
        foreach (var chunks in Chunkings(text))
        {
            var plain = new CoordinatorReply();
            foreach (var chunk in chunks) plain.Append(chunk);
            if (plain.Finish(text) != (text, null) || plain.Preview != text)
                throw new Exception("Public Markdown misclassified: "+text);
        }
        foreach (var text in new[]{ decision, "```json\r\n"+decision+"\r\n```" })
        {
            var legacy = new CoordinatorReply();
            foreach (char ch in text) legacy.Append(ch.ToString());
            if (legacy.Preview != "보고" || legacy.Finish(text) != (null, text))
                throw new Exception("Legacy structured decision failed");
        }
        var incomplete = new CoordinatorReply();
        incomplete.Append(intro+"\n```orche\n"+decision);
        if(incomplete.Finish("").Decision != "") throw new Exception("Incomplete command could be executed");
        Console.WriteLine("PASS public answers, partial reports, fenced commands and ordinary code samples");
    }
}
