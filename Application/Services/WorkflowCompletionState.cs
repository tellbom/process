using FlowableWrapper.Configuration;
using FlowableWrapper.Domain.ElasticSearch;
using FlowableWrapper.Domain.Flowable;
using FlowableWrapper.Domain.Reliability;
using Microsoft.Extensions.Options;

namespace FlowableWrapper.Application.Services;

public sealed class WorkflowCompletionState
{
    private readonly IFlowableHistoryService _history;
    private readonly IWorkflowReliabilityStore _store;
    private readonly bool _dm8Enabled;
    private readonly ILogger<WorkflowCompletionState> _logger;

    public WorkflowCompletionState(IFlowableHistoryService history, IWorkflowReliabilityStore store,
        IOptions<Dm8Options> options, ILogger<WorkflowCompletionState> logger)
    {
        _history = history;
        _store = store;
        _dm8Enabled = options.Value.Enabled;
        _logger = logger;
    }

    public async Task SynchronizeAsync(ProcessMetadataDocument metadata)
    {
        var instanceId = metadata.ProcessInstanceId;
        if (string.IsNullOrWhiteSpace(instanceId) || metadata.Status is not ("running" or "reconcile_required"))
            return;

        try
        {
            var completedAt = await _history.GetProcessCompletedAtAsync(instanceId);
            if (!completedAt.HasValue) return;

            if (_dm8Enabled && !await _store.TryMarkProcessCompletedAsync(instanceId, completedAt.Value))
            {
                // A callback or another request may have updated this exact round.
                var current = await _store.GetBusinessByProcessInstanceAsync(instanceId);
                if (current?.FlowState != "completed") return;
                completedAt = current.CompletedAt ?? completedAt;
            }

            // Legacy callbacks still own ES-only persistence. Use Flowable to correct the query response.
            metadata.Status = "completed";
            metadata.CompletedTime = completedAt;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not synchronize Flowable completion. ProcessInstanceId={ProcessInstanceId}", instanceId);
        }
    }
}
