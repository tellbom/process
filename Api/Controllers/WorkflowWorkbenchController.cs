using FlowableWrapper.Api.Filters;
using FlowableWrapper.Application.Dtos;
using FlowableWrapper.Application.Services;
using FlowableWrapper.Domain.Flowable;
using FlowableWrapper.Domain.Abstractions;
using FlowableWrapper.Application.Slots;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FlowableWrapper.Api.Controllers;

[ApiController]
[Route("api/flowable/workbench")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class WorkflowWorkbenchController : ControllerBase
{
    private readonly WorkflowWorkbenchAppService _workbench;
    private readonly ProcessOperationsAppService _operations;
    private readonly IFlowableRuntimeService _runtime;
    private readonly TaskExecutionAppService _tasks;
    public WorkflowWorkbenchController(WorkflowWorkbenchAppService workbench, ProcessOperationsAppService operations,
        IFlowableRuntimeService runtime, TaskExecutionAppService tasks)
        => (_workbench, _operations, _runtime, _tasks) = (workbench, operations, runtime, tasks);

    [AllowAnonymous]
    [HttpGet("definitions")]
    public async Task<ActionResult<ApiResult<WorkflowDefinitionPage>>> Definitions(
        [FromQuery] string? keyword, [FromQuery] int pageIndex = 1, [FromQuery] int pageSize = 20)
        => Ok(ApiResult<WorkflowDefinitionPage>.Ok(await _workbench.GetDefinitionsAsync(keyword, pageIndex, pageSize)));

    [AllowAnonymous]
    [HttpGet("definitions/{key}/artifact")]
    public async Task<ActionResult<ApiResult<WorkflowDefinitionArtifact>>> Artifact(string key, [FromQuery] int? version = null)
        => Ok(ApiResult<WorkflowDefinitionArtifact>.Ok(await _workbench.GetArtifactAsync(key, version)));

    [AllowAnonymous]
    [HttpGet("definitions/{key}/readiness")]
    public async Task<ActionResult<ApiResult<WorkflowDefinitionReadiness>>> Readiness(string key)
        => Ok(ApiResult<WorkflowDefinitionReadiness>.Ok(await _workbench.GetReadinessAsync(key)));

    [HttpPost("compile")]
    public ActionResult<ApiResult<WorkflowArtifactResult>> Compile([FromBody] WorkflowArtifactRequest request)
        => Ok(ApiResult<WorkflowArtifactResult>.Ok(WorkflowArtifactCompiler.Compile(request)));

    [HttpPost("instances/{processInstanceId}/next-step")]
    public async Task<ActionResult<ApiResult<WorkflowNextStepDto>>> NextStep(string processInstanceId, [FromBody] WorkflowNextStepRequest request)
        => Ok(ApiResult<WorkflowNextStepDto>.Ok(await _tasks.PreviewNextStepAsync(processInstanceId, request)));

    [AllowAnonymous]
    [HttpGet("instances/{processInstanceId}/variables")]
    public async Task<ActionResult<ApiResult<Dictionary<string, object>>>> Variables(string processInstanceId, [FromQuery] string businessId)
    {
        var state = await _operations.GetAsync(businessId, processInstanceId);
        var variables = state.IsActive ? await _runtime.GetProcessVariablesAsync(processInstanceId) : new();
        return Ok(ApiResult<Dictionary<string, object>>.Ok(variables));
    }
}
