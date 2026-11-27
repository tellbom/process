using System.Text.Json;
using System.Xml.Linq;
using System.Text.RegularExpressions;
using FlowableWrapper.Application.Dtos;
using FlowableWrapper.Domain.Abstractions;
using FlowableWrapper.Domain.ElasticSearch;
using FlowableWrapper.Domain.Flowable;
using FlowableWrapper.Infrastructure.Caching;

namespace FlowableWrapper.Application.Services;

public sealed class WorkflowNextStepAppService
{
    private readonly IFlowableRepositoryService _repository;
    private readonly IFlowableRuntimeService _runtime;
    private readonly WorkflowDefinitionCache? _definitionCache;

    public WorkflowNextStepAppService(
        IFlowableRepositoryService repository,
        IFlowableRuntimeService runtime,
        WorkflowDefinitionCache? definitionCache = null)
        => (_repository, _runtime, _definitionCache) = (repository, runtime, definitionCache);

    internal async Task<(WorkflowNextStepDto Preview, Dictionary<string, NodeSemanticInfo> Nodes)> ResolveAsync(
        FlowableTask task, Dictionary<string, object>? changes, Dictionary<string, List<string>> candidates)
    {
        XDocument document;
        Dictionary<string, NodeSemanticInfo> nodes;
        if (_definitionCache != null)
        {
            var cached = await _definitionCache.GetOrLoadBpmnAsync(
                task.ProcessDefinitionId,
                () => _repository.GetBpmnXmlByDefinitionIdAsync(task.ProcessDefinitionId));
            document = cached.Document;
            nodes = WorkflowDefinitionCache.CopyNodeMap(cached.NodeMap);
        }
        else
        {
            var xml = await _repository.GetBpmnXmlByDefinitionIdAsync(task.ProcessDefinitionId);
            document = WorkflowArtifactCompiler.Parse(xml);
            nodes = WorkflowArtifactCompiler.ReadNodeMap(document);
        }
        CheckBusinessVariables(changes, nodes);
        var taskElement = document.Descendants(WorkflowArtifactCompiler.Bpmn + "userTask")
            .FirstOrDefault(node => (string?)node.Attribute("id") == task.TaskDefinitionKey);
        var multi = taskElement?.Element(WorkflowArtifactCompiler.Bpmn + "multiInstanceLoopCharacteristics");
        bool? leavesMultiInstance = true;
        if (multi != null)
        {
            var condition = Regex.Replace(multi.Element(WorkflowArtifactCompiler.Bpmn + "completionCondition")?.Value ?? "", @"\s+", "");
            var progress = string.IsNullOrEmpty(task.ExecutionId) ? null : await _runtime.GetMultiInstanceProgressAsync(task.ExecutionId);
            leavesMultiInstance = condition switch
            {
                "${nrOfCompletedInstances>=1}" => true,
                "" or "${nrOfCompletedInstances==nrOfInstances}" when progress.HasValue =>
                    progress.Value.Completed + 1 >= progress.Value.Total,
                _ => null
            };
            if (leavesMultiInstance == false)
                return (new() { Resolved = true, Message = "当前办理后继续等待本节点其余人员。" }, nodes);
        }
        var variables = new Dictionary<string, object>(await _runtime.GetProcessVariablesAsync(task.ProcessInstanceId), StringComparer.Ordinal);
        foreach (var entry in changes ?? new()) variables[entry.Key] = entry.Value;
        variables["isApproved"] = true;
        var preview = WorkflowNextStepResolver.Resolve(document, task.TaskDefinitionKey, variables);
        if (!leavesMultiInstance.HasValue) preview.RequiresPresetAssignees = true;
        foreach (var target in preview.NextNodes)
        {
            if (!nodes.TryGetValue(target.Id, out var node) || node.Assignment == null) continue;
            var binding = node.Assignment;
            var defaults = variables.TryGetValue(binding.VariableName, out var value) ? ReadUsers(value) : new();
            preview.Assignments.Add(new()
            {
                NodeId = binding.NodeId, Label = binding.Label, Mode = binding.Mode,
                RestrictToRecommended = binding.RestrictToRecommended,
                DefaultUsers = defaults, Candidates = candidates.TryGetValue(binding.NodeId, out var users) ? users : new()
            });
        }
        if (preview.Assignments.Count > 1 && !preview.HasParallelSplit)
        {
            preview.Resolved = false;
            preview.Message = "多节点选人需要 BPMN 中明确的并行分流。";
            preview.Assignments.Clear();
            return (preview, nodes);
        }
        if (preview.RequiresPresetAssignees)
            preview.Message = "Flowable 将确认会签或并行汇合是否完成。后续人员使用发起时的预置。";
        return (preview, nodes);
    }

    internal static void CheckBusinessVariables(Dictionary<string, object>? input, Dictionary<string, NodeSemanticInfo> nodes)
    {
        var reserved = nodes.Values.Where(n => n.Assignment != null).Select(n => n.Assignment!.VariableName)
            .Concat(new[] { "starterAssignee", "businessId", "processDefinitionKey", "frameworkCallbackUrl",
                "isApproved", "approvedBy", "approvedTime", "approvalComment" }).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var forbidden = input?.Keys.FirstOrDefault(reserved.Contains);
        if (forbidden != null)
            throw new BusinessException($"变量 [{forbidden}] 由流程中心写入，请使用节点人员配置。", "RESERVED_WORKFLOW_VARIABLE");
    }

    internal static List<string> ValidateUsers(
        string label, IEnumerable<string>? users, IEnumerable<string> candidates, bool restricted, bool multiple, bool required)
    {
        if (users?.Any(string.IsNullOrWhiteSpace) == true)
            throw new BusinessException($"[{label}] 含无效工号。", "INVALID_ASSIGNEE");
        var selected = users?.Select(user => user.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? new();
        if (selected.Count == 0 && required)
            throw new BusinessException($"请选择 [{label}] 的办理人。", "ASSIGNEE_REQUIRED");
        if (!multiple && selected.Count > 1)
            throw new BusinessException($"[{label}] 只允许一名办理人。", "ASSIGNEE_SINGLE");
        if (restricted && selected.Any(user => !candidates.Contains(user, StringComparer.OrdinalIgnoreCase)))
            throw new BusinessException($"[{label}] 的办理人必须在发起时提供的候选名单内。", "ASSIGNEE_OUT_OF_RECOMMENDED_RANGE");
        return selected;
    }

    private static List<string> ReadUsers(object value) => value switch
    {
        string user when !string.IsNullOrWhiteSpace(user) => new() { user },
        IEnumerable<string> users => users.ToList(),
        JsonElement json when json.ValueKind == JsonValueKind.Array => json.EnumerateArray()
            .Where(entry => entry.ValueKind == JsonValueKind.String).Select(entry => entry.GetString()!).ToList(),
        _ => new()
    };
}
