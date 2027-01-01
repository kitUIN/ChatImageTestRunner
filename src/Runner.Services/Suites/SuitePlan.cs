using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Runner.Reporting;

namespace Runner.Services.Suites;

public sealed record SuiteTask(string Id, string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Cases = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? ChangedPaths = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Ids = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Targets = null);

public sealed record SuitePlan(int Version, string Name, IReadOnlyList<SuiteTask> Tasks)
{
    private const int MaxTasks = 128;
    private const string TaskId = @"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$";
    private const string MatrixId = @"^[A-Z][A-Z0-9]{1,31}(?:\.[A-Za-z0-9_-]+){0,3}$";
    private const string CompatId = @"^[A-Z][A-Z0-9]{1,31}$";
    private const string Target = @"^(fabric|forge|neoforge|bukkit)-[0-9]+\.[0-9]+(\.[0-9]+)?$";
    private const string RelativePath = @"^(?![\\/])(?!.*(?:^|[\\/])\.\.(?:[\\/]|$))(?=.*\S)[^:\u0000-\u001f]+$";

    public static SuitePlan Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new() { AllowDuplicateProperties = false, MaxDepth = 8 });
            var root = doc.RootElement;
            CheckFields(root, "$", "version", "name", "tasks");
            if (!root.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out int number) || number != 1)
                throw new InvalidDataException("version 必须为整数 1");
            string name = Required(root, "name", "$");
            if (!root.TryGetProperty("tasks", out var tasks) || tasks.ValueKind != JsonValueKind.Array ||
                tasks.GetArrayLength() is < 1 or > MaxTasks)
                throw new InvalidDataException($"tasks 必须是包含 1 到 {MaxTasks} 个任务的数组");

            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var parsed = new List<SuiteTask>();
            foreach (var task in tasks.EnumerateArray())
            {
                string at = $"tasks[{parsed.Count}]";
                string id = Required(task, "id", at);
                if (!Matches(id, TaskId)) throw new InvalidDataException($"{at}.id 格式无效");
                if (!ids.Add(id)) throw new InvalidDataException($"{at}.id 重复，{id}");
                parsed.Add(ReadTask(task, id, $"{at} ({id})"));
            }
            return new(number, name, parsed.AsReadOnly());
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"测试计划 JSON 无效，{e.Message}", e);
        }
    }

    private static SuiteTask ReadTask(JsonElement task, string id, string at)
    {
        string kind = Required(task, "kind", at);
        string[]? Selection(string key, string? pattern = null)
        {
            if (!task.TryGetProperty(key, out var array)) return null;
            if (array.ValueKind != JsonValueKind.Array || key != "changedPaths" && array.GetArrayLength() == 0)
                throw new InvalidDataException($"{at}.{key} 需要字符串数组，只有 changedPaths 可以为空数组");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var items = new List<string>();
            foreach (var item in array.EnumerateArray())
            {
                var text = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                if (string.IsNullOrWhiteSpace(text) || pattern != null && !Matches(text, pattern))
                    throw new InvalidDataException($"{at}.{key}[{items.Count}] 格式无效");
                if (!seen.Add(text)) throw new InvalidDataException($"{at}.{key}[{items.Count}] 重复，{text}");
                items.Add(text);
            }
            return items.ToArray();
        }

        switch (kind)
        {
            case "check":
                CheckFields(task, at, "id", "kind", "mode", "cases", "changedPaths");
                string mode = Required(task, "mode", at);
                var cases = Selection("cases");
                var paths = Selection("changedPaths", RelativePath);
                if (paths != null && (mode != "fast" || cases != null))
                    throw new InvalidDataException($"{at}.changedPaths 仅用于 fast，不能与 cases 同时指定");
                try { Reports.Plan(mode, cases ?? [], paths); }
                catch (ArgumentException e) { throw new InvalidDataException($"{at} {e.Message}", e); }
                return new(id, kind, mode, cases, paths);
            case "compat":
            case "matrix":
                CheckFields(task, at, "id", "kind", "ids");
                return new(id, kind, Ids: Selection("ids", kind == "matrix" ? MatrixId : CompatId));
            case "inspect":
                CheckFields(task, at, "id", "kind", "targets");
                return new(id, kind, Targets: Selection("targets", Target));
            default:
                throw new InvalidDataException($"{at}.kind 必须为 check、compat、matrix 或 inspect");
        }
    }

    private static bool Matches(string value, string pattern) =>
        !value.EndsWith('\n') && Regex.IsMatch(value, pattern);

    private static string Required(JsonElement obj, string key, string at)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(key, out var value) ||
            value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new InvalidDataException($"{at}.{key} 必须为非空字符串");
        return value.GetString()!;
    }

    private static void CheckFields(JsonElement obj, string at, params string[] fields)
    {
        if (obj.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"{at} 必须为 JSON 对象");
        foreach (var field in obj.EnumerateObject())
            if (!fields.Contains(field.Name)) throw new InvalidDataException($"{at} 不支持字段 {field.Name}");
    }

    public static string Template => """
        {
          "version": 1,
          "name": "ChatImage 启动回归",
          "tasks": [
            { "id": "smoke", "kind": "check", "mode": "fast", "cases": ["boot"] }
          ]
        }
        """;

    public static string Schema => $$$"""
        {
          "$schema": "https://json-schema.org/draft/2020-12/schema",
          "title": "ChatImage Test Runner 测试计划 v1",
          "type": "object",
          "additionalProperties": false,
          "required": ["version", "name", "tasks"],
          "properties": {
            "version": { "type": "integer", "const": 1 },
            "name": { "type": "string", "pattern": "\\S" },
            "tasks": {
              "type": "array", "minItems": 1, "maxItems": {{{MaxTasks}}},
              "items": {
                "oneOf": [
                  {
                    "type": "object", "additionalProperties": false, "required": ["id", "kind", "mode"],
                    "properties": {
                      "id": { "$ref": "#/$defs/id" },
                      "kind": { "const": "check" },
                      "mode": { "enum": ["fast", "full", "release"] },
                      "cases": {
                        "description": "指定用例后自动补齐前置项。省略时按模式选例。",
                        "type": "array", "minItems": 1, "uniqueItems": true,
                        "items": { "enum": {{{JsonSerializer.Serialize(Reports.Plan("full", []).Cases)}}} }
                      },
                      "changedPaths": {
                        "description": "仅 fast 模式，列出仓库相对路径。空数组表示没有变更。",
                        "type": "array", "uniqueItems": true,
                        "items": { "type": "string", "pattern": {{{JsonSerializer.Serialize(RelativePath)}}} }
                      }
                    },
                    "if": { "required": ["changedPaths"] },
                    "then": { "properties": { "mode": { "const": "fast" } }, "not": { "required": ["cases"] } }
                  },
                  {
                    "type": "object", "additionalProperties": false, "required": ["id", "kind"],
                    "properties": {
                      "id": { "$ref": "#/$defs/id" },
                      "kind": { "const": "compat" },
                      "ids": {
                        "description": "兼容计划中的专服编号。省略时选择全表。",
                        "type": "array", "minItems": 1, "uniqueItems": true,
                        "items": { "type": "string", "pattern": {{{JsonSerializer.Serialize(CompatId)}}} }
                      }
                    }
                  },
                  {
                    "type": "object", "additionalProperties": false, "required": ["id", "kind"],
                    "properties": {
                      "id": { "$ref": "#/$defs/id" },
                      "kind": { "const": "matrix" },
                      "ids": {
                        "description": "可选择 CSV 行或精确分项，联机自动补专服。省略时展开全表。",
                        "type": "array", "minItems": 1, "uniqueItems": true,
                        "items": { "type": "string", "pattern": {{{JsonSerializer.Serialize(MatrixId)}}} }
                      }
                    }
                  },
                  {
                    "type": "object", "additionalProperties": false, "required": ["id", "kind"],
                    "properties": {
                      "id": { "$ref": "#/$defs/id" },
                      "kind": { "const": "inspect" },
                      "targets": {
                        "description": "发行清单中的打包目标。省略时校验全部目标。",
                        "type": "array", "minItems": 1, "uniqueItems": true,
                        "items": { "type": "string", "pattern": {{{JsonSerializer.Serialize(Target)}}} }
                      }
                    }
                  }
                ]
              }
            }
          },
          "$defs": {
            "id": {
              "description": "计划内唯一的任务编号，忽略大小写。",
              "type": "string", "pattern": {{{JsonSerializer.Serialize(TaskId)}}}
            }
          }
        }
        """;
}
