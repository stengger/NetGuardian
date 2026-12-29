using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace NetGuardian.App.Mcp;

internal sealed record McpReply(object Data, bool IsError = false)
{
    internal static McpReply Fail(string reason) => new(new { error = reason }, true);
}

internal sealed record McpCall(string Name, JsonElement Arguments, bool ReadOnly)
{
    public JournalPages? Pages { get; init; }
    public int Number(string field, int fallback = 0) =>
        Arguments.TryGetProperty(field, out var value) ? value.GetInt32() : fallback;
}

internal static class McpProtocol
{
    private sealed record Parameter(string Name, string Type, bool Required = false, int? Minimum = null, int? Maximum = null)
    {
        public bool Accepts(JsonElement value) => Type switch
        {
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n >= Minimum && n <= Maximum,
            "string" => value.ValueKind == JsonValueKind.String && value.GetString() is { Length: 32 } id && Guid.TryParseExact(id, "N", out _),
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            _ => false
        };
    }

    private sealed record Tool(string Name, string Description, bool ReadOnly, params Parameter[] Parameters)
    {
        public object Schema() => new
        {
            name = Name, description = Description,
            inputSchema = new
            {
                type = "object", additionalProperties = false,
                properties = Parameters.ToDictionary(p => p.Name, p =>
                {
                    var schema = new Dictionary<string, object> { ["type"] = p.Type };
                    if (p.Minimum.HasValue) schema["minimum"] = p.Minimum.Value;
                    if (p.Maximum.HasValue) schema["maximum"] = p.Maximum.Value;
                    if (p.Type == "string") schema["pattern"] = "^[0-9a-fA-F]{32}$";
                    return schema;
                }),
                required = Parameters.Where(p => p.Required).Select(p => p.Name)
            },
            annotations = new { readOnlyHint = ReadOnly, destructiveHint = !ReadOnly,
                idempotentHint = ReadOnly, openWorldHint = Name == "start_sampling" }
        };

        public bool Valid(JsonElement args) => args.ValueKind == JsonValueKind.Object &&
            Parameters.All(p => !p.Required || args.TryGetProperty(p.Name, out _)) &&
            args.EnumerateObject().All(property => Parameters.Any(p => property.NameEquals(p.Name) && p.Accepts(property.Value)));
    }

    private static readonly Tool[] Tools =
    [
        new("get_status", "读取本机采样、权限、双端连接、最新样本与时间。local 是运行 MCP 的电脑，peer 是配对电脑，请先确认控制端和被控端。", true),
        new("analyze_window", "分析当前或最后一次采样的最近 30 分钟，含双方统计与可疑时刻。seconds 默认 1800，endSecondsAgo 按最后样本往前计算。探针不代表远控实际丢包。", true,
            new("seconds", "integer", false, 1, 1800), new("endSecondsAgo","integer", false, 0, 1799)),
        new("compare_windows", "从同一快照比较两段等长且不重叠的时间。两个结束偏移均从最后样本往前数秒。单屏或双屏须由用户指明。", true,
            new("seconds", "integer", true, 1, 900), new("firstEndSecondsAgo","integer", true, 0, 1799),
            new("secondEndSecondsAgo","integer", true, 0, 1799)),
        new("list_clips", "按新到旧列出每页 30 个片段、来源和触发指标。offset 为跳过条数。PeerStutter 表示对端快捷标记，Automatic 仅表示探测异常，HighUpload 是同一条记录中较早计数区间的高上传，不证明拥塞或实际卡顿。", true,
            new Parameter("offset", "integer", false, 0, 1000000)),
        new("read_clip", "根据 list_clips 的 id 回放标记前 20 秒、后 10 秒的两端样本。留意是否完整及时间可信度。", true,
            new Parameter("id", "string", true)),
        new("list_sessions", "列出本机最近一小时已写入的会话、UTC 起点、可查范围和缺口。offset 使用上一页的 nextOffset。", true,
            new Parameter("offset", "integer", false, 0, 1000000)),
        new("read_system_events", "只读查询已记录会话起点后的本机事件类别、时间和采样空白，包含会话停止后到下一轮开始前的系统事件。不返回日志正文。", true,
            new("id", "string", true), new("startSeconds", "integer", true, 0, int.MaxValue),
            new("seconds", "integer", true, 1, 3600)),
        new("read_samples", "读取指定会话内已写入的样本。startSeconds 从会话原始起点起算，含起点、不含终点。同连接按 nextAfterSequence 续页。网卡总量和独立探测不能证明应用归属或串流丢包。", true,
            new("id", "string", true), new("startSeconds", "integer", true, 0, int.MaxValue),
            new("seconds", "integer", true, 1, 3600), new("afterSequence", "integer", false, 0, int.MaxValue)),
        new("rank_traffic", "查询已保存的本机匿名进程收发排行。传 id 时从会话起点所在 UTC 整秒偏移 startSeconds，最多 3600 秒。atUploadPeak 为真时只查相应网卡峰值窗口中点所在整秒，60 秒以内附实测秒总量。不传 id 时按距今 endSecondsAgo 查近七天区间。最多 20 项，不会开始采集。", true,
            new("id", "string"), new("startSeconds","integer",false,0,int.MaxValue), new("atUploadPeak","boolean"),
            new("seconds","integer",true,1,604800), new("endSecondsAgo","integer",false,0,604799)),
        new("analyze_history", "按会话起点的相对秒数分析本机证据、反例和缺口。仅在同一出口和实际重叠的计数区间内作比较。", true,
            new("id", "string", true), new("startSeconds", "integer", true, 0, int.MaxValue),
            new("seconds", "integer", true, 1, 3600)),
        new("list_experiments", "列出匿名基准、目标、手动串流观察和明细状态。时间相对首条样本，区间不定位到单秒。Expires 是普通期限，置顶仅延长摘要。同一连接按 nextOffset 续页。", true,
            new Parameter("offset","integer",false,0,63)),
        new("compare_experiments", "对照两个已保存的匿名基准并在本机同条件记录中复核重复结果。查看独立对照数、方向、反例与排除项。next.preferred 为空时不建议具体设置。不会更改参数。", true,
            new("first", "string", true), new("second", "string", true)),
        new("start_sampling", "开始本机独立诊断，默认 600 秒，连接结束自动停止。存在上一轮内存样本时仅经用户同意再设 replacePrevious=true，已存片段保留。不会连接对端。", false,
            new("seconds", "integer", false, 15, 1800), new("replacePrevious", "boolean")),
        new("stop_sampling", "仅停止本 MCP 会话启动的独立采样。未收齐的标记会提前保存为不完整片段。", false),
        new("mark_stutter", "在当前采样中标记此刻的疑似卡顿，写入本机历史。等待标记后 10 秒的样本再查询。不会操作对端。", false)
    ];

    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });
    private static readonly object[] Schemas = Tools.Select(t => t.Schema()).ToArray();
    private static readonly string Version = typeof(McpProtocol).Assembly.GetName().Version!.ToString(3);

    // 按行处理，连接级顺序执行。未知通知不回复，任何通知都不能触发工具。
    internal static async Task RunAsync(Stream stream, Func<McpCall, Task<McpReply>> invoke, CancellationToken token)
    {
        var buffer = new byte[4096];
        var line = new ArrayBufferWriter<byte>();
        var pages = new JournalPages();
        var initialized = false;
        var ready = false;
        int count;
        while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            for (var offset = 0; offset < count;)
            {
                var newline = Array.IndexOf(buffer, (byte)'\n', offset, count - offset);
                var length = (newline < 0 ? count : newline) - offset;
                if (line.WrittenCount + length > 65536) throw new IOException();
                line.Write(buffer.AsSpan(offset, length));
                if (newline < 0) break;
                offset = newline + 1;
                if (line.WrittenCount == 0) continue;
                var response = await HandleAsync(line.WrittenMemory).ConfigureAwait(false);
                line.Clear();
                if (response == null) continue;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(response);
                token.ThrowIfCancellationRequested();
                await stream.WriteAsync(bytes, token).ConfigureAwait(false);
                await stream.WriteAsync("\n"u8.ToArray(), token).ConfigureAwait(false);
            }
        }

        async Task<object?> HandleAsync(ReadOnlyMemory<byte> bytes)
        {
            object? id = null;
            object Error(int code, string message) => new { jsonrpc = "2.0", id, error = new { code, message } };
            object Result(object result) => new { jsonrpc = "2.0", id, result };
            JsonDocument document;
            try { document = JsonDocument.Parse(bytes, new() { MaxDepth = 24 }); }
            catch (JsonException) { return Error(-32700, "Parse error"); }
            using (document)
            {
                var root = document.RootElement;
                if (!UniqueObject(root) || Text(root, "jsonrpc") != "2.0" || Text(root, "method") is not { } method)
                    return Error(-32600, "Invalid request");
                if (!root.TryGetProperty("id", out var requestId))
                {
                    if (initialized && method == "notifications/initialized") ready = true;
                    return null;
                }
                if (requestId.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
                    return Error(-32600, "Invalid request");
                id = requestId.Clone();
                var parameters = root.TryGetProperty("params", out var p) ? p : Empty;
                if (!UniqueObject(parameters)) return Error(-32602, "Invalid params");
                if (method == "ping") return Result(Empty);
                if (method == "initialize" && !initialized)
                {
                    if (Text(parameters, "protocolVersion") is not { } requested ||
                        !parameters.TryGetProperty("clientInfo", out var client) || !UniqueObject(client) ||
                        !parameters.TryGetProperty("capabilities", out var capabilities) || !UniqueObject(capabilities))
                        return Error(-32602, "Invalid params");
                    initialized = true;
                    return Result(new
                    {
                        protocolVersion = requested is "2024-11-05" or "2025-03-26" or "2025-06-18" ? requested : "2025-11-25",
                        capabilities = new { tools = new { listChanged = false } },
                        serverInfo = new { name = "netguardian", version = Version },
                        instructions = "确认两台电脑角色后再归因。探针与远控路径可能不同；网卡速率和进程事件的统计范围不同。缺样、时钟不可靠、仅摘要不能作为零延迟或零丢包。"
                    });
                }
                if (!ready) return Error(-32002, "Not initialized");
                if (method == "tools/list") return Result(new { tools = Schemas });
                if (method != "tools/call") return Error(-32601, "Method not found");
                var name = Text(parameters, "name");
                var tool = Tools.FirstOrDefault(t => t.Name == name);
                var args = parameters.TryGetProperty("arguments", out var a) ? a : Empty;
                if (tool == null || !UniqueObject(args) || !tool.Valid(args))
                    return Error(-32602, "Invalid tool or arguments");
                token.ThrowIfCancellationRequested();
                var reply = await invoke(new(tool.Name, args, tool.ReadOnly) { Pages = pages }).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (tool.Name is "list_sessions" or "read_samples" or "rank_traffic" or "read_system_events" or "analyze_history" or "list_experiments" or "compare_experiments" &&
                    JsonSerializer.SerializeToUtf8Bytes(id).Length > 1024) return Error(-32602, "Request id too long");
                return Result(new { isError = reply.IsError, content = new[] { new { type = "text", text = JsonSerializer.Serialize(reply.Data) } } });
            }
        }
    }

    private static bool UniqueObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().All(p => seen.Add(p.Name));
    }

    private static string? Text(JsonElement value, string name) =>
        value.TryGetProperty(name, out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
}
