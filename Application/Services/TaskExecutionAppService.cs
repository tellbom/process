using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FlowableWrapper.Application.Dtos;
using process.Domain.DistributedLock;
using FlowableWrapper.Application.Slots;
using FlowableWrapper.Domain.Abstractions;
using FlowableWrapper.Domain.ElasticSearch;
using FlowableWrapper.Domain.Flowable;
using FlowableWrapper.Domain.Reliability;
using FlowableWrapper.Domain.Services;
using FlowableWrapper.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FlowableWrapper.Application.Services
{
    /// <summary>
    /// 任务执行服务
    ///
    /// 职责：
    ///   ✔ 完成任务（通过 / 驳回）
    ///   ✔ 查询当前用户的待办任务
    ///   ✔ 转派任务
    ///
    /// 核心设计约束：
    ///   - complete 之后直接返回，不轮询，不补 assignee
    ///   - 驳回使用 ChangeActivityStateAsync 跳转，不走 CompleteAsync，不改 BPMN
    ///   - Slot→变量转换 + 一次 CompleteAsync，Flowable 自己推进并 assign 下一任务
    ///   - 返回 nodeSemantic + pageCode，不返回 JumpUrl / RequiredSlots
    /// </summary>
    public class TaskExecutionAppService
    {
        private readonly IFlowableRuntimeService _runtimeService;
        private readonly IFlowableTaskService _taskService;
        private readonly IElasticSearchService _esService;
        private readonly IProcessSlotConfigProvider _slotConfigProvider;
        private readonly ICurrentUser _currentUser;
        private readonly ILogger<TaskExecutionAppService> _logger;
        private readonly ProcessCallbackAppService _callbackService;
        private readonly ProcessNotificationService _notificationService;
        private readonly IWorkflowReliabilityStore _reliabilityStore;
        private readonly Dm8Options _dm8Options;
        private readonly WorkflowNextStepAppService? _nextStep;
        private readonly WorkflowDisplayNames? _displayNames;
        private readonly IDistributedLockService? _executionLock;
        private readonly WorkflowCompletionState? _completionState;
        private readonly ProcessNotificationOptions _notificationOptions;
        private readonly JwtOptions _jwtOptions;

        public TaskExecutionAppService(
            IFlowableRuntimeService runtimeService,
            IFlowableTaskService taskService,
            IElasticSearchService esService,
            IProcessSlotConfigProvider slotConfigProvider,
            ICurrentUser currentUser,
            ILogger<TaskExecutionAppService> logger,
            ProcessCallbackAppService callbackService,
            ProcessNotificationService notificationService,
            IWorkflowReliabilityStore reliabilityStore,
            IOptions<Dm8Options> dm8Options,
            WorkflowNextStepAppService? nextStep = null,
            WorkflowDisplayNames? displayNames = null, IDistributedLockService? executionLock = null,
            WorkflowCompletionState? completionState = null,
            IOptions<ProcessNotificationOptions>? notificationOptions = null,
            IOptions<JwtOptions>? jwtOptions = null)
        {
            _runtimeService  = runtimeService;
            _taskService     = taskService;
            _esService       = esService;
            _slotConfigProvider = slotConfigProvider;
            _currentUser     = currentUser;
            _logger          = logger;
            _callbackService = callbackService;
            _notificationService = notificationService;
            _reliabilityStore = reliabilityStore;
            _dm8Options = dm8Options.Value;
            _nextStep = nextStep;
            _displayNames = displayNames;
            _executionLock = executionLock;
            _completionState = completionState;
            _notificationOptions = notificationOptions?.Value ?? new ProcessNotificationOptions();
            _jwtOptions = jwtOptions?.Value ?? new JwtOptions();
        }

        // ═══════════════════════════════════════════════════════════
        // CompleteTaskAsync
        // ═══════════════════════════════════════════════════════════

        public Task<CompleteTaskResponse> CompleteTaskAsync(CompleteTaskRequest request)
        {
            var lockScope = request != null
                && request.Action == ApprovalAction.Approve
                && !string.IsNullOrWhiteSpace(request.TaskId)
                ? $"task:{request.TaskId.Trim()}"
                : request?.BusinessId;
            return WithExecutionLockAsync(lockScope, () => CompleteTaskCoreAsync(request!));
        }

        private async Task<CompleteTaskResponse> CompleteTaskCoreAsync(CompleteTaskRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrWhiteSpace(request.BusinessId))
                throw new BusinessException("businessId 不能为空");

            if (request.Action == ApprovalAction.Reject)
            {
                if (string.IsNullOrWhiteSpace(request.RejectCode))
                    throw new BusinessException("驳回时 rejectCode 不能为空", "REJECT_CODE_REQUIRED");
                if (string.IsNullOrWhiteSpace(request.RejectReason))
                    throw new BusinessException("驳回时 rejectReason 不能为空", "REJECT_REASON_REQUIRED");
            }

            var operatorId = ResolveOperatorId(request.EmployeeId);

            _logger.LogInformation(
                "开始处理任务: BusinessId={BusinessId}, OperatorId={OperatorId}, Action={Action}",
                request.BusinessId, operatorId, request.Action);

            // ── Step 1: 查流程元数据 ───────────────────────────────
            var metadata = await GetExecutionMetadataAsync(request.BusinessId);

            // ── Step 2: 定位任务 ───────────────────────────────────
            FlowableTask myTask = !string.IsNullOrWhiteSpace(request.TaskId)
                ? await ResolveTaskByIdAsync(
                    request.TaskId, metadata.ProcessInstanceId, operatorId)
                : await FindTaskForOperatorAsync(
                    metadata.ProcessInstanceId, operatorId);

            _logger.LogInformation(
                "定位到待办任务: TaskId={TaskId}, TaskDefinitionKey={Key}",
                myTask.Id, myTask.TaskDefinitionKey);

            var completion = request.Action == ApprovalAction.Approve
                ? await BuildCompletionVariablesAsync(request, myTask, metadata, operatorId)
                : default;

            // ── Step 3: Claim（候选人模式）────────────────────────
            if (string.IsNullOrWhiteSpace(myTask.Assignee))
            {
                await _taskService.ClaimAsync(myTask.Id, operatorId);
                _logger.LogInformation("任务已认领: TaskId={TaskId}", myTask.Id);
            }

            // ── Step 4: 驳回走独立路径（不走 CompleteAsync）────────
            // 驳回使用 ChangeActivityStateAsync 跳转到目标节点
            // 流程仍在 running，ES status 保持不变
            if (request.Action == ApprovalAction.Reject)
                return await HandleRejectAsync(request, myTask, metadata, operatorId);

            var action = await PrepareActionAsync(
                metadata, myTask, "complete", operatorId, request);
            if (action?.ResultState == "applied")
            {
                if (_completionState != null) await _completionState.SynchronizeAsync(metadata);
                return new CompleteTaskResponse
                {
                    Success = true,
                    Message = "该任务已完成"
                };
            }

            // ── Step 5: 组装变量 ──────────────────────────────────
            var (variables, slotSnapshots, completionNodes) = completion;

            // ── Step 6: 写审计记录（先于 CompleteAsync）──────────
            // 必须在 CompleteAsync 之前写入 ES：
            // Flowable CompleteAsync 会同步执行 BPMN 中的 HTTP ServiceTask（节点回调）
            // 回调触发时 ProcessCallbackAppService.BuildNodeContextAsync 会查询 ES 审计记录
            // 若审计写在 CompleteAsync 之后，回调取到的 lastAuditRecord 始终为空
            //
            // 已知副作用：若 CompleteAsync 失败（Flowable 返回错误），
            // 审计记录已写入但任务未完成，ES 中存在一条幽灵审计记录
            // 此代价可接受（审计记录多余 vs 回调上下文永远为空，前者更轻）
            await WriteAuditRecordSafeAsync(
                metadata, myTask, request, operatorId, slotSnapshots, action);

            // ── Step 7: CompleteAsync（触发 Flowable 推进）──────────
            var activeTaskIdsBeforeComplete = _notificationOptions.Enabled
                ? await GetActiveTaskIdsSafeAsync(metadata.ProcessInstanceId)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                await _taskService.CompleteAsync(myTask.Id, variables);
                await MarkActionResultAsync(
                    action, "applied", "completed", null);
            }
            catch (Exception ex)
            {
                await MarkActionResultAsync(
                    action, "reconcile_required", "unknown", ex.Message);
                throw;
            }

            if (_completionState != null) await _completionState.SynchronizeAsync(metadata);

            _logger.LogInformation(
                "任务完成: TaskId={TaskId}, Action={Action}, 注入变量数={VarCount}",
                myTask.Id, request.Action, variables.Count);

            // ── Step 8a: 仅在存在有效节点回调或流程级回调时读取实例变量 ──
            if (HasApplicableCallback(metadata, completionNodes, myTask.TaskDefinitionKey))
            {
                Dictionary<string, object>? processVariables = null;
                try
                {
                    processVariables = await _runtimeService
                        .GetProcessVariablesAsync(myTask.ProcessInstanceId);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex,
                        "读取流程实例变量失败，multiInstance 上下文将为 enabled=false: TaskId={TaskId}",
                        myTask.Id);
                }

                // ── Step 8b: 主动节点回调 ─────────────────────────────────
                // 触发依据：slotConfig.callbackUrl 的三态配置（有效 URL / 显式禁用 / 未声明降级）
                // 失败只记 Error 日志，不阻塞主流程返回
                await _callbackService.SendNodeCompletedCallbackSafeAsync(
                    metadata,
                    myTask.TaskDefinitionKey,
                    processVariables,
                    myTask.Id);
            }

            if (_notificationOptions.Enabled)
            {
                await _notificationService.SendNextStepNotificationSafeAsync(
                    metadata,
                    activeTaskIdsBeforeComplete);
            }

            return new CompleteTaskResponse { Success = true, Message = "审批通过" };
        }

        // ═══════════════════════════════════════════════════════════
        // GetPendingTasksAsync
        // ═══════════════════════════════════════════════════════════

        public async Task<PendingTaskPageResult> GetPendingTasksAsync(
            GetPendingTasksRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            request.PageIndex = Math.Max(1, request.PageIndex);
            request.PageSize = Math.Clamp(request.PageSize, 1, 100);

            var employeeId = !string.IsNullOrWhiteSpace(request.EmployeeId)
                ? request.EmployeeId
                : _currentUser.UserId;

            if (string.IsNullOrWhiteSpace(employeeId))
                throw new BusinessException("无法确定当前登录用户，请先完成认证");

            var start = checked((request.PageIndex - 1) * request.PageSize);
            string? processInstanceId = null;
            if (!string.IsNullOrWhiteSpace(request.BusinessId))
            {
                processInstanceId = _dm8Options.Enabled
                    ? (await _reliabilityStore.GetBusinessByBusinessIdAsync(request.BusinessId.Trim()))?.ProcessInstanceId
                    : (await _esService.GetProcessMetadataByBusinessIdAsync(request.BusinessId.Trim()))?.ProcessInstanceId;
                if (string.IsNullOrWhiteSpace(processInstanceId))
                    return new PendingTaskPageResult { PageIndex = request.PageIndex, PageSize = request.PageSize };
            }

            FlowableTaskPage taskPage;
            if (!string.IsNullOrWhiteSpace(request.TaskId))
            {
                FlowableTask? task = null;
                try { task = await _taskService.GetTaskAsync(request.TaskId.Trim()); }
                catch (FlowableWrapper.Infrastructure.Flowable.FlowableApiException ex) when (ex.StatusCode == 404) { }
                var allowed = task != null && (string.Equals(task.Assignee, employeeId, StringComparison.OrdinalIgnoreCase)
                    || (string.IsNullOrWhiteSpace(task.Assignee) && (await _taskService.GetCandidateUsersAsync(task.Id))
                        .Contains(employeeId, StringComparer.OrdinalIgnoreCase)));
                var matches = allowed && (processInstanceId == null || task!.ProcessInstanceId == processInstanceId);
                taskPage = new FlowableTaskPage
                {
                    Items = matches && start == 0 ? new List<FlowableTask> { task! } : new List<FlowableTask>(),
                    Total = matches ? 1 : 0, Start = start, Size = matches && start == 0 ? 1 : 0
                };
            }
            else taskPage = await _taskService.QueryTaskPageAsync(new FlowableTaskQuery
            {
                InvolvedUser = employeeId,
                ProcessInstanceId = processInstanceId,
                Start = start,
                Size = request.PageSize,
                Sort = "createTime",
                Order = "desc"
            });

            if (!taskPage.Items.Any())
                return new PendingTaskPageResult
                {
                    Total = taskPage.Total,
                    HasMore = false,
                    PageIndex = request.PageIndex,
                    PageSize = request.PageSize
                };

            // 先在 Flowable 完成分页，再只为当前页补充投影数据。
            var processInstanceIds = taskPage.Items
                .Select(t => t.ProcessInstanceId)
                .Distinct()
                .ToList();
            var bindings =
                new Dictionary<string, WorkflowBusinessInstance>(
                    StringComparer.OrdinalIgnoreCase);
            if (_dm8Options.Enabled)
            {
                var initialBindings = await _reliabilityStore
                    .GetBusinessesByProcessInstancesAsync(processInstanceIds);
                foreach (var binding in initialBindings)
                    bindings[binding.Key] = binding.Value;

                // Flowable creates the first user task immediately before the
                // start request persists its processInstanceId binding in DM8.
                // A concurrent pending query can therefore observe a short,
                // expected visibility window. Retry that bounded window rather
                // than failing the user's entire page.
                foreach (var delayMilliseconds in new[] { 20, 60, 120 })
                {
                    var missingProcessInstanceIds = processInstanceIds
                        .Where(id => !bindings.ContainsKey(id))
                        .ToList();
                    if (missingProcessInstanceIds.Count == 0)
                        break;

                    await Task.Delay(delayMilliseconds);
                    var retryBindings = await _reliabilityStore
                        .GetBusinessesByProcessInstancesAsync(
                            missingProcessInstanceIds);
                    foreach (var binding in retryBindings)
                        bindings[binding.Key] = binding.Value;
                }
            }

            Dictionary<string, ProcessMetadataDocument> metadataDict;
            try
            {
                metadataDict = await _esService
                    .GetProcessMetadataBatchAsync(processInstanceIds);
            }
            catch (Exception ex) when (_dm8Options.Enabled)
            {
                _logger.LogWarning(
                    ex,
                    "ES pending projection unavailable; current page will use DM8 bindings.");
                metadataDict = new Dictionary<string, ProcessMetadataDocument>();
            }

            var names = _displayNames == null ? null : await _displayNames.ResolveAsync(
                taskPage.Items.SelectMany(task => new[] { task.Assignee, task.Owner })
                    .Concat(metadataDict.Values.SelectMany(value => (value.RecommendedAssigneesSnapshot?.Values
                        .SelectMany(users => users) ?? Enumerable.Empty<string>()).Append(value.CreatedBy)))
                    .Concat(bindings.Values.SelectMany(value => DeserializeRecommendedSnapshot(
                        value.RecommendedAssigneesSnapshot).Values.SelectMany(users => users).Append(value.CreatedBy))));

            var semanticMapCache = new Dictionary<string, Dictionary<string, NodeSemanticInfo>>(
                StringComparer.OrdinalIgnoreCase);
            var businessTypes = request.BusinessType?
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
                ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var result = new List<PendingTaskDto>();

            foreach (var task in taskPage.Items)
            {
                metadataDict.TryGetValue(task.ProcessInstanceId, out var meta);
                if (_dm8Options.Enabled)
                {
                    if (!bindings.TryGetValue(task.ProcessInstanceId, out var binding))
                    {
                        _logger.LogWarning(
                            "Pending task omitted because its DM8 binding is still missing after bounded retry. TaskId={TaskId}, ProcessInstanceId={ProcessInstanceId}",
                            task.Id,
                            task.ProcessInstanceId);
                        continue;
                    }
                    meta ??= new ProcessMetadataDocument
                    {
                        Id = binding.ProcessInstanceId,
                        ProcessInstanceId = binding.ProcessInstanceId,
                        BusinessId = binding.BusinessId,
                        BusinessType = binding.BusinessType,
                        BusinessTitle = binding.BusinessTitle,
                        CreatedBy = binding.CreatedBy,
                        CreatedByName = binding.CreatedByName,
                        CreatedTime = binding.CreatedAt,
                        Status = binding.FlowState,
                        NodeSemanticMap =
                            new Dictionary<string, NodeSemanticInfo>()
                    };
                    meta.ProcessDefinitionKey =
                        binding.ProcessDefinitionKey;
                    meta.ProcessDefinitionVersion =
                        binding.ProcessDefinitionVersion;
                    meta.BusinessTitle = binding.BusinessTitle;
                    meta.CreatedBy = binding.CreatedBy;
                    meta.CreatedByName = binding.CreatedByName;
                    meta.CreatedTime = binding.CreatedAt;
                    meta.RecommendedAssigneesSnapshot =
                        DeserializeRecommendedSnapshot(
                            binding.RecommendedAssigneesSnapshot);
                    meta.NodeDescriptionsSnapshot =
                        DeserializeNodeDescriptionsSnapshot(
                            binding.NodeDescriptionsSnapshot);
                }
                else if (meta == null)
                {
                    throw new BusinessException(
                        $"待办任务 [{task.Id}] 缺少流程投影，请稍后重试或执行投影对账",
                        "TASK_PROJECTION_INCONSISTENT");
                }

                if (businessTypes.Count > 0
                    && !businessTypes.Contains(meta.BusinessType))
                    continue;

                var configCacheKey =
                    $"{meta.ProcessDefinitionKey}:{meta.ProcessDefinitionVersion?.ToString() ?? "legacy"}";
                if (!semanticMapCache.TryGetValue(configCacheKey, out var semanticMap))
                {
                    semanticMap = await _slotConfigProvider
                        .GetNodeSemanticMapAsync(
                            meta.ProcessDefinitionKey,
                            meta.ProcessDefinitionVersion);
                    semanticMapCache[configCacheKey] = semanticMap;
                }

                semanticMap.TryGetValue(task.TaskDefinitionKey, out var nodeInfo);

                var nodeDescription = meta.NodeDescriptionsSnapshot?
                    .FirstOrDefault(item =>
                        string.Equals(
                            item.RoleKey,
                            nodeInfo?.RoleKey,
                            StringComparison.OrdinalIgnoreCase))?
                    .Description;
                var businessDisplayName = !string.IsNullOrWhiteSpace(meta.BusinessTitle)
                    ? meta.BusinessTitle.Trim()
                    : meta.BusinessId;
                var actionDescription = !string.IsNullOrWhiteSpace(nodeDescription)
                    ? nodeDescription.Trim()
                    : $"请处理当前节点：{task.Name}";
                var isOverdue = task.DueDate.HasValue
                    && task.DueDate.Value.ToUniversalTime() < DateTime.UtcNow;

                result.Add(new PendingTaskDto
                {
                    TaskId = task.Id,
                    TaskName = task.Name,
                    ProcessInstanceId = task.ProcessInstanceId,
                    ProcessDefinitionKey = meta.ProcessDefinitionKey,
                    ProcessDefinitionVersion = meta.ProcessDefinitionVersion,
                    TaskDefinitionKey = task.TaskDefinitionKey,
                    BusinessId = meta.BusinessId,
                    BusinessType = meta.BusinessType,
                    BusinessTitle = meta.BusinessTitle,
                    BusinessDisplayName = businessDisplayName,
                    CreatedBy = meta.CreatedBy,
                    CreatedByName = WorkflowDisplayNames.Get(meta.CreatedBy, names, meta),
                    ProcessCreatedTime = meta.CreatedTime,
                    ProcessStatus = meta.Status,
                    NodeSemantic = nodeInfo?.NodeSemantic,
                    NodeDescription = nodeDescription,
                    ActionDescription = actionDescription,
                    Assignee = task.Assignee,
                    AssigneeName = WorkflowDisplayNames.Get(task.Assignee, names, meta),
                    Owner = task.Owner,
                    OwnerName = WorkflowDisplayNames.Get(task.Owner, names, meta),
                    DueDate = task.DueDate,
                    IsOverdue = isOverdue,
                    PageCode = nodeInfo?.PageCode,
                    PageUrl = BuildPageUrl(
                        nodeInfo?.PageCode,
                        meta.BusinessId,
                        task.Id,
                        meta.BusinessType,
                        task.TaskDefinitionKey,
                        nodeInfo?.NodeSemantic),
                    CanReject = nodeInfo?.CanReject ?? false,
                    CanReassign = nodeInfo?.CanReassign ?? false,
                    RestrictToRecommended = nodeInfo?.RestrictToRecommended == true,
                    AssignmentCandidates = meta.RecommendedAssigneesSnapshot.TryGetValue(task.TaskDefinitionKey, out var allowedCandidates)
                        ? allowedCandidates : new(),
                    RejectOptions = nodeInfo?.RejectOptions ?? new List<RejectOption>(),
                    // 前端通过 pageCode → COMPONENT_REGISTRY 找到表单组件，
                    // 表单组件自己知道要选哪些人
                    CreateTime = task.CreateTime,
                    Priority = task.Priority,
                });
            }

            var hasBusinessFilter = businessTypes.Count > 0 || result.Count != taskPage.Items.Count;

            return new PendingTaskPageResult
            {
                Items = result,
                Total = hasBusinessFilter ? result.Count : taskPage.Total,
                TotalIsExact = !hasBusinessFilter,
                HasMore = taskPage.Start + taskPage.Size < taskPage.Total,
                PageIndex = request.PageIndex,
                PageSize = request.PageSize
            };
        }

        // ═══════════════════════════════════════════════════════════
        // ReassignTaskAsync
        // ═══════════════════════════════════════════════════════════

        private static string BuildPageUrl(
            string pageCode,
            string businessId,
            string taskId,
            string businessType,
            string nodeId,
            string nodeSemantic)
        {
            if (string.IsNullOrWhiteSpace(pageCode)
                || !Uri.TryCreate(pageCode, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                return null;

            var builder = new UriBuilder(uri);
            var parameters = new List<string>();

            if (!string.IsNullOrWhiteSpace(builder.Query))
                parameters.Add(builder.Query.TrimStart('?'));

            AddQueryParameter(parameters, "businessId", businessId);
            AddQueryParameter(parameters, "taskId", taskId);
            AddQueryParameter(parameters, "businessType", businessType);
            AddQueryParameter(parameters, "nodeId", nodeId);
            AddQueryParameter(parameters, "nodeSemantic", nodeSemantic);

            builder.Query = string.Join("&", parameters);
            return builder.Uri.ToString();
        }

        private static void AddQueryParameter(
            List<string> parameters,
            string key,
            string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;

            parameters.Add(
                $"{Uri.EscapeDataString(key)}={Uri.EscapeDataString(value)}");
        }

        public Task ReassignTaskAsync(ReassignTaskRequest request)
        {
            var lockScope = request != null && !string.IsNullOrWhiteSpace(request.TaskId)
                ? $"task:{request.TaskId.Trim()}"
                : request?.BusinessId;
            return WithExecutionLockAsync(lockScope, async () =>
            {
                await ReassignTaskCoreAsync(request!);
                return true;
            });
        }

        private async Task ReassignTaskCoreAsync(ReassignTaskRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrWhiteSpace(request.BusinessId))
                throw new BusinessException("businessId 不能为空");
            if (request.NewAssignees == null || !request.NewAssignees.Any())
                throw new BusinessException("newAssignees 不能为空");

            var metadata = await GetExecutionMetadataAsync(request.BusinessId);
            if (!string.IsNullOrWhiteSpace(request.ProcessInstanceId)
                && !string.Equals(request.ProcessInstanceId, metadata.ProcessInstanceId, StringComparison.Ordinal))
                throw new BusinessException("流程轮次已变化，请刷新后重新操作", "PROCESS_INSTANCE_CHANGED");

            if (string.IsNullOrWhiteSpace(request.TaskId))
                throw new BusinessException("请指定要转派的当前待办。", "TASK_ID_REQUIRED");
            var operatorId = ResolveOperatorId(request.OperatorId);
            var activeTask = string.Equals(metadata.CreatedBy, operatorId, StringComparison.OrdinalIgnoreCase)
                ? await _taskService.GetTaskAsync(request.TaskId)
                : await ResolveTaskByIdAsync(request.TaskId, metadata.ProcessInstanceId, operatorId);
            if (activeTask == null || activeTask.ProcessInstanceId != metadata.ProcessInstanceId)
                throw new BusinessException("指定任务不属于当前流程轮次。", "TASK_INSTANCE_MISMATCH");
            var tasksToReassign = new[] { activeTask };

            var semanticMap = await _slotConfigProvider
                .GetNodeSemanticMapAsync(
                    metadata.ProcessDefinitionKey,
                    metadata.ProcessDefinitionVersion);
            var unsupportedTasks = tasksToReassign
                .Where(task => !semanticMap.TryGetValue(
                        task.TaskDefinitionKey, out var nodeInfo)
                    || !nodeInfo.CanReassign)
                .ToList();

            if (unsupportedTasks.Any())
            {
                var unsupportedNodes = string.Join(
                    ",",
                    unsupportedTasks.Select(task => task.TaskDefinitionKey).Distinct());
                throw new BusinessException(
                    $"节点 [{unsupportedNodes}] 未开启转派能力",
                    "REASSIGN_NOT_ALLOWED");
            }

            var policy = semanticMap[activeTask.TaskDefinitionKey];
            var candidates = metadata.RecommendedAssigneesSnapshot.TryGetValue(activeTask.TaskDefinitionKey, out var allowed)
                ? allowed : new List<string>();
            request.NewAssignees = WorkflowNextStepAppService.ValidateUsers(activeTask.Name, request.NewAssignees,
                candidates, policy.RestrictToRecommended, false, true);
            foreach (var task in tasksToReassign)
            {
                var action = await PrepareActionAsync(
                    metadata,
                    task,
                    "reassign",
                    operatorId,
                    request);
                if (action?.ResultState == "applied")
                    continue;
                try
                {
                    await _taskService.ClearCandidateUsersAsync(task.Id);

                    await _taskService.SetAssigneeAsync(task.Id, request.NewAssignees[0]);
                    await MarkActionResultAsync(
                        action, "applied", "reassigned", null);
                }
                catch (Exception ex)
                {
                    await MarkActionResultAsync(
                        action, "reconcile_required", "unknown", ex.Message);
                    throw;
                }

                // 写转派审计记录（失败不影响主流程）
                await WriteReassignAuditRecordSafeAsync(metadata, task, request, operatorId, action);
            }

            _logger.LogInformation(
                "转派完成: BusinessId={BusinessId}, Reason={Reason}",
                request.BusinessId, request.Reason);
        }

        // ═══════════════════════════════════════════════════════════
        // HandleRejectAsync（驳回跳转）
        // ═══════════════════════════════════════════════════════════

        private async Task<CompleteTaskResponse> HandleRejectAsync(
            CompleteTaskRequest request,
            FlowableTask currentTask,
            ProcessMetadataDocument metadata,
            string operatorId)
        {
            var semanticMap = await _slotConfigProvider
                .GetNodeSemanticMapAsync(
                    metadata.ProcessDefinitionKey,
                    metadata.ProcessDefinitionVersion);

            // 补强1：校验当前节点具备驳回能力
            if (!semanticMap.TryGetValue(currentTask.TaskDefinitionKey, out var currentNodeInfo))
                throw new BusinessException(
                    $"未找到节点语义配置: {currentTask.TaskDefinitionKey}");

            if (!currentNodeInfo.CanReject)
                throw new BusinessException(
                    $"节点 [{currentNodeInfo.NodeSemantic}] 不允许发起驳回",
                    "REJECT_NOT_ALLOWED");

            // 补强1：校验 rejectCode 在当前节点的 RejectOptions 中存在
            var matchedOption = currentNodeInfo.RejectOptions?
                .FirstOrDefault(o => string.Equals(
                    o.RejectCode, request.RejectCode, StringComparison.OrdinalIgnoreCase));

            if (matchedOption == null)
                throw new BusinessException(
                    $"节点 [{currentNodeInfo.NodeSemantic}] 不支持驳回模式 [{request.RejectCode}]，" +
                    $"允许值：{string.Join("、", currentNodeInfo.RejectOptions?.Select(o => o.RejectCode) ?? Enumerable.Empty<string>())}",
                    "REJECT_CODE_INVALID");

            // 补强2：根据 rejectCode 全局唯一查找目标节点
            if (!semanticMap.TryGetValue(request.RejectCode!, out var targetNode))
                throw new BusinessException("驳回目标节点不存在。", "REJECT_TARGET_NOT_FOUND");

            // Step 3: 查当前流程实例所有活动任务，整轮撤销后跳转目标节点
            //
            // 设计说明：
            //   驳回语义 = 本轮审批整体作废，所有在途节点全部取消，回到目标节点重新开始。
            //   cancelActivityIds 传 TaskDefinitionKey（activityId 维度，非 task instance id）：
            //     · 普通节点  → 一 key 对应一 task，正常取消
            //     · 多实例节点（会签/或签）→ 一 key 对应多 task instance，Flowable 统一取消所有实例
            //     · 并行分支  → 多个不同 key，全部收入，整轮清除
            //   Flowable 7.2 已验证：cancelActivityIds 传 activityId 可取消多实例节点所有实例。
            var allActiveTasks = await _taskService.QueryTasksAsync(new FlowableTaskQuery
            {
                ProcessInstanceId = metadata.ProcessInstanceId
            });

            if (!allActiveTasks.Any())
                throw new BusinessException("当前流程下无活动任务，流程可能已结束");

            var cancelActivityIds = allActiveTasks
                .Select(t => t.TaskDefinitionKey)
                .Distinct()
                .ToList();

            // 诊断日志：区分多实例 / 并行 / 普通场景，便于排查
            var multiInstanceKeys = allActiveTasks
                .GroupBy(t => t.TaskDefinitionKey)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToList();

            if (multiInstanceKeys.Any())
                _logger.LogInformation(
                    "驳回整轮撤销，包含多实例节点 [{MultiNodes}]，共取消 {Count} 个 activityId: [{AllNodes}]",
                    string.Join("、", multiInstanceKeys),
                    cancelActivityIds.Count,
                    string.Join("、", cancelActivityIds));
            else if (cancelActivityIds.Count > 1)
                _logger.LogInformation(
                    "驳回整轮撤销（并行分支），共取消 {Count} 个节点: [{Nodes}]",
                    cancelActivityIds.Count, string.Join("、", cancelActivityIds));

            _logger.LogInformation(
                "执行驳回: {CurrentNode} → {TargetNode}, RejectCode={RejectCode}, OperatorId={OperatorId}",
                currentTask.TaskDefinitionKey, targetNode.TaskDefinitionKey,
                request.RejectCode, operatorId);

            var action = await PrepareActionAsync(
                metadata, currentTask, "reject", operatorId, request);
            if (action?.ResultState != "applied")
            {
                try
                {
                    await _runtimeService.ChangeActivityStateAsync(
                        metadata.ProcessInstanceId,
                        cancelActivityIds,
                        targetNode.TaskDefinitionKey);
                    await MarkActionResultAsync(
                        action, "applied", "activity_changed", null);
                }
                catch (Exception ex)
                {
                    await MarkActionResultAsync(
                        action, "reconcile_required", "unknown", ex.Message);
                    throw;
                }
            }

            _logger.LogInformation(
                "驳回跳转成功: {CurrentNode} → {TargetNode}",
                currentTask.TaskDefinitionKey, targetNode.TaskDefinitionKey);

            await WriteAuditRecordSafeAsync(
                metadata, currentTask, request, operatorId,
                new List<SlotSelectionSnapshot>(), action,
                targetNode.TaskDefinitionKey);

            // 驳回完成后主动通知业务系统
            // 不经过 Flowable HTTP ServiceTask（ChangeActivityStateAsync 是强制跳转，不经过 sequenceFlow）
            // 失败只记日志，不影响驳回结果
            var rejectAuditSnapshot = new AuditRecordSnapshot
            {
                Action       = "reject",
                OperatorId   = operatorId,
                OperatorName = AuditOperatorName(metadata, operatorId, action),
                NodeName     = currentTask.Name,
                Comment      = request.Comment,
                RejectReason = request.RejectReason,
                RejectCode   = request.RejectCode,
                RejectTargetNodeKey = targetNode.TaskDefinitionKey,
                OperatedAt   = DateTime.UtcNow,
                SlotSelections = new List<SlotSelectionRecord>()
            };
            await _callbackService.SendRejectCallbackSafeAsync(
                metadata,
                currentTask.TaskDefinitionKey,
                targetNode.TaskDefinitionKey,
                rejectAuditSnapshot,
                currentTask.Id);

            await _notificationService.SendRejectNotificationSafeAsync(
                metadata,
                allActiveTasks.Select(t => t.Id).ToList(),
                request.RejectReason);

            return new CompleteTaskResponse
            {
                Success = true,
                Message = $"已驳回（{matchedOption.Label}），流程已退回至【{targetNode.NodeSemantic}】"
            };
        }

        public async Task<WorkflowNextStepDto> PreviewNextStepAsync(string instanceId, WorkflowNextStepRequest request)
        {
            var metadata = await GetExecutionMetadataAsync(request.BusinessId);
            if (instanceId != metadata.ProcessInstanceId)
                throw new BusinessException("流程轮次已变化，请刷新。", "PROCESS_INSTANCE_CHANGED");
            var task = await ResolveTaskByIdAsync(request.TaskId, instanceId, ResolveOperatorId(request.EmployeeId));
            var (preview, _) = await _nextStep!.ResolveAsync(task, request.BusinessVariables, metadata.RecommendedAssigneesSnapshot);
            return preview;
        }

        private async Task<(Dictionary<string, object> variables, List<SlotSelectionSnapshot> snapshots, IReadOnlyDictionary<string, NodeSemanticInfo> nodes)> BuildCompletionVariablesAsync(
            CompleteTaskRequest request, FlowableTask currentTask, ProcessMetadataDocument metadata, string operatorId)
        {
            var (preview, nodes) = await _nextStep!.ResolveAsync(currentTask, request.BusinessVariables, metadata.RecommendedAssigneesSnapshot);
            if (!preview.Resolved)
                throw new BusinessException(preview.Message, "WORKFLOW_PATH_UNRESOLVED");
            var selections = request.NextAssignees ?? new();
            if ((preview.RequiresPresetAssignees && selections.Count > 0)
                || selections.Keys.Any(id => !preview.Assignments.Any(target => target.NodeId == id)))
                throw new BusinessException("只能为本次确定的下一节点选择人员。", "ASSIGNMENT_OUTSIDE_PATH");
            var variables = new Dictionary<string, object>(request.BusinessVariables ?? new(), StringComparer.Ordinal);
            var snapshots = new List<SlotSelectionSnapshot>();
            foreach (var assignment in preview.Assignments)
            {
                var chosen = selections.TryGetValue(assignment.NodeId, out var users) ? users : assignment.DefaultUsers;
                var selected = WorkflowNextStepAppService.ValidateUsers(assignment.Label, chosen, assignment.Candidates,
                    assignment.RestrictToRecommended, assignment.Mode == "multiple", true);
                var binding = nodes[assignment.NodeId].Assignment!;
                if (!preview.RequiresPresetAssignees)
                    variables[binding.VariableName] = assignment.Mode == "multiple" ? selected : selected[0];
                snapshots.Add(new() { SlotKey = assignment.NodeId, Label = assignment.Label, Users = selected });
            }
            variables["isApproved"] = true;
            variables["approvedBy"] = operatorId;
            variables["approvedTime"] = DateTime.UtcNow.ToString("O");
            if (!string.IsNullOrWhiteSpace(request.Comment)) variables["approvalComment"] = request.Comment;
            return (variables, snapshots, nodes);
        }

        private static bool HasApplicableCallback(
            ProcessMetadataDocument metadata,
            IReadOnlyDictionary<string, NodeSemanticInfo>? nodes,
            string taskDefinitionKey)
        {
            if (nodes != null && nodes.TryGetValue(taskDefinitionKey, out var nodeInfo))
            {
                if (!string.IsNullOrWhiteSpace(nodeInfo.CallbackUrl))
                    return true;
                if (nodeInfo.CallbackUrlSpecified)
                    return false;
            }
            return !string.IsNullOrWhiteSpace(metadata?.Callback?.Url);
        }

        private async Task<HashSet<string>> GetActiveTaskIdsSafeAsync(string processInstanceId)
        {
            try
            {
                var activeTasks = await _taskService.QueryTasksAsync(new FlowableTaskQuery
                {
                    ProcessInstanceId = processInstanceId
                });

                return activeTasks
                    .Where(t => !string.IsNullOrWhiteSpace(t.Id))
                    .Select(t => t.Id)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to snapshot Flowable active tasks before notification. ProcessInstanceId={ProcessInstanceId}",
                    processInstanceId);
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private async Task<FlowableTask> ResolveTaskByIdAsync(
            string taskId,
            string expectedProcessInstanceId,
            string operatorId)
        {
            var task = await _taskService.GetTaskAsync(taskId);

            if (task == null)
                throw new BusinessException($"任务不存在: {taskId}");
            if (task.ProcessInstanceId != expectedProcessInstanceId)
                throw new BusinessException($"任务 [{taskId}] 不属于当前业务流程，禁止操作");

            var isAssignee = string.Equals(task.Assignee, operatorId,
                StringComparison.OrdinalIgnoreCase);

            if (!isAssignee)
            {
                var candidates = await _taskService.GetCandidateUsersAsync(taskId);
                var isCandidate = candidates.Any(c =>
                    string.Equals(c, operatorId, StringComparison.OrdinalIgnoreCase));
                if (!isCandidate)
                    throw new BusinessException(
                        $"操作人 [{operatorId}] 不是任务 [{taskId}] 的处理人，禁止操作");
            }

            return task;
        }

        private async Task<FlowableTask> FindTaskForOperatorAsync(
            string processInstanceId,
            string operatorId)
        {
            var activeTasks = await _taskService.QueryTasksAsync(new FlowableTaskQuery
            {
                ProcessInstanceId = processInstanceId
            });

            if (!activeTasks.Any())
                throw new BusinessException("该流程下当前没有待办任务，流程可能已结束");

            var assigneeTask = activeTasks.FirstOrDefault(t =>
                string.Equals(t.Assignee, operatorId, StringComparison.OrdinalIgnoreCase));
            if (assigneeTask != null) return assigneeTask;

            var candidateChecks = activeTasks.Select(async task =>
            {
                var candidates = await _taskService.GetCandidateUsersAsync(task.Id);
                return candidates.Any(c =>
                    string.Equals(c, operatorId, StringComparison.OrdinalIgnoreCase))
                    ? task : null;
            });

            var candidateResults = await Task.WhenAll(candidateChecks);
            var matchedTasks = candidateResults.Where(t => t != null).ToList();

            if (!matchedTasks.Any())
                throw new BusinessException(
                    $"操作人 [{operatorId}] 在此流程下没有待办任务");

            if (matchedTasks.Count > 1)
            {
                _logger.LogError(
                    "操作人 [{OperatorId}] 在流程 [{ProcessInstanceId}] 下找到 {Count} 个候选任务，" +
                    "取第一个处理。建议并行场景下前端传入 taskId 明确指定",
                    operatorId, processInstanceId, matchedTasks.Count);
                throw new BusinessException(
                       $"操作人 [{operatorId}] 在流程 [{processInstanceId}] 下找到 {matchedTasks.Count} 个候选任务，" +
                    "取第一个处理。并行场景下前端传入 taskId 必须明确指定");
            }


            return matchedTasks.First();
        }

        private async Task WriteReassignAuditRecordSafeAsync(
            ProcessMetadataDocument metadata,
            FlowableTask task,
            ReassignTaskRequest request,
            string operatorId,
            WorkflowTaskAction? action)
        {
            try
            {
                string nodeSemantic = null;
                string pageCode = null;
                try
                {
                    var semanticMap = await _slotConfigProvider
                        .GetNodeSemanticMapAsync(
                            metadata.ProcessDefinitionKey,
                            metadata.ProcessDefinitionVersion);
                    semanticMap.TryGetValue(task.TaskDefinitionKey, out var nodeInfo);
                    nodeSemantic = nodeInfo?.NodeSemantic;
                    pageCode     = nodeInfo?.PageCode;
                }
                catch { }

                var auditRecord = new ProcessAuditRecord
                {
                    Id                = action?.ActionId ?? Guid.NewGuid().ToString(),
                    ProcessInstanceId = metadata.ProcessInstanceId,
                    BusinessId        = metadata.BusinessId,
                    BusinessType      = metadata.BusinessType,
                    TaskId            = task.Id,
                    TaskDefinitionKey = task.TaskDefinitionKey,
                    NodeName          = task.Name,
                    NodeSemantic      = nodeSemantic,
                    PageCode          = pageCode,
                    Action            = "reassign",
                    OperatorId        = operatorId,
                    OperatorName      = AuditOperatorName(metadata, operatorId, action),
                    Comment           = string.IsNullOrWhiteSpace(request.Reason)
                                        ? $"转派给 {string.Join(",", request.NewAssignees)}"
                                        : $"{request.Reason}（转派给 {string.Join(",", request.NewAssignees)}）",
                    OperatedAt        = DateTime.UtcNow,
                    SlotSelections    = new List<SlotSelectionRecord>()
                };

                await _esService.IndexAuditRecordAsync(auditRecord);

                _logger.LogInformation(
                    "转派审计记录写入成功: TaskId={TaskId}, NewAssignees=[{Assignees}]",
                    task.Id, string.Join(",", request.NewAssignees));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "转派审计记录写入失败（不影响转派结果）: TaskId={TaskId}, BusinessId={BusinessId}",
                    task.Id, metadata.BusinessId);
            }
        }

        private async Task WriteAuditRecordSafeAsync(
            ProcessMetadataDocument metadata,
            FlowableTask task,
            CompleteTaskRequest request,
            string operatorId,
            List<SlotSelectionSnapshot> slotSnapshots,
            WorkflowTaskAction? action,
            string rejectTargetNodeKey = null)
        {
            try
            {
                string nodeSemantic = null;
                string pageCode = null;

                try
                {
                    var semanticMap = await _slotConfigProvider
                        .GetNodeSemanticMapAsync(
                            metadata.ProcessDefinitionKey,
                            metadata.ProcessDefinitionVersion);
                    semanticMap.TryGetValue(task.TaskDefinitionKey, out var nodeInfo);
                    nodeSemantic = nodeInfo?.NodeSemantic;
                    pageCode     = nodeInfo?.PageCode;
                }
                catch { }

                var auditRecord = new ProcessAuditRecord
                {
                    Id = action?.ActionId ?? Guid.NewGuid().ToString(),
                    ProcessInstanceId = metadata.ProcessInstanceId,
                    BusinessId = metadata.BusinessId,
                    BusinessType = metadata.BusinessType,
                    TaskId = task.Id,
                    TaskDefinitionKey = task.TaskDefinitionKey,
                    NodeName = task.Name,
                    NodeSemantic = nodeSemantic,
                    PageCode = pageCode,
                    Action = request.Action == ApprovalAction.Approve
                                        ? "approve" : "reject",
                    OperatorId = operatorId,
                    OperatorName = AuditOperatorName(metadata, operatorId, action),
                    Comment = request.Comment,
                    RejectReason = request.RejectReason,
                    RejectCode = request.RejectCode,
                    RejectTargetNodeKey = rejectTargetNodeKey,
                    OperatedAt = DateTime.UtcNow,
                    SlotSelections = slotSnapshots.Select(s => new SlotSelectionRecord
                    {
                        SlotKey = s.SlotKey,
                        Label = s.Label,
                        Users = s.Users
                    }).ToList(),
                };

                await _esService.IndexAuditRecordAsync(auditRecord);

                _logger.LogInformation(
                    "审计记录写入成功: TaskId={TaskId}, Action={Action}",
                    task.Id, auditRecord.Action);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "审计记录写入失败（不影响流程）: TaskId={TaskId}, BusinessId={BusinessId}",
                    task.Id, metadata.BusinessId);
            }
        }

        /// <summary>
        /// 评估本次提交是否有人员越出推荐范围
        ///
        /// 判定规则：
        ///   - 只对 RestrictToRecommended = true 的 slot 做越界判定
        ///   - RestrictToRecommended = false 的 slot 直接跳过（不适用）
        ///   - 无推荐人快照时整体返回 null（不适用）
        ///
        /// 流程中心不拦截越界提交，只记录审计标记
        /// 日志关键字 [RECOMMEND_RANGE_EXCEEDED] 用于运维告警
        /// </summary>
        private async Task<ProcessMetadataDocument> GetExecutionMetadataAsync(
            string businessId)
        {
            if (!_dm8Options.Enabled)
            {
                return await _esService.GetProcessMetadataByBusinessIdAsync(businessId)
                       ?? throw new BusinessException(
                           $"未找到业务 ID 对应的运行中流程: {businessId}");
            }

            var binding = await _reliabilityStore.GetBusinessByBusinessIdAsync(
                businessId);
            if (binding == null
                || string.IsNullOrWhiteSpace(binding.ProcessInstanceId)
                || binding.FlowState is not ("running" or "reconcile_required"))
                throw new BusinessException(
                    $"DM8 中未找到可执行的流程绑定: {businessId}",
                    "PROCESS_BINDING_NOT_EXECUTABLE");

            var projection = new ProcessMetadataDocument
            {
                Id = binding.ProcessInstanceId,
                BusinessId = binding.BusinessId,
                RequestId = binding.RequestId,
                ApprovalRound = binding.ApprovalRound,
                BusinessType = binding.BusinessType,
                BusinessTitle = binding.BusinessTitle,
                CreatedBy = binding.CreatedBy,
                CreatedByName = binding.CreatedByName,
                CreatedTime = binding.CreatedAt,
                CompletedTime = binding.CompletedAt,
                ProcessInstanceId = binding.ProcessInstanceId,
                ProcessDefinitionKey = binding.ProcessDefinitionKey,
                ProcessDefinitionVersion = binding.ProcessDefinitionVersion,
                Status = binding.FlowState,
                Callback = DeserializeCallbackConfigSnapshot(binding.CallbackConfigSnapshot),
                RecommendedAssigneesSnapshot =
                    DeserializeRecommendedSnapshot(
                        binding.RecommendedAssigneesSnapshot),
                NodeDescriptionsSnapshot =
                    DeserializeNodeDescriptionsSnapshot(
                        binding.NodeDescriptionsSnapshot),
                NodeSemanticMap =
                    new Dictionary<string, NodeSemanticInfo>()
            };
            return projection;
        }

        private static CallbackMetadata? DeserializeCallbackConfigSnapshot(string? snapshot)
        {
            if (string.IsNullOrWhiteSpace(snapshot))
                return null;
            var parsed = JsonSerializer.Deserialize<CallbackMetadata>(
                snapshot,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return string.IsNullOrWhiteSpace(parsed?.Url) ? null : parsed;
        }

        private static Dictionary<string, List<string>>
            DeserializeRecommendedSnapshot(string? snapshot)
        {
            if (string.IsNullOrWhiteSpace(snapshot))
                return new Dictionary<string, List<string>>(
                    StringComparer.OrdinalIgnoreCase);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(
                snapshot);
            return parsed == null
                ? new Dictionary<string, List<string>>(
                    StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, List<string>>(
                    parsed,
                    StringComparer.OrdinalIgnoreCase);
        }

        private static List<NodeDescriptionSnapshot>
            DeserializeNodeDescriptionsSnapshot(string? snapshot)
        {
            if (string.IsNullOrWhiteSpace(snapshot))
                return new List<NodeDescriptionSnapshot>();
            return JsonSerializer.Deserialize<List<NodeDescriptionSnapshot>>(snapshot)
                   ?? new List<NodeDescriptionSnapshot>();
        }

        private async Task<WorkflowTaskAction?> PrepareActionAsync(
            ProcessMetadataDocument metadata,
            FlowableTask task,
            string actionType,
            string operatorId,
            object request)
        {
            if (!_dm8Options.Enabled)
                return null;

            var idempotencyKey = $"task:{actionType}:{task.Id}";
            return await _reliabilityStore.PrepareTaskActionAsync(
                new PrepareTaskActionCommand
                {
                    ActionId = StableId(idempotencyKey),
                    IdempotencyKey = idempotencyKey,
                    BusinessId = metadata.BusinessId,
                    ProcessInstanceId = metadata.ProcessInstanceId,
                    TaskId = task.Id,
                    TaskDefinitionKey = task.TaskDefinitionKey,
                    NodeName = task.Name,
                    ActionType = actionType,
                    OperatorId = operatorId,
                    OperatorName = AuditOperatorName(metadata, operatorId),
                    RequestJson = JsonSerializer.Serialize(request)
                });
        }

        private async Task MarkActionResultAsync(
            WorkflowTaskAction? action,
            string resultState,
            string flowableResult,
            string? error)
        {
            if (action == null)
                return;
            await _reliabilityStore.MarkTaskActionResultAsync(
                action.ActionId,
                resultState,
                flowableResult,
                error);
        }

        private static string StableId(string value)
            => Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(value)))
                .ToLowerInvariant();

        private string? AuditOperatorName(
            ProcessMetadataDocument metadata, string operatorId, WorkflowTaskAction? action = null)
        {
            var actionName = string.Equals(operatorId, action?.OperatorId, StringComparison.OrdinalIgnoreCase)
                ? action?.OperatorName
                : null;
            var authenticatedName = string.Equals(operatorId, _currentUser?.UserId, StringComparison.OrdinalIgnoreCase)
                ? _currentUser?.UserName
                : null;
            return WorkflowAuditHistory.FirstValue(
                actionName, authenticatedName, WorkflowDisplayNames.Get(operatorId, null, metadata));
        }

        private async Task<T> WithExecutionLockAsync<T>(string? lockScope, Func<Task<T>> execute)
        {
            if (_executionLock == null || string.IsNullOrWhiteSpace(lockScope)) return await execute();
            var key = "workflow-execute:" + StableId(lockScope.ToUpperInvariant());
            var token = Guid.NewGuid().ToString("N");
            bool acquired;
            try
            {
                acquired = await _executionLock.TryAcquireAsync(key, token, TimeSpan.FromMinutes(2));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Redis 流程办理锁不可用，降级为 DM8 幂等与引擎乐观锁继续执行。Scope={Scope}", lockScope);
                return await execute();
            }

            if (!acquired)
                throw new BusinessException("当前流程正在执行另一项操作，请刷新后重试。", "WORKFLOW_ACTION_BUSY");
            try { return await execute(); }
            finally
            {
                try { await _executionLock.ReleaseAsync(key, token); }
                catch (Exception ex) { _logger.LogWarning(ex, "释放流程办理锁失败，锁将自动到期。"); }
            }
        }

        private string ResolveOperatorId(string? requestEmployeeId)
        {
            if (_jwtOptions.AllowDelegatedOperator && !string.IsNullOrWhiteSpace(requestEmployeeId))
                return requestEmployeeId.Trim();

            var operatorId = _currentUser.UserId;
            if (string.IsNullOrWhiteSpace(operatorId))
                throw new BusinessException("无法确定操作人，请先完成认证");
            if (!string.IsNullOrWhiteSpace(requestEmployeeId)
                && !string.Equals(requestEmployeeId, operatorId, StringComparison.OrdinalIgnoreCase))
                throw new BusinessException("操作人须与当前登录用户一致。", "OPERATOR_MISMATCH");

            return operatorId;
        }
    }
}
