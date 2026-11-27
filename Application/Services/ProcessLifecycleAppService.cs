using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using FlowableWrapper.Application.Dtos;
using FlowableWrapper.Application.Slots;
using FlowableWrapper.Configuration;
using FlowableWrapper.Domain.Abstractions;
using FlowableWrapper.Domain.ElasticSearch;
using FlowableWrapper.Domain.Flowable;
using FlowableWrapper.Domain.Reliability;
using FlowableWrapper.Domain.Services;
using FlowableWrapper.Infrastructure.Caching;
using FlowableWrapper.Infrastructure.Flowable;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using process.Domain.DistributedLock;

namespace FlowableWrapper.Application.Services
{
    /// <summary>
    /// 流程生命周期服务
    ///
    /// 职责（严格边界）：
    ///   ✔ 启动流程
    ///   ✔ 终止流程
    ///
    /// 核心设计约束：
    ///   原则3 — InitialSlotSelections 转换为变量后随 StartProcess 一次性传入
    ///            Flowable 启动时自动 assign 首节点任务，框架不补 SetAssignee
    ///   原则2 — 无 complete 后补 assignee、无轮询、无 PendingNextNode
    ///
    /// 最终一致性说明：
    ///   先调 Flowable 拿到 processInstanceId，再写 ES
    ///   若 ES 写入失败：记录错误日志 + 抛异常，流程已在 Flowable 中运行
    ///   这是已知的最终一致性窗口，通过监控告警兜底，不尝试回滚 Flowable
    /// </summary>
    public class ProcessLifecycleAppService
    {
        private static readonly ConcurrentDictionary<string, Lazy<Task<FlowableProcessDefinition>>>
            LatestDefinitionRequests = new(StringComparer.OrdinalIgnoreCase);

        private readonly IFlowableRuntimeService _runtimeService;
        private readonly IFlowableTaskService _taskService;
        private readonly IFlowableRepositoryService _repositoryService;
        private readonly IElasticSearchService _esService;
        private readonly IProcessSlotConfigProvider _slotConfigProvider;
        private readonly ICurrentUser _currentUser;
        private readonly BusinessTypeProcessMapping _businessTypeMapping;
        private readonly FlowableOptions _flowableOptions;
        private readonly ILogger<ProcessLifecycleAppService> _logger;
        private readonly IDistributedLockService _distributedLockService;
        private readonly IWorkflowReliabilityStore _reliabilityStore;
        private readonly Dm8Options _dm8Options;
        private readonly WorkflowDefinitionCache? _definitionCache;
        private readonly JwtOptions _jwtOptions;

        public ProcessLifecycleAppService(
            IFlowableRuntimeService runtimeService,
            IFlowableTaskService taskService,
            IFlowableRepositoryService repositoryService,
            IElasticSearchService esService,
            IProcessSlotConfigProvider slotConfigProvider,
            ICurrentUser currentUser,
            IOptions<BusinessTypeProcessMapping> businessTypeMapping,
            IOptions<FlowableOptions> flowableOptions,
            ILogger<ProcessLifecycleAppService> logger,
            IDistributedLockService distributedLockService,
            IWorkflowReliabilityStore reliabilityStore,
            IOptions<Dm8Options> dm8Options,
            WorkflowDefinitionCache? definitionCache = null,
            IOptions<JwtOptions>? jwtOptions = null)
        {
            _runtimeService       = runtimeService;
            _taskService          = taskService;
            _repositoryService    = repositoryService;
            _esService            = esService;
            _slotConfigProvider   = slotConfigProvider;
            _currentUser          = currentUser;
            _businessTypeMapping  = businessTypeMapping.Value;
            _flowableOptions      = flowableOptions.Value;
            _logger               = logger;
            _distributedLockService = distributedLockService;
            _reliabilityStore = reliabilityStore;
            _dm8Options = dm8Options.Value;
            _definitionCache = definitionCache;
            _jwtOptions = jwtOptions?.Value ?? new JwtOptions();
        }

        // ═══════════════════════════════════════════════════════════
        // StartProcessAsync
        // ═══════════════════════════════════════════════════════════

        /// <summary>
        /// 启动流程
        ///
        /// 执行步骤：
        ///   1. 参数校验
        ///   2. businessType → processDefinitionKey 映射
        ///   3. 查首节点 Slot 定义，将 InitialSlotSelections 转换为 Flowable 变量
        ///   3b. 将 AssigneeContract 展开为推荐人快照，不生成 Flowable 变量
        ///   4. 注入框架内置变量（frameworkCallbackUrl / businessId / processDefinitionKey）
        ///   5. 调 Flowable StartProcessInstance（变量已含首节点 assignee，Flowable 自动绑定）
        ///   6. 写 ES ProcessMetadataDocument
        ///   7. 查首任务信息（用于响应，让调用方减少一次 RTT）
        ///   8. 从 ES nodeSemanticMap 补充首任务的 nodeSemantic / pageCode
        /// </summary>
        public async Task<StartProcessResponse> StartProcessAsync(StartProcessRequest request)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));

            if (string.IsNullOrWhiteSpace(request.BusinessType))
                throw new BusinessException("businessType 不能为空");

            if (string.IsNullOrWhiteSpace(request.BusinessId))
                throw new BusinessException("businessId 不能为空");
            if (!_dm8Options.Enabled)
                throw new BusinessException(
                    "生产化流程启动要求启用 DM8 幂等与状态门禁",
                    "DM8_RELIABILITY_REQUIRED");

            if (string.IsNullOrWhiteSpace(request.RequestId))
            {
                if (_jwtOptions.AllowDelegatedOperator)
                    request.RequestId = $"auto-{StableId(request.BusinessId)[..12]}-{Guid.NewGuid():N}";
                else
                    throw new BusinessException("requestId 不能为空", "REQUEST_ID_REQUIRED");
            }
            request.RequestId = request.RequestId.Trim();
            if (request.RequestId.Length > 200)
                throw new BusinessException("requestId 长度不能超过 200");

            var createdBy = _currentUser.UserId;
            if (string.IsNullOrWhiteSpace(createdBy))
                throw new BusinessException("无法确定当前操作人，请先完成登录");
            var createdByName = string.IsNullOrWhiteSpace(request.UserName)
                ? _currentUser.UserName
                : request.UserName.Trim();
            if (string.IsNullOrWhiteSpace(createdByName) && _jwtOptions.AllowDelegatedOperator)
                createdByName = createdBy;
            if (string.IsNullOrWhiteSpace(createdByName) || createdByName.Length > 128)
                throw new BusinessException(
                    "无法确定发起人姓名，请传入 userName 或检查 JWT 姓名字段",
                    "STARTER_NAME_REQUIRED");

            var lockKey = $"flow:start:{request.BusinessId}";
            var lockValue = Guid.NewGuid().ToString("N");
            var lockAcquired = false;
            try
            {
                lockAcquired = await _distributedLockService.TryAcquireAsync(
                    lockKey,
                    lockValue,
                    TimeSpan.FromSeconds(30));
            }
            catch (Exception ex) when (_dm8Options.Enabled)
            {
                _logger.LogWarning(
                    ex,
                    "Redis advisory lock is unavailable; continuing with DM8 uniqueness. BusinessId={BusinessId}",
                    request.BusinessId);
                // Redis is a performance guard only. DM8's unique BUSINESS_ID
                // constraint remains the final duplicate-start arbiter.
                lockAcquired = true;
            }

            if (!lockAcquired)
            {
                _logger.LogWarning(
                    "获取流程启动锁失败，疑似重复提交: BusinessId={BusinessId}, CreatedBy={CreatedBy}",
                    request.BusinessId,
                    createdBy);

                throw new BusinessException(
                    $"业务 [{request.BusinessId}] 正在启动流程中，请勿重复提交");
            }

            try
            {
                // 2. businessType -> processDefinitionKey
                var processDefinitionKey = _businessTypeMapping.GetProcessDefinitionKey(
                    request.BusinessType);

                if (string.IsNullOrWhiteSpace(processDefinitionKey))
                    throw new BusinessException(
                        $"businessType [{request.BusinessType}] 未配置对应的流程定义");

                var latestDefinition = await GetLatestProcessDefinitionSingleFlightAsync(
                    processDefinitionKey);
                if (latestDefinition == null)
                    throw new BusinessException(
                        $"流程定义 [{processDefinitionKey}] 不存在",
                        "PROCESS_DEFINITION_NOT_FOUND");

                var activeDefinition = _definitionCache != null
                    ? await _definitionCache.GetOrLoadDefinitionConfigAsync(
                        processDefinitionKey,
                        latestDefinition.Version,
                        () => _reliabilityStore.GetDefinitionConfigAsync(
                            processDefinitionKey,
                            latestDefinition.Version))
                    : await _reliabilityStore.GetDefinitionConfigAsync(
                        processDefinitionKey,
                        latestDefinition.Version);
                if (activeDefinition == null
                    || !string.Equals(
                        activeDefinition.ProcessDefinitionId,
                        latestDefinition.Id,
                        StringComparison.Ordinal))
                {
                    throw new BusinessException(
                        $"流程定义 [{processDefinitionKey}] 版本 [{latestDefinition.Version}] 尚未完成 ACTIVE 门禁，禁止启动实例",
                        "PROCESS_DEFINITION_NOT_ACTIVE");
                }

                var startRequestHash = StableId(JsonSerializer.Serialize(
                    new
                    {
                        request.RequestId,
                        request.BusinessId,
                        request.BusinessType,
                        request.BusinessTitle,
                        request.NodeAssignments,
                        request.BusinessVariables,
                        request.Callback
                    }));
                var startAction = await _reliabilityStore
                    .PrepareTaskActionAsync(
                        new PrepareTaskActionCommand
                        {
                            ActionId = Guid.NewGuid().ToString("N"),
                            IdempotencyKey =
                                $"process-start:{StableId(request.BusinessId)[..24]}:{request.RequestId}",
                            BusinessId = request.BusinessId,
                            ProcessInstanceId =
                                $"pending:{StableId($"{request.BusinessId}:{request.RequestId}")[..32]}",
                            TaskDefinitionKey = processDefinitionKey,
                            ActionType = "process_start",
                            OperatorId = createdBy,
                            OperatorName = createdByName,
                            RequestJson = startRequestHash
                        });
                if (!string.Equals(
                        startAction.BusinessId,
                        request.BusinessId,
                        StringComparison.Ordinal)
                    || !string.Equals(
                        startAction.RequestJson,
                        startRequestHash,
                        StringComparison.Ordinal))
                {
                    throw new BusinessException(
                        $"requestId [{request.RequestId}] 已用于其他流程启动请求",
                        "PROCESS_START_REQUEST_CONFLICT");
                }

                var existingRequestBinding = await _reliabilityStore
                    .GetBusinessByRequestIdAsync(
                        request.BusinessId,
                        request.RequestId);
                if (existingRequestBinding != null)
                    return await ResolveExistingStartAsync(
                        request.BusinessId, startAction, existingRequestBinding);

                var existingBinding = await _reliabilityStore
                    .GetBusinessByBusinessIdAsync(request.BusinessId);
                if (existingBinding != null)
                {
                    if (IsActive(existingBinding.FlowState))
                        throw new BusinessException(
                            $"业务 [{request.BusinessId}] 已存在运行中流程，不能再次发起",
                            "BUSINESS_PROCESS_ALREADY_RUNNING");
                }

                _logger.LogInformation(
                    "开始启动流程: BusinessType={BusinessType}, ProcessDefinitionKey={ProcessDefinitionKey}, BusinessId={BusinessId}, CreatedBy={CreatedBy}",
                    request.BusinessType,
                    processDefinitionKey,
                    request.BusinessId,
                    createdBy);

                int? startDefinitionVersion = null;
                if (_dm8Options.Enabled)
                {
                    startDefinitionVersion = latestDefinition.Version;
                }

                var nodeMap = await _slotConfigProvider.GetNodeSemanticMapAsync(processDefinitionKey, startDefinitionVersion);
                WorkflowNextStepAppService.CheckBusinessVariables(request.BusinessVariables, nodeMap);
                var contractSnapshot = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                var nodeDescriptionsSnapshot = new List<NodeDescriptionSnapshot>();
                var assignedVariables = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var (nodeId, input) in request.NodeAssignments ?? new())
                {
                    if (input == null || !nodeMap.TryGetValue(nodeId, out var node))
                        throw new BusinessException($"未找到人员配置对应的节点 [{nodeId}]。", "ASSIGNMENT_NODE_UNKNOWN");
                    var candidates = WorkflowNextStepAppService.ValidateUsers(nodeId, input.Candidates, Array.Empty<string>(), false, true, false);
                    contractSnapshot[nodeId] = candidates;
                    if (!string.IsNullOrWhiteSpace(input.Description))
                        nodeDescriptionsSnapshot.Add(new() { RoleKey = nodeId, Description = input.Description.Trim() });
                    if (input.DefaultUsers?.Count > 0)
                    {
                        var assignee = node.Assignment ?? throw new BusinessException($"节点 [{nodeId}] 未绑定可写入的人员变量。", "ASSIGNMENT_BINDING_REQUIRED");
                        var users = WorkflowNextStepAppService.ValidateUsers(assignee.Label, input.DefaultUsers, candidates,
                            node.RestrictToRecommended, assignee.Mode == "multiple", true);
                        assignedVariables[assignee.VariableName] = assignee.Mode == "multiple" ? users : users[0];
                    }
                }

                XDocument model;
                if (_definitionCache != null)
                {
                    var cachedBpmn = await _definitionCache.GetOrLoadBpmnAsync(
                        latestDefinition.Id,
                        () => _repositoryService.GetBpmnXmlByDefinitionIdAsync(latestDefinition.Id));
                    model = cachedBpmn.Document;
                }
                else
                {
                    var modelXml = await _repositoryService.GetBpmnXmlByDefinitionIdAsync(latestDefinition.Id);
                    model = WorkflowArtifactCompiler.Parse(modelXml);
                }
                if (WorkflowArtifactCompiler.ReadEmbeddedConfiguration(model) == null)
                    throw new BusinessException("请先以节点策略重新发布此流程。", "WORKFLOW_REPUBLISH_REQUIRED");
                var variablesAtStart = BuildStartVariables(request, processDefinitionKey, assignedVariables, createdBy);
                var startEvents = model.Root!.Element(WorkflowArtifactCompiler.Bpmn + "process")!
                    .Elements(WorkflowArtifactCompiler.Bpmn + "startEvent").ToList();
                if (startEvents.Count == 1)
                {
                    var entry = WorkflowNextStepResolver.Resolve(model, (string)startEvents[0].Attribute("id")!, variablesAtStart);
                    if (!entry.Resolved)
                        throw new BusinessException(entry.Message, "WORKFLOW_START_PATH_UNRESOLVED");
                    foreach (var next in entry.NextNodes)
                        if (nodeMap.TryGetValue(next.Id, out var node) && node.Assignment != null
                            && !assignedVariables.ContainsKey(node.Assignment.VariableName))
                            throw new BusinessException($"请在发起时给首个待办 [{next.Name}] 指定办理人。", "INITIAL_ASSIGNEE_REQUIRED");
                }
                var reservation = await _reliabilityStore.ReserveBusinessAsync(
                    new ReserveBusinessCommand
                    {
                        BusinessId = request.BusinessId,
                        RequestId = request.RequestId,
                        BusinessType = request.BusinessType,
                        ProcessDefinitionKey = processDefinitionKey,
                        BusinessTitle = request.BusinessTitle?.Trim(),
                        CreatedBy = createdBy,
                        CreatedByName = createdByName,
                        RecommendedAssigneesSnapshot =
                            JsonSerializer.Serialize(contractSnapshot),
                        NodeDescriptionsSnapshot =
                            JsonSerializer.Serialize(nodeDescriptionsSnapshot),
                        CallbackConfigSnapshot = request.Callback == null
                            ? null
                            : JsonSerializer.Serialize(request.Callback)
                    });
                if (!reservation.Created)
                {
                    if (string.Equals(reservation.Instance.RequestId, request.RequestId,
                            StringComparison.Ordinal))
                        return await ResolveExistingStartAsync(
                            request.BusinessId, startAction, reservation.Instance);
                    throw new BusinessException(
                        $"业务 [{request.BusinessId}] 已存在运行中流程，不能再次发起",
                        "BUSINESS_PROCESS_ALREADY_RUNNING");
                }

                // 4. 构建启动变量
                var variables = variablesAtStart;

                // 5. 调用 Flowable 启动流程
                FlowableProcessInstance processInstance;
                try
                {
                    processInstance = await _runtimeService.StartProcessInstanceByKeyAsync(
                        processDefinitionKey,
                        request.BusinessId,
                        variables);
                }
                catch (Exception ex)
                {
                    if (_dm8Options.Enabled)
                    {
                        await _reliabilityStore.MarkBusinessFlowStateAsync(
                            request.BusinessId,
                            "reconcile_required");
                        await _reliabilityStore.MarkTaskActionResultAsync(
                            startAction.ActionId,
                            "reconcile_required",
                            "flowable_unknown",
                            ex.Message);
                    }

                    _logger.LogError(
                        ex,
                        "Flowable 启动流程失败: ProcessDefinitionKey={ProcessDefinitionKey}, BusinessId={BusinessId}",
                        processDefinitionKey,
                        request.BusinessId);

                    throw new BusinessException(
                        $"启动流程失败: {ex.Message}",
                        "FLOWABLE_START_FAILED");
                }

                if (processInstance == null || string.IsNullOrWhiteSpace(processInstance.Id))
                {
                    if (_dm8Options.Enabled)
                    {
                        await _reliabilityStore.MarkBusinessFlowStateAsync(
                            request.BusinessId,
                            "reconcile_required");
                        await _reliabilityStore.MarkTaskActionResultAsync(
                            startAction.ActionId,
                            "reconcile_required",
                            "flowable_empty",
                            "Flowable returned an empty process instance.");
                    }
                    _logger.LogError(
                        "Flowable 启动流程返回空实例: ProcessDefinitionKey={ProcessDefinitionKey}, BusinessId={BusinessId}",
                        processDefinitionKey,
                        request.BusinessId);

                    throw new BusinessException("启动流程失败：未获取到流程实例 ID");
                }

                _logger.LogInformation(
                    "Flowable 流程启动成功: ProcessInstanceId={ProcessInstanceId}, BusinessId={BusinessId}",
                    processInstance.Id,
                    request.BusinessId);

                if (_dm8Options.Enabled)
                {
                    try
                    {
                        var resolvedDefinitionVersion =
                            ParseProcessDefinitionVersion(
                                processInstance.ProcessDefinitionId)
                            ?? startDefinitionVersion;
                        _logger.LogInformation(
                            "Binding started process to DM8. BusinessId={BusinessId}, ProcessDefinitionId={ProcessDefinitionId}, ResolvedVersion={ResolvedVersion}",
                            request.BusinessId,
                            processInstance.ProcessDefinitionId,
                            resolvedDefinitionVersion);
                        await _reliabilityStore.BindStartedProcessAsync(
                            request.BusinessId,
                            request.RequestId,
                            processInstance.Id,
                            resolvedDefinitionVersion);
                        await _reliabilityStore.MarkTaskActionResultAsync(
                            startAction.ActionId,
                            "applied",
                            "started",
                            null);
                    }
                    catch (Exception ex)
                    {
                        await _reliabilityStore.MarkBusinessFlowStateAsync(
                            request.BusinessId,
                            "reconcile_required");
                        await _reliabilityStore.MarkTaskActionResultAsync(
                            startAction.ActionId,
                            "reconcile_required",
                            "flowable_started_binding_failed",
                            ex.Message);
                        throw;
                    }
                }

                // 6. Write ES metadata
                var esDocument = BuildProcessMetadataDocument(
                    processInstance,
                    request,
                    processDefinitionKey,
                    createdBy,
                    reservation.Instance.CreatedByName ?? createdByName,
                    reservation.Instance.ApprovalRound,
                    contractSnapshot,
                    nodeDescriptionsSnapshot,
                    ParseProcessDefinitionVersion(
                        processInstance.ProcessDefinitionId)
                    ?? startDefinitionVersion);

                try
                {
                    await _esService.IndexProcessMetadataAsync(esDocument);
                    _logger.LogInformation(
                        "ES 元数据写入成功: ProcessInstanceId={ProcessInstanceId}",
                        processInstance.Id);
                }
                catch (Exception ex) when (_dm8Options.Enabled)
                {
                    _logger.LogWarning(
                        ex,
                        "[ES_WRITE_DEGRADED] Process started in Flowable and bound in DM8; ES metadata projection skipped. ProcessInstanceId={ProcessInstanceId}, BusinessId={BusinessId}",
                        processInstance.Id,
                        request.BusinessId);
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "[ES_WRITE_FAIL] Process started in Flowable but ES metadata write failed. Retrying once. ProcessInstanceId={ProcessInstanceId}, BusinessId={BusinessId}",
                        processInstance.Id,
                        request.BusinessId);

                    try
                    {
                        await Task.Delay(500);
                        await _esService.IndexProcessMetadataAsync(esDocument);

                        _logger.LogWarning(
                            "[ES_WRITE_RETRY_SUCCESS] ES metadata write retry succeeded. ProcessInstanceId={ProcessInstanceId}, BusinessId={BusinessId}",
                            processInstance.Id,
                            request.BusinessId);
                    }
                    catch (Exception retryEx)
                    {
                        _logger.LogCritical(
                            retryEx,
                            "[ES_WRITE_ORPHAN] Process instance exists in Flowable but ES metadata write failed twice. ProcessInstanceId={ProcessInstanceId}, BusinessId={BusinessId}",
                            processInstance.Id,
                            request.BusinessId);

                        throw new BusinessException(
                            $"Process started (ProcessInstanceId={processInstance.Id}), but metadata write failed. Please repair ES metadata.",
                            "PROCESS_METADATA_INDEX_ORPHAN");
                    }
                }

                // The instance and DM8 binding are the durable start result.
                // First-task data is optional response enrichment. Querying it here added
                // another Flowable round trip per start and could hold a successful start
                // response for the full HTTP timeout under load.
                return new StartProcessResponse
                {
                    ProcessInstanceId = processInstance.Id,
                    BusinessId = request.BusinessId
                };
            }
            finally
            {
                if (lockAcquired)
                {
                    try
                    {
                        await _distributedLockService.ReleaseAsync(lockKey, lockValue);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(
                            ex,
                            "释放流程启动锁失败: LockKey={LockKey}, BusinessId={BusinessId}",
                            lockKey,
                            request.BusinessId);
                    }
                }
            }
        }

        private async Task<FlowableProcessDefinition> GetLatestProcessDefinitionSingleFlightAsync(
            string processDefinitionKey)
        {
            var lazyRequest = LatestDefinitionRequests.GetOrAdd(
                processDefinitionKey,
                _ => new Lazy<Task<FlowableProcessDefinition>>(
                    () => _repositoryService.GetLatestProcessDefinitionByKeyAsync(
                        processDefinitionKey),
                    LazyThreadSafetyMode.ExecutionAndPublication));
            try
            {
                return await lazyRequest.Value;
            }
            finally
            {
                LatestDefinitionRequests.TryRemove(
                    new KeyValuePair<string, Lazy<Task<FlowableProcessDefinition>>>(
                        processDefinitionKey,
                        lazyRequest));
            }
        }

        // ═══════════════════════════════════════════════════════════
        // TerminateProcessAsync
        // ═══════════════════════════════════════════════════════════

        /// <summary>
        /// 终止流程（管理员强制终止）
        ///
        /// 执行步骤：
        ///   1. 从 ES 查流程元数据
        ///   2. 调 Flowable DeleteProcessInstance
        ///   3. 更新 ES status = terminated
        ///
        /// 注意：终止是不可逆操作，不写 ProcessAuditRecord（非审批动作）
        /// </summary>
        public async Task TerminateProcessAsync(TerminateProcessRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrWhiteSpace(request.BusinessId))
                throw new BusinessException("businessId 不能为空");
            if (string.IsNullOrWhiteSpace(request.Reason))
                throw new BusinessException("reason 不能为空");

            _logger.LogInformation(
                "终止流程: BusinessId={BusinessId}, Reason={Reason}",
                request.BusinessId, request.Reason);

            WorkflowBusinessInstance? binding = null;
            ProcessMetadataDocument? metadata = null;
            if (_dm8Options.Enabled)
            {
                binding = await _reliabilityStore.GetBusinessByBusinessIdAsync(
                    request.BusinessId);
                if (binding == null
                    || string.IsNullOrWhiteSpace(binding.ProcessInstanceId))
                    throw new BusinessException(
                        $"DM8 中未找到业务 ID 对应的流程绑定: {request.BusinessId}",
                        "PROCESS_BINDING_NOT_FOUND");
            }
            else
            {
                metadata = await _esService.GetProcessMetadataByBusinessIdAsync(
                    request.BusinessId);
                if (metadata == null)
                    throw new BusinessException(
                        $"未找到业务 ID 对应的运行中流程: {request.BusinessId}");
            }

            var processInstanceId =
                binding?.ProcessInstanceId ?? metadata!.ProcessInstanceId;
            if (!string.IsNullOrWhiteSpace(request.ProcessInstanceId)
                && !string.Equals(request.ProcessInstanceId, processInstanceId, StringComparison.Ordinal))
                throw new BusinessException("流程轮次已变化，请刷新后重新操作", "PROCESS_INSTANCE_CHANGED");
            if (!await ProcessOperationsAppService.GetActiveAsync(_runtimeService, processInstanceId))
                throw new BusinessException("该轮流程已结束或不存在，不能收回", "PROCESS_NOT_ACTIVE");
            WorkflowTaskAction? action = null;
            if (_dm8Options.Enabled)
            {
                var key = $"process:terminate:{processInstanceId}";
                action = await _reliabilityStore.PrepareTaskActionAsync(
                    new PrepareTaskActionCommand
                    {
                        ActionId = StableId(key),
                        IdempotencyKey = key,
                        BusinessId = request.BusinessId,
                        ProcessInstanceId = processInstanceId,
                        ActionType = "terminate",
                        OperatorId = _currentUser.UserId ?? "system",
                        OperatorName = _currentUser.UserName,
                        RequestJson = JsonSerializer.Serialize(request)
                    });
                if (action.ResultState == "applied")
                    return;
            }

            // 调 Flowable 删除流程实例
            try
            {
                await _runtimeService.DeleteProcessInstanceAsync(
                    processInstanceId, request.Reason);
                if (action != null)
                {
                    await _reliabilityStore.MarkTaskActionResultAsync(
                        action.ActionId, "applied", "deleted", null);
                    await _reliabilityStore.MarkBusinessFlowStateAsync(
                        request.BusinessId, "terminated");
                }
            }
            catch (Exception ex)
            {
                if (action != null)
                {
                    await _reliabilityStore.MarkTaskActionResultAsync(
                        action.ActionId,
                        "reconcile_required",
                        "unknown",
                        ex.Message);
                }
                throw;
            }

            // 更新 ES 状态
            try
            {
                await _esService.UpdateProcessStatusAsync(
                    processInstanceId,
                    "terminated",
                    DateTime.UtcNow);
            }
            catch when (_dm8Options.Enabled)
            {
                _logger.LogWarning(
                    "ES termination projection failed; DM8 action is authoritative. ProcessInstanceId={ProcessInstanceId}",
                    processInstanceId);
            }

            _logger.LogInformation(
                "流程已终止: ProcessInstanceId={ProcessInstanceId}",
                processInstanceId);
        }

        // ═══════════════════════════════════════════════════════════
        // 私有辅助方法
        // ═══════════════════════════════════════════════════════════

        private Dictionary<string, object> BuildStartVariables(
            StartProcessRequest request,
            string processDefinitionKey,
            Dictionary<string, object> slotVariables,
            string createdBy)
        {
            // 从业务变量开始（最低优先级）
            var variables = new Dictionary<string, object>(
                request.BusinessVariables ?? new Dictionary<string, object>());

            // Slot 转换变量覆盖业务变量
            foreach (var kv in slotVariables)
                variables[kv.Key] = kv.Value;

            // 框架内置变量（最高优先级，不可被覆盖）
            if (!string.IsNullOrWhiteSpace(_flowableOptions.FrameworkCallbackUrl))
            {
                variables["frameworkCallbackUrl"] = _flowableOptions.FrameworkCallbackUrl;
            }
            else
            {
                _logger.LogWarning(
                    "未配置 FrameworkCallbackUrl，流程完成后将不会触发回调");
            }

            variables["businessId"]           = request.BusinessId;
            variables["processDefinitionKey"] = processDefinitionKey;
            variables["starterAssignee"]      = createdBy;

            _logger.LogDebug(
                "启动变量构建完成: BusinessId={BusinessId}, 变量Keys=[{Keys}]",
                request.BusinessId, string.Join(", ", variables.Keys));

            return variables;
        }

        /// <summary>
        /// 构建 ES 流程元数据文档
        /// </summary>
        private ProcessMetadataDocument BuildProcessMetadataDocument(
            FlowableProcessInstance processInstance,
            StartProcessRequest request,
            string processDefinitionKey,
            string createdBy,
            string createdByName,
            int approvalRound,
            Dictionary<string, List<string>> contractSnapshot,
            List<NodeDescriptionSnapshot> nodeDescriptionsSnapshot,
            int? processDefinitionVersion)
        {
            CallbackMetadata callbackMetadata = null;
            if (request.Callback != null
                && !string.IsNullOrWhiteSpace(request.Callback.Url))
            {
                callbackMetadata = new CallbackMetadata
                {
                    Url            = request.Callback.Url,
                    TimeoutSeconds = request.Callback.TimeoutSeconds,
                    RetryCount     = request.Callback.RetryCount,
                    Headers        = request.Callback.Headers
                                     ?? new Dictionary<string, string>()
                };
            }

            return new ProcessMetadataDocument
            {
                Id                   = processInstance.Id,
                ProcessInstanceId    = processInstance.Id,
                ProcessDefinitionKey = processDefinitionKey,
                ProcessDefinitionVersion = processDefinitionVersion,
                BusinessId           = request.BusinessId,
                RequestId            = request.RequestId,
                ApprovalRound         = approvalRound,
                BusinessType         = request.BusinessType,
                BusinessTitle        = request.BusinessTitle?.Trim(),
                Status               = "running",
                CreatedBy            = createdBy,
                CreatedByName        = createdByName,
                CreatedTime          = DateTime.UtcNow,
                Callback             = callbackMetadata,
                // NodeSemanticMap 不在启动时写入
                // 它在部署 BPMN 时由 BpmnDeploymentAppService 写入 ProcessDefinitionSemanticDocument
                // 查询时从 ProcessDefinitionSemanticDocument 读取，不存在于实例文档中
                NodeSemanticMap      = new Dictionary<string, NodeSemanticInfo>(),
                RecommendedAssigneesSnapshot = contractSnapshot
                    ?? new Dictionary<string, List<string>>(),
                NodeDescriptionsSnapshot = nodeDescriptionsSnapshot
                    ?? new List<NodeDescriptionSnapshot>()
            };
        }

        private static int? ParseProcessDefinitionVersion(
            string processDefinitionId)
        {
            if (string.IsNullOrWhiteSpace(processDefinitionId))
                return null;
            var parts = processDefinitionId.Split(':');
            return parts.Length >= 3
                   && int.TryParse(parts[^2], out var version)
                ? version
                : null;
        }

        private async Task<StartProcessResponse> ResolveExistingStartAsync(
            string businessId,
            WorkflowTaskAction startAction,
            WorkflowBusinessInstance binding)
        {
            if (!string.IsNullOrWhiteSpace(binding.ProcessInstanceId))
            {
                // Only the already-applied action for the same requestId is an
                // idempotent replay. A newly prepared action represents an attempt
                // to reuse businessId and must never return the old process as success.
                if (!string.Equals(
                        startAction.ResultState,
                        "applied",
                        StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(
                        startAction.FlowableResult,
                        "started",
                        StringComparison.OrdinalIgnoreCase))
                {
                    throw new BusinessException(
                        $"业务 [{businessId}] 已启动过流程，businessId 不允许重复使用",
                        "BUSINESS_ID_ALREADY_USED");
                }

                var existingResponse = await BuildExistingStartResponseAsync(
                    businessId,
                    binding.ProcessInstanceId);
                return existingResponse;
            }

            if (binding.FlowState is "starting" or "reconcile_required")
            {
                var candidates = await _runtimeService
                    .QueryProcessInstancesByBusinessKeyAsync(businessId);
                if (candidates.Count == 1)
                {
                    var existing = candidates[0];
                    await _reliabilityStore.BindStartedProcessAsync(
                        businessId,
                        binding.RequestId,
                        existing.Id,
                        ParseProcessDefinitionVersion(
                            existing.ProcessDefinitionId));
                    var reconciledResponse =
                        await BuildExistingStartResponseAsync(
                            businessId,
                            existing.Id);
                    await _reliabilityStore.MarkTaskActionResultAsync(
                        startAction.ActionId,
                        "applied",
                        "started",
                        null);
                    return reconciledResponse;
                }

                if (candidates.Count > 1)
                {
                    await _reliabilityStore.MarkBusinessFlowStateAsync(
                        businessId,
                        "reconcile_required");
                    throw new BusinessException(
                        $"业务 [{businessId}] 在 Flowable 中存在多个运行实例，需要人工对账",
                        "PROCESS_RECONCILE_MULTIPLE_MATCHES");
                }
            }

            throw new BusinessException(
                $"Business [{businessId}] already has flow state [{binding.FlowState}].",
                "PROCESS_ALREADY_RESERVED");
        }

        private static bool IsActive(string flowState)
            => flowState is "starting" or "running" or "reconcile_required";

        private async Task<StartProcessResponse> BuildExistingStartResponseAsync(
            string businessId,
            string processInstanceId)
        {
            FlowableTask? firstTask = null;
            try
            {
                firstTask = (await _taskService.QueryTasksAsync(
                    new FlowableTaskQuery
                    {
                        ProcessInstanceId = processInstanceId,
                        Size = 1
                    })).FirstOrDefault();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Idempotent start response could not load current task. ProcessInstanceId={ProcessInstanceId}",
                    processInstanceId);
            }
            return new StartProcessResponse
            {
                BusinessId = businessId,
                ProcessInstanceId = processInstanceId,
                FirstTaskId = firstTask?.Id
            };
        }

        private static string StableId(string value)
            => Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(value)))
                .ToLowerInvariant();
    }
}
