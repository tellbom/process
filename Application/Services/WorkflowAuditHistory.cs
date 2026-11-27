using System.Text.Json;
using FlowableWrapper.Application.Dtos;
using FlowableWrapper.Configuration;
using FlowableWrapper.Domain.ElasticSearch;
using FlowableWrapper.Domain.Flowable;
using FlowableWrapper.Domain.Reliability;
using FlowableWrapper.Domain.Services;
using Microsoft.Extensions.Options;

namespace FlowableWrapper.Application.Services;

public sealed class WorkflowAuditHistory
{
    private readonly IFlowableHistoryService _history;
    private readonly IElasticSearchService _es;
    private readonly IWorkflowReliabilityStore _store;
    private readonly WorkflowDisplayNames _names;
    private readonly bool _dm8Enabled;
    private readonly ILogger<WorkflowAuditHistory> _logger;

    public WorkflowAuditHistory(
        IFlowableHistoryService history,
        IElasticSearchService es,
        IWorkflowReliabilityStore store,
        WorkflowDisplayNames names,
        IOptions<Dm8Options> dm8Options,
        ILogger<WorkflowAuditHistory> logger)
    {
        _history = history;
        _es = es;
        _store = store;
        _names = names;
        _dm8Enabled = dm8Options.Value.Enabled;
        _logger = logger;
    }

    internal async Task<(List<ProcessAuditRecord> Records, List<FlowableHistoricTask> Tasks, IReadOnlyDictionary<string, string> UserNames)> ReadAsync(
        ProcessMetadataDocument metadata)
    {
        var query = new FlowableHistoricTaskQuery { ProcessInstanceId = metadata.ProcessInstanceId };
        var historyTask = _history.QueryHistoricTasksAsync(query);
        var auditTask = ReadProjectionAsync(metadata);
        var actionTask = ReadDurableActionsAsync(metadata.ProcessInstanceId);

        await Task.WhenAll(historyTask, auditTask, actionTask);
        var history = historyTask.Result;
        var records = Merge(metadata, history, auditTask.Result, actionTask.Result);
        var missingNames = records.Where(record => string.IsNullOrWhiteSpace(record.OperatorName));
        var names = await _names.ResolveAsync(missingNames.Select(record => record.OperatorId)
            .Concat(records.SelectMany(record => record.SlotSelections?
                .SelectMany(selection => selection.Users ?? new List<string>()) ?? Enumerable.Empty<string>()))
            .Concat(records.SelectMany(record => record.RecommendedUsersSnapshot?.Values
                .SelectMany(users => users) ?? Enumerable.Empty<string>())));
        foreach (var record in missingNames)
            record.OperatorName = WorkflowDisplayNames.Get(record.OperatorId, names, metadata);

        return (records, history.Where(task => task.EndTime.HasValue).ToList(), names);
    }

    internal static List<ProcessAuditRecord> Merge(
        ProcessMetadataDocument metadata,
        IReadOnlyList<FlowableHistoricTask> history,
        IReadOnlyList<ProcessAuditRecord> projection,
        IReadOnlyList<WorkflowTaskAction> actions)
    {
        var tasks = history.GroupBy(task => task.Id).ToDictionary(group => group.Key, group => group.First());
        var actionsByTask = actions.ToLookup(action => (action.TaskId, ActionName(action.ActionType)));
        var records = new List<ProcessAuditRecord>();
        var projectedActions = new HashSet<(string TaskId, string Action)>();

        foreach (var record in projection.OrderByDescending(record => record.OperatedAt))
        {
            if (!string.Equals(record.ProcessInstanceId, metadata.ProcessInstanceId, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(record.TaskId)
                || !tasks.TryGetValue(record.TaskId, out var task)
                || !ConfirmedByFlowable(record.Action, task))
                continue;

            var key = (record.TaskId, record.Action);
            var durable = actionsByTask[key].FirstOrDefault();
            if (!projectedActions.Add(key) && record.Action != "reassign")
                continue;
            ApplyEngineData(record, task, durable);
            records.Add(record);
        }

        foreach (var action in actions)
        {
            var actionName = ActionName(action.ActionType);
            if (action.TaskId == null || !tasks.TryGetValue(action.TaskId, out var task)
                || !ConfirmedByFlowable(actionName, task)
                || (actionName != "approve" && action.ResultState != "applied")
                || !projectedActions.Add((action.TaskId, actionName)))
                continue;

            var record = FromDurableAction(metadata, action, actionName, task);
            ApplyEngineData(record, task, action);
            records.Add(record);
        }

        return records.OrderBy(record => record.OperatedAt)
            .ThenBy(record => tasks[record.TaskId].StartTime)
            .ThenBy(record => record.Action == "reassign" ? 0 : 1)
            .ThenBy(record => record.Id, StringComparer.Ordinal)
            .ToList();
    }

    private async Task<IReadOnlyList<ProcessAuditRecord>> ReadProjectionAsync(ProcessMetadataDocument metadata)
    {
        try
        {
            return await _es.QueryAuditRecordsByBusinessIdAsync(metadata.BusinessId, metadata.ProcessInstanceId);
        }
        catch (Exception ex) when (_dm8Enabled)
        {
            _logger.LogWarning(ex, "ES 审签投影暂不可用，使用 DM8 审签明细。ProcessInstanceId={Id}", metadata.ProcessInstanceId);
            return Array.Empty<ProcessAuditRecord>();
        }
    }

    private async Task<IReadOnlyList<WorkflowTaskAction>> ReadDurableActionsAsync(string processInstanceId)
    {
        if (!_dm8Enabled) return Array.Empty<WorkflowTaskAction>();
        try
        {
            return await _store.GetProcessTaskActionsAsync(processInstanceId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "DM8 审签明细暂不可用。ProcessInstanceId={Id}", processInstanceId);
            return Array.Empty<WorkflowTaskAction>();
        }
    }

    private static bool ConfirmedByFlowable(string action, FlowableHistoricTask task) => action switch
    {
        "approve" => task.EndTime.HasValue &&
            (string.IsNullOrWhiteSpace(task.DeleteReason) || task.DeleteReason == "completed"),
        "reject" => task.EndTime.HasValue,
        "reassign" => true,
        _ => false
    };

    private static string ActionName(string actionType) => actionType == "complete" ? "approve" : actionType;

    private static void ApplyEngineData(ProcessAuditRecord record, FlowableHistoricTask task, WorkflowTaskAction? action)
    {
        record.TaskDefinitionKey = task.TaskDefinitionKey;
        if (record.Action == "reassign")
        {
            // A transfer belongs to the lifetime of this task even if projection clocks differ.
            if (record.OperatedAt < task.StartTime) record.OperatedAt = task.StartTime;
            if (task.EndTime.HasValue && record.OperatedAt > task.EndTime.Value)
                record.OperatedAt = task.EndTime.Value;
        }
        else if (task.EndTime.HasValue)
        {
            record.OperatedAt = task.EndTime.Value;
        }

        const string movePrefix = "Change activity to ";
        if (record.Action == "reject" && string.IsNullOrWhiteSpace(record.RejectTargetNodeKey)
            && task.DeleteReason?.StartsWith(movePrefix, StringComparison.Ordinal) == true)
        {
            record.RejectTargetNodeKey = task.DeleteReason[movePrefix.Length..];
        }

        record.NodeName = FirstValue(task.Name, record.NodeName, action?.NodeName, record.NodeSemantic, task.TaskDefinitionKey);
        if (record.Action == "approve" && !string.IsNullOrWhiteSpace(task.Assignee)
            && !string.Equals(record.OperatorId, task.Assignee, StringComparison.OrdinalIgnoreCase))
        {
            record.OperatorId = task.Assignee;
            record.OperatorName = null;
        }
        if (string.IsNullOrWhiteSpace(record.OperatorName)
            && string.Equals(record.OperatorId, action?.OperatorId, StringComparison.OrdinalIgnoreCase))
            record.OperatorName = action?.OperatorName;
    }

    private static ProcessAuditRecord FromDurableAction(
        ProcessMetadataDocument metadata, WorkflowTaskAction action, string actionName, FlowableHistoricTask task)
    {
        var request = actionName == "reassign" || string.IsNullOrWhiteSpace(action.RequestJson)
            ? null
            : JsonSerializer.Deserialize<CompleteTaskRequest>(action.RequestJson);
        var transfer = actionName == "reassign" && !string.IsNullOrWhiteSpace(action.RequestJson)
            ? JsonSerializer.Deserialize<ReassignTaskRequest>(action.RequestJson)
            : null;

        return new ProcessAuditRecord
        {
            Id = action.ActionId,
            ProcessInstanceId = metadata.ProcessInstanceId,
            BusinessId = metadata.BusinessId,
            BusinessType = metadata.BusinessType,
            TaskId = task.Id,
            TaskDefinitionKey = task.TaskDefinitionKey,
            Action = actionName,
            OperatorId = action.OperatorId,
            OperatorName = action.OperatorName,
            NodeName = action.NodeName,
            Comment = request?.Comment ?? transfer?.Reason,
            RejectReason = request?.RejectReason,
            RejectCode = request?.RejectCode,
            OperatedAt = actionName == "reassign" ? action.UpdatedAt : task.EndTime ?? action.UpdatedAt,
            SlotSelections = request?.NextAssignees?.Select(selection => new SlotSelectionRecord
            {
                SlotKey = selection.Key,
                Users = selection.Value
            }).ToList() ?? new List<SlotSelectionRecord>()
        };
    }

    internal static string? FirstValue(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}
