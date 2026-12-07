using System.Text.Json;
using System.Text.Json.Nodes;
using LocalWorkbench.Core;

internal static class RoutingCases
{
    internal static bool AnswerRuleExtraction(JsonNode request)
    {
        if ((string?)request["method"] != "session/prompt" ||
            (string?)request["params"]?["prompt"]?[0]?["text"] is not string prompt ||
            !prompt.StartsWith("ORCHE_EFFORT_RULES\n")) return false;
        string source = prompt.Split("사용자 원문:\n", StringSplitOptions.None)[^1];
        // Deliberately miss the simple Korean imperative: it must bind even if the language model misses it.
        const string freeform = "마지막 검토 단계에서만 최고 단계인 울트라를 쓰도록 부탁할게";
        var rules = source.Contains(freeform) ? new[] {new WorkerEffortRule("review", "ultra", freeform)} : [];
        if(Environment.GetEnvironmentVariable("ORCHE_TEST_SCENARIO")=="retired-rule" &&
            (!source.Contains("폐기한 설정") || !source.Contains("리뷰는 울트라로")))
            throw new InvalidOperationException("The discarded instruction lost its surrounding context");
        if(source.Contains("아니다, 모두 low로"))
            rules=[new("review","ultra","리뷰는 울트라로"),new("all","low","모두 low로")];
        var payload = JsonSerializer.Serialize(new { rules });
        Console.WriteLine(JsonSerializer.Serialize(new { method="session/update", @params=new { sessionId=(string?)request["params"]!["sessionId"],
            update=new {sessionUpdate="agent_message_chunk", content=new {type="text", text=payload}}}}));
        Console.WriteLine(JsonSerializer.Serialize(new { id=(int)request["id"]!, result=new {stopReason="end_turn"} }));
        return true;
    }

    internal static bool Mixed => Environment.GetEnvironmentVariable("ORCHE_TEST_SCENARIO") is
        "model-route" or "auto-route" or "pinned-route" or "provider-route" or "freeform-route" or "retired-rule" or "correct-all" or "no-ultra";

    internal static string[] Levels()
    {
        string? scenario = Environment.GetEnvironmentVariable("ORCHE_TEST_SCENARIO");
        if (scenario == "no-ultra") return ["low", "medium", "xhigh"];
        if (Mixed || scenario=="single-hard" || Environment.GetEnvironmentVariable("ORCHE_STEER_TEST") == "user") return ["low", "medium", "xhigh", "ultra"];
        return scenario == "efforts" ? ["high"] : [];
    }

    internal static void AssertTurn(JsonObject parameters)
    {
        var task = ((string)parameters["input"]![0]!["text"]!).Split('\n')[0];
        var scenario = Environment.GetEnvironmentVariable("ORCHE_TEST_SCENARIO");
        string? expected = scenario switch
        {
            "model-route" or "auto-route" or "freeform-route" => task switch {"alpha"=>"low","beta"=>"ultra","gamma"=>"xhigh",_=>throw new Exception(task)},
            "retired-rule" => task switch {"alpha"=>"low","beta"=>"medium","gamma"=>"xhigh",_=>throw new Exception(task)},
            "correct-all" => "low",
            "single-hard" => "xhigh",
            "pinned-route" => task == "beta" ? "ultra" : "medium",
            "provider-route" => task == "beta" ? "ultra" : null,
            "efforts" => "high",
            _ => Environment.GetEnvironmentVariable("ORCHE_STEER_TEST") == "user" && task == "verify" ? "ultra" : null
        };
        if ((string?)parameters["effort"] != expected || parameters.ContainsKey("effort") != (expected != null))
            throw new InvalidOperationException($"Wrong worker effort on {task}: expected {expected}, received {parameters["effort"]}");
        if (Mixed && task == "gamma" && !((string)parameters["input"]![0]!["text"]!).Contains("문샷 워커"))
            throw new InvalidOperationException("Moonshot brief missing");
    }
}
