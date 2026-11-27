using System.Text.Json;
using FlowableWrapper.Domain.ElasticSearch;
using FlowableWrapper.Domain.Abstractions;
using System.Xml;
using System.Xml.Linq;
using System.Text.RegularExpressions;
using FlowableWrapper.Application.Dtos;

namespace FlowableWrapper.Application.Services;

/// <summary>无副作用的发布预检。节点配置随 BPMN 资源进入 Flowable，数据库只保留投射。</summary>
public static class WorkflowArtifactCompiler
{
    public static readonly XNamespace Bpmn = "http://www.omg.org/spec/BPMN/20100524/MODEL";
    public static readonly XNamespace Configuration = "urn:process-center:configuration:2";
    internal static readonly XNamespace Flowable = "http://flowable.org/bpmn";
    private static readonly Regex VariableExpression = new(@"^\$\{\s*([A-Za-z_]\w*)\s*\}$");
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public static XDocument Parse(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 8 * 1024 * 1024
        });
        return XDocument.Load(reader);
    }

    public static string? ReadEmbeddedConfiguration(XDocument document)
        => document.Root?.Element(Bpmn + "process")?.Element(Bpmn + "extensionElements")
            ?.Element(Configuration + "nodeConfigurations")?.Value;

    public static WorkflowArtifactResult Compile(WorkflowArtifactRequest request)
    {
        var result = new WorkflowArtifactResult();
        void Issue(string code, string id, string field, string message, string severity = "error")
            => result.Issues.Add(new() { Code = code, ElementId = id, Field = field, Message = message, Severity = severity });
        XDocument doc;
        try { doc = Parse(request.BpmnXml); }
        catch (Exception ex) when (ex is XmlException or ArgumentException)
        {
            Issue("INVALID_XML", "", "bpmnXml", "BPMN XML 无法解析：" + ex.Message);
            return result;
        }
        var processes = doc.Root?.Elements(Bpmn + "process").ToList() ?? new();
        if (processes.Count != 1)
        {
            Issue("PROCESS_REQUIRED", "", "process", "每次发布必须包含且仅包含一个流程定义。");
            return result;
        }
        var process = processes[0];
        result.ProcessDefinitionKey = (string?)process.Attribute("id") ?? "";
        result.ProcessDefinitionName = (string?)process.Attribute("name") ?? "";
        if (string.IsNullOrWhiteSpace(result.ProcessDefinitionKey)) Issue("PROCESS_KEY_REQUIRED", "", "id", "流程标识不能为空。");
        if ((string?)process.Attribute("isExecutable") != "true") Issue("NOT_EXECUTABLE", result.ProcessDefinitionKey, "isExecutable", "流程必须设置 isExecutable=true。");

        var elements = doc.Descendants().Where(x => x.Attribute("id") != null).ToList();
        foreach (var group in elements.GroupBy(x => (string)x.Attribute("id")!, StringComparer.Ordinal))
            if (group.Count() > 1) Issue("DUPLICATE_ID", group.Key, "id", "BPMN 元素标识重复。");
        var nodes = process.Descendants().Where(x => x.Name.Namespace == Bpmn && x.Attribute("id") != null)
            .GroupBy(x => (string)x.Attribute("id")!).ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
        foreach (var scope in process.DescendantsAndSelf().Where(x => x == process || x.Name == Bpmn + "subProcess"))
        {
            var id = (string?)scope.Attribute("id") ?? "";
            if ((string?)scope.Attribute("triggeredByEvent") == "true") continue;
            if (!scope.Elements(Bpmn + "startEvent").Any()) Issue("START_REQUIRED", id, "startEvent", "流程或子流程缺少开始事件。");
            if (!scope.Elements(Bpmn + "endEvent").Any()) Issue("END_REQUIRED", id, "endEvent", "流程或子流程缺少结束事件。");
        }
        foreach (var flow in process.Descendants(Bpmn + "sequenceFlow"))
        {
            var id = (string?)flow.Attribute("id") ?? "";
            foreach (var reference in new[] { "sourceRef", "targetRef" })
                if (!nodes.TryGetValue((string?)flow.Attribute(reference) ?? "", out var target) || target.Parent != flow.Parent)
                    Issue("INVALID_FLOW_REFERENCE", id, reference, "连线引用的节点不存在或不在同一个子流程内。");
        }
        foreach (var gateway in process.Descendants(Bpmn + "exclusiveGateway"))
        {
            var id = (string?)gateway.Attribute("id") ?? "";
            var outgoing = gateway.Parent!.Elements(Bpmn + "sequenceFlow").Where(x => (string?)x.Attribute("sourceRef") == id).ToList();
            if (outgoing.Count > 1)
            {
                var seenConditions = new HashSet<string>(StringComparer.Ordinal);
                foreach (var flow in outgoing)
                {
                    var flowId = (string?)flow.Attribute("id") ?? "";
                    var isDefault = (string?)gateway.Attribute("default") == (string?)flow.Attribute("id");
                    var expr = flow.Element(Bpmn + "conditionExpression")?.Value;
                    if (!isDefault && string.IsNullOrWhiteSpace(expr))
                    {
                        Issue("BRANCH_CONDITION_REQUIRED", flowId, "conditionExpression", "排他分支必须有条件，或被设为默认分支。");
                    }
                    else if (!isDefault && !string.IsNullOrWhiteSpace(expr))
                    {
                        var normalized = Regex.Replace(expr.Trim(), @"\s+", "");
                        if (!seenConditions.Add(normalized))
                            Issue("DUPLICATE_BRANCH_CONDITION", flowId, "conditionExpression",
                                $"同一排他网关存在重复的分支条件 {expr.Trim()}，请修改其中一条分支的条件值（如改为 false）或将其设为默认分支。");
                    }
                }
            }
        }

        var configJson = request.NodeConfigJson ?? ReadEmbeddedConfiguration(doc) ?? "[]";
        var tasks = process.Descendants().Where(x => x.Attribute("id") != null && IsAssignmentNode(x)).ToList();
        var startup = FindStarter(process);
        try
        {
            var policies = ReadPolicies(configJson);
            var taskIds = tasks.Select(x => (string)x.Attribute("id")!).ToHashSet(StringComparer.Ordinal);
            foreach (var policy in policies)
            {
                var id = policy.TaskDefinitionKey;
                if (!taskIds.Contains(id)) Issue("UNKNOWN_TASK", id, "taskDefinitionKey", "节点配置没有对应的 BPMN 人工节点。");
                if (policy.RejectTo is { } targets)
                    foreach (var target in targets)
                    {
                        var sourceTask = tasks.FirstOrDefault(task => (string?)task.Attribute("id") == id);
                        var targetTask = tasks.FirstOrDefault(task => (string?)task.Attribute("id") == target);
                        if (targetTask == null || targetTask.Name != Bpmn + "userTask" || target == id || targetTask.Parent != sourceTask?.Parent)
                            Issue("INVALID_REJECT_TARGET", id, "rejectTo", "驳回目标须为同一流程范围内的另一个人工节点。");
                    }
            }
            using var json = JsonDocument.Parse(configJson);
            result.NodeConfigJson = JsonSerializer.Serialize(json.RootElement, Json).Replace("\r\n", "\n");
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            Issue("INVALID_CONFIGURATION", "", "nodeConfigJson", ex.Message);
            return result;
        }

        foreach (var task in tasks.Where(task => task.Name == Bpmn + "userTask"))
        {
            var id = (string)task.Attribute("id")!;
            var loop = task.Element(Bpmn + "multiInstanceLoopCharacteristics");
            var missingAssignment = new[] { "assignee", "candidateUsers", "candidateGroups" }
                .All(name => string.IsNullOrWhiteSpace((string?)task.Attribute(Flowable + name)));
            var key = System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id)))[..16];
            if (loop != null && string.IsNullOrWhiteSpace((string?)loop.Attribute(Flowable + "collection"))
                && loop.Element(Bpmn + "loopDataInputRef") == null && loop.Element(Bpmn + "loopCardinality") == null)
            {
                if (!missingAssignment)
                    Issue("COLLECTION_REQUIRED", id, "collection", "多人节点需要集合或循环次数。");
                else
                {
                    var item = "person_" + key;
                    loop.SetAttributeValue(Flowable + "collection", "${assignees_" + key + "}");
                    loop.SetAttributeValue(Flowable + "elementVariable", item);
                    task.SetAttributeValue(Flowable + "assignee", "${" + item + ".asText()}");
                }
            }
            if (loop == null && missingAssignment)
                task.SetAttributeValue(Flowable + "assignee", id == startup ? "${starterAssignee}" : "${assignee_" + key + "}");
        }
        foreach (var group in tasks.Select(task => (Task: task, Binding: ReadAssignment(task)))
                     .Where(item => item.Binding != null).GroupBy(item => item.Binding!.VariableName, StringComparer.Ordinal))
            if (group.Count() > 1)
                foreach (var item in group)
                    Issue("SHARED_ASSIGNEE_VARIABLE", item.Binding!.NodeId, "assignee", "每个节点需要独立的办理人员变量。");

        var extensions = process.Element(Bpmn + "extensionElements");
        if (extensions == null)
        {
            extensions = new XElement(Bpmn + "extensionElements");
            var documentation = process.Elements(Bpmn + "documentation").LastOrDefault();
            if (documentation != null) documentation.AddAfterSelf(extensions);
            else process.AddFirst(extensions);
        }
        extensions.Elements(Configuration + "nodeConfigurations").Remove();
        extensions.Add(new XElement(Configuration + "nodeConfigurations", result.NodeConfigJson));
        doc.Root!.SetAttributeValue(XNamespace.Xmlns + "pc", Configuration.NamespaceName);
        result.BpmnXml = doc.ToString();
        return result;
    }

    private static List<WorkflowNodePolicy> ReadPolicies(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException("节点策略须为数组。");
        var result = new List<WorkflowNodePolicy>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var fields = new HashSet<string>(StringComparer.Ordinal)
        {
            "taskDefinitionKey", "restrictToRecommended", "canReassign", "rejectTo", "pageCode", "callbackUrl", "inputHints"
        };
        foreach (var row in document.RootElement.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || row.EnumerateObject().Any(property => !fields.Contains(property.Name)))
                throw new JsonException("节点策略包含未知字段。人员绑定、节点名称和流程分支由 BPMN 定义。");
            var policy = row.Deserialize<WorkflowNodePolicy>(Json)!;
            if (string.IsNullOrWhiteSpace(policy.TaskDefinitionKey) || !ids.Add(policy.TaskDefinitionKey))
                throw new JsonException("节点策略须使用唯一的 taskDefinitionKey。");
            if (policy.RejectTo?.Any(string.IsNullOrWhiteSpace) == true || policy.RejectTo?.Distinct().Count() < policy.RejectTo?.Count)
                throw new JsonException("驳回目标须为唯一、非空的节点 ID。");
            if (policy.InputHints?.Any(hint => hint == null || string.IsNullOrWhiteSpace(hint.Name) || hint.Stage is not ("start" or "complete")) == true)
                throw new JsonException("联调提示需要变量名和 start / complete 阶段。");
            policy.CallbackUrlSpecified = row.TryGetProperty("callbackUrl", out _);
            result.Add(policy);
        }
        return result;
    }

    internal static Dictionary<string, NodeSemanticInfo> ReadNodeMap(XDocument document)
    {
        var process = document.Root!.Element(Bpmn + "process")!;
        var policies = ReadPolicies(ReadEmbeddedConfiguration(document) ?? "[]").ToDictionary(x => x.TaskDefinitionKey, StringComparer.Ordinal);
        var tasks = process.Descendants().Where(x => x.Attribute("id") != null && IsAssignmentNode(x))
            .ToDictionary(x => (string)x.Attribute("id")!, StringComparer.Ordinal);
        var starter = FindStarter(process);
        return tasks.ToDictionary(pair => pair.Key, pair =>
        {
            var (id, task) = pair;
            policies.TryGetValue(id, out var policy);
            var assignment = ReadAssignment(task);
            if (assignment != null) assignment.RestrictToRecommended = policy?.RestrictToRecommended == true;
            var options = (policy?.RejectTo ?? new()).Select(target => new RejectOption
            {
                RejectCode = target,
                Label = "退回" + ((string?)tasks[target].Attribute("name") ?? target)
            }).ToList();
            return new NodeSemanticInfo
            {
                TaskDefinitionKey = id, NodeSemantic = id, PageCode = policy?.PageCode,
                IsStarterNode = id == starter, RoleKey = id, AssigneeMode = assignment?.Mode,
                Assignment = assignment, RestrictToRecommended = policy?.RestrictToRecommended == true,
                CanReassign = policy?.CanReassign == true, CanReject = options.Count > 0, RejectOptions = options,
                CallbackUrlSpecified = policy?.CallbackUrlSpecified == true, CallbackUrl = policy?.CallbackUrl
            };
        }, StringComparer.Ordinal);
    }

    internal static bool IsAssignmentNode(XElement node) => node.Name == Bpmn + "userTask"
        || node.Name == Bpmn + "subProcess" && node.Element(Bpmn + "multiInstanceLoopCharacteristics") != null;

    private static string? FindStarter(XElement process)
    {
        var entries = process.Elements(Bpmn + "startEvent").ToList();
        if (entries.Count != 1) return null;
        var outgoing = process.Elements(Bpmn + "sequenceFlow")
            .Where(flow => (string?)flow.Attribute("sourceRef") == (string?)entries[0].Attribute("id")).ToList();
        if (outgoing.Count != 1 || outgoing[0].Element(Bpmn + "conditionExpression") != null) return null;
        var target = (string?)outgoing[0].Attribute("targetRef");
        return process.Elements(Bpmn + "userTask").Any(task => (string?)task.Attribute("id") == target) ? target : null;
    }

    internal static WorkflowAssignmentBinding? ReadAssignment(XElement task)
    {
        var id = (string?)task.Attribute("id");
        var loop = task.Element(Bpmn + "multiInstanceLoopCharacteristics");
        var expression = loop == null
            ? (string?)task.Attribute(Flowable + "assignee")
            : (string?)loop.Attribute(Flowable + "collection") ?? loop.Element(Bpmn + "loopDataInputRef")?.Value;
        var match = VariableExpression.Match(expression ?? "");
        var variable = match.Success ? match.Groups[1].Value : loop != null && Regex.IsMatch(expression ?? "", @"^[A-Za-z_]\w*$") ? expression : null;
        if (id == null || variable == null || variable == "starterAssignee") return null;
        return new WorkflowAssignmentBinding
        {
            NodeId = id, Label = (string?)task.Attribute("name") ?? id,
            VariableName = variable, Mode = loop == null ? "single" : "multiple"
        };
    }
}
