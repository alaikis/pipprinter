// Copyright (c) 2026 Alaikis.com Inc
// Lychee Printing Assistant (PipPrinter) is licensed under Mulan PSL v2.
// You can use this software according to the terms and conditions of the Mulan PSL v2.
// You may obtain a copy of Mulan PSL v2 at: http://license.coscl.org.cn/MulanPSL2
using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DuoAssistant.Services
{
    /// <summary>
    /// 把本机打印能力暴露为 MCP（Model Context Protocol）工具，供任意 LLM Agent / MCP 客户端即插即用。
    /// 传输：HTTP streamable MCP（单端点 /api/mcp，POST 收 JSON-RPC、GET 开流式、DELETE 关流），
    /// 客户端无需安装 MCP server，直接以 HTTP 形式接入本机服务。工具调用最终落到 CommandDispatcher，
    /// 与 REST /api/command 完全等价，不新增任何打印能力，只做协议桥接。
    /// </summary>
    public static class McpService
    {
        private const string ProtocolVersion = "2025-06-18";
        private const string ServerName = "litchio-print";
        private const string ServerVersion = "1.0";

        /// <summary>供 /api/agent-tools 清单与 initialize 复用的服务器标识。</summary>
        public static (string name, string version) Describe() => (ServerName, ServerVersion);

        /// <summary>tools/list 的工具定义（MCP 工具），供 /api/mcp 与 /api/agent-tools 复用。</summary>
        public static string ToolsListJson() => BuildToolsList();

        /// <summary>
        /// 处理一条 JSON-RPC 请求（MCP message）。入参 body 为 JSON-RPC 对象或数组；
        /// 返回 (json, hasNotification)：notification（无 id）时 json 为空串、hasNotification=true。
        /// </summary>
        public static (string json, bool isNotification) Handle(string body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return ("{\"jsonrpc\":\"2.0\",\"id\":null,\"error\":{\"code\":-32600,\"message\":\"empty request\"}}", false);

            var raw = JToken.Parse(body);
            var arr = raw.Type == JTokenType.Array;
            var items = new List<JToken>(arr ? (JArray)raw : new[] { raw });

            var responses = new List<string>();
            bool anyNotification = false;
            foreach (var req in items)
            {
                if (req.Type != JTokenType.Object)
                {
                    responses.Add("{\"jsonrpc\":\"2.0\",\"id\":null,\"error\":{\"code\":-32600,\"message\":\"request must be a JSON-RPC object\"}}");
                    continue;
                }
                var o = (JObject)req;
                var id = o["id"] != null ? o["id"] : JValue.CreateNull();
                var method = o["method"]?.ToString();
                var paramsTok = o["params"];

                if (o["id"] == null)
                {
                    // 通知（如 notifications/initialized、ping）：只登记，不回响应
                    anyNotification = true;
                    continue;
                }

                string resultJson = null;
                string protocolError = null;
                try
                {
                    switch (method)
                    {
                        case "initialize":
                            resultJson = BuildInitializeResult();
                            break;
                        case "ping":
                            resultJson = "{}";
                            break;
                        case "tools/list":
                            resultJson = ToolsListJson();
                            break;
                        case "tools/call":
                            resultJson = BuildToolCallResult(paramsTok);
                            break;
                        case "resources/list":
                            resultJson = "{\"resources\":[]}";
                            break;
                        case "prompts/list":
                            resultJson = "{\"prompts\":[]}";
                            break;
                        case "completion/complete":
                            protocolError = "{\"code\":-32601,\"message\":\"not supported\"}";
                            break;
                        default:
                            protocolError = "{\"code\":-32601,\"message\":\"method not found: " +
                                (method ?? "") + "\"}";
                            break;
                    }
                }
                catch (Exception ex)
                {
                    protocolError = "{\"code\":-32603,\"message\":\"" +
                        ex.Message.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"}";
                }

                if (protocolError != null)
                {
                    var errObj = new JObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = JToken.Parse(protocolError) };
                    responses.Add(errObj.ToString(Formatting.None));
                }
                else
                {
                    var okObj = new JObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = JToken.Parse(resultJson) };
                    responses.Add(okObj.ToString(Formatting.None));
                }
            }

            string outJson = arr
                ? "[" + string.Join(",", responses) + "]"
                : (responses.Count > 0 ? responses[0] : "");
            return (outJson, anyNotification);
        }

        private static string BuildInitializeResult()
        {
            var init = new JObject
            {
                ["protocolVersion"] = ProtocolVersion,
                ["serverInfo"] = new JObject { ["name"] = ServerName, ["version"] = ServerVersion },
                ["capabilities"] = new JObject
                {
                    ["tools"] = new JObject { ["listChanged"] = false }
                }
            };
            return init.ToString(Formatting.None);
        }

        private static string BuildToolsList()
        {
            var schema = JObject.FromObject(new
            {
                type = "object",
                properties = new
                {
                    target = new { type = "string",
                        description = "本机文件路径 / http(s) 下载链接 / 内联内容。" },
                    printer = new { type = "string",
                        description = "可选。目标打印机名称或别名；省略时按画像自动选机。" },
                    paperKind = new { type = "string",
                        description = "可选。纸张或面单尺寸，如 100mm x 150mm。" },
                    copies = new { type = "integer", description = "可选。份数，默认 1。" },
                    duplex = new { type = "string",
                        description = "可选。simplex / duplexlong / duplexshort。" },
                    color = new { type = "string",
                        description = "可选。true / false / 跟随打印机。" }
                },
                required = new[] { "target" }
            });
            var tool = JObject.FromObject(new
            {
                name = "print",
                description = "把文件、下载链接或内联内容静默打印到本机打印机。" +
                    "由 Litchio Print Assistant 内嵌本机服务执行，支持自动选机、参数下发与回执。",
                inputSchema = schema
            });
            return "{\"tools\":[" + tool + "]}";
        }

        private static string BuildToolCallResult(JToken paramsTok)
        {
            string name = paramsTok?["name"]?.ToString();
            var args = paramsTok?["arguments"];
            if (name != "print")
            {
                var err = new JObject
                {
                    ["content"] = JArray.Parse("[{\"type\":\"text\",\"text\":\"unknown tool: " +
                        (name ?? "") + "\"}]"),
                    ["isError"] = true
                };
                return err.ToString(Formatting.None);
            }

            // 透传 arguments 作为命令 payload；缺 target 时明确报错，避免空任务入队。
            string payload = args != null ? args.ToString(Formatting.None) : "{}";
            var missing = JObject.Parse(payload);
            if (missing["target"] == null && missing["url"] == null &&
                missing["path"] == null && missing["html"] == null && missing["text"] == null)
            {
                var err = new JObject
                {
                    ["content"] = JArray.Parse("[{\"type\":\"text\",\"text\":\"print tool requires 'target' (or url/path/html/text)\"}]"),
                    ["isError"] = true
                };
                return err.ToString(Formatting.None);
            }

            // 与 REST 便捷端点 /api/print 完全等价：落到 QueuePrint（AutoPrint 自动识别）。
            var resultJson = CommandDispatcher.Execute("AutoPrint", payload);
            var resultObj = JObject.Parse(resultJson);
            int code = resultObj["code"] != null ? (int)resultObj["code"] : 0;
            bool ok = code == 200;
            var text = "code=" + code + " " +
                       (resultObj["error"]?.ToString() ?? "") + " " +
                       resultObj["data"]?.ToString(Formatting.None) ?? "";
            var outJ = new JObject
            {
                ["content"] = JArray.FromObject(new[]
                {
                    new { type = "text", text = text }
                }),
                ["isError"] = !ok
            };
            return outJ.ToString(Formatting.None);
        }
    }
}
