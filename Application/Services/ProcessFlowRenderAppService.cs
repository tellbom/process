using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using FlowableWrapper.Application.Dtos;
using FlowableWrapper.Application.Slots;
using FlowableWrapper.Domain.Abstractions;
using FlowableWrapper.Domain.ElasticSearch;
using FlowableWrapper.Domain.Flowable;
using FlowableWrapper.Domain.Services;
using FlowableWrapper.Domain.Reliability;
using FlowableWrapper.Configuration;
using FlowableWrapper.Infrastructure.Caching;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FlowableWrapper.Application.Services
{
    /// <summary>
    /// 流程图渲染数据服务
    ///
    /// 职责：
    ///   将 BPMN XML 结构 + Flowable 执行态 + ES 审计记录
    ///   组装成 Flowgraph.vue 所需的 ProcessFlowRenderDto
    ///
    /// 设计原则：
    ///   - 严格只读，不写入任何数据
    ///   - 节点状态染色规则由本服务决定，前端只消费状态值
    ///   - 坐标从 BPMN DI 解析，无 DI 时返回 null（前端走 dagre 自动布局）
    ///   - 这是展示模块，不驱动任何流程行为
    /// </summary>
    public class ProcessFlowRenderAppService
    {
        private static readonly XNamespace BpmnNs = "http://www.omg.org/spec/BPMN/20100524/MODEL";
        private static readonly XNamespace BpmnDiNs = "http://www.omg.org/spec/BPMN/20100524/DI";
        private static readonly XNamespace DcNs = "http://www.omg.org/spec/DD/20100524/DC";
        private static readonly XNamespace DiNs = "http://www.omg.org/spec/DD/20100524/DI";
        private static readonly XNamespace FlowableNs = "http://flowable.org/bpmn";

        private readonly IElasticSearchService _esService;
        private readonly IFlowableTaskService _taskService;
        private readonly WorkflowAuditHistory _auditHistory;
        private readonly WorkflowDisplayNames _displayNames;
        private readonly IFlowableRepositoryService _repositoryService;
        private readonly IProcessSlotConfigProvider _slotConfigProvider;
        private readonly ILogger<ProcessFlowRenderAppService> _logger;
        private readonly IWorkflowReliabilityStore _reliabilityStore;
        private readonly Dm8Options _dm8Options;
        private readonly WorkflowCompletionState? _completionState;
        private readonly WorkflowDefinitionCache? _definitionCache;

        public ProcessFlowRenderAppService(
            IElasticSearchService esService,
            IFlowableTaskService taskService,
            WorkflowAuditHistory auditHistory,
            WorkflowDisplayNames displayNames,
            IFlowableRepositoryService repositoryService,
            IProcessSlotConfigProvider slotConfigProvider,
            ILogger<ProcessFlowRenderAppService> logger,
            IWorkflowReliabilityStore reliabilityStore,
            IOptions<Dm8Options> dm8Options,
            WorkflowCompletionState? completionState = null,
            WorkflowDefinitionCache? definitionCache = null)
        {
            _esService = esService;
            _taskService = taskService;
            _auditHistory = auditHistory;
            _displayNames = displayNames;
            _repositoryService = repositoryService;
            _slotConfigProvider = slotConfigProvider;
            _logger = logger;
            _reliabilityStore = reliabilityStore;
            _dm8Options = dm8Options.Value;
            _completionState = completionState;
            _definitionCache = definitionCache;
        }

        // ═══════════════════════════════════════════════════════════
        // GetFlowRenderAsync
        // ═══════════════════════════════════════════════════════════

        /// <summary>
        /// 获取流程图渲染数据
        /// </summary>
        public async Task<ProcessFlowRenderDto> GetFlowRenderAsync(string businessId, string? processInstanceId = null)
        {
            if (string.IsNullOrWhiteSpace(businessId))
                throw new BusinessException("businessId 不能为空");

            // ── 查流程元数据（兼容所有状态）──────────────────────
            ProcessMetadataDocument metadata;
            if (_dm8Options.Enabled)
            {
                var binding = string.IsNullOrWhiteSpace(processInstanceId)
                    ? await _reliabilityStore.GetBusinessByBusinessIdAsync(businessId)
                    : await _reliabilityStore.GetBusinessByProcessInstanceAsync(processInstanceId);
                if (binding == null || string.IsNullOrWhiteSpace(binding.ProcessInstanceId)
                    || !string.Equals(binding.BusinessId, businessId, StringComparison.OrdinalIgnoreCase))
                    throw new BusinessException("流程实例缺少 DM8 绑定", "PROCESS_BINDING_NOT_FOUND");
                ProcessMetadataDocument? projection = null;
                try
                {
                    projection = await _esService.GetProcessMetadataAsync(binding.ProcessInstanceId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "ES projection unavailable; flow render uses DM8 binding. BusinessId={BusinessId}",
                        businessId);
                }
                metadata = ProcessQueryAppService.MapBinding(binding, projection);
            }
            else
            {
                metadata = string.IsNullOrWhiteSpace(processInstanceId)
                    ? await GetMetadataAnyStatusAsync(businessId)
                    : await _esService.GetProcessMetadataAsync(processInstanceId);
                if (metadata == null || !string.Equals(metadata.BusinessId, businessId, StringComparison.OrdinalIgnoreCase))
                    throw new BusinessException("流程实例不存在或与业务 ID 不匹配", "PROCESS_INSTANCE_NOT_FOUND");
            }

            // ── 并行获取所需数据 ───────────────────────────────────
            var activeTasksTask = _taskService.QueryTasksAsync(new FlowableTaskQuery
            {
                ProcessInstanceId = metadata.ProcessInstanceId
            });

            var auditRecordsTask = _auditHistory.ReadAsync(metadata);

            await Task.WhenAll(activeTasksTask, auditRecordsTask);

            var activeTasks = activeTasksTask.Result;
            if (activeTasks.Count == 0 && _completionState != null)
                await _completionState.SynchronizeAsync(metadata);
            var (auditRecords, historicTasks, _) = auditRecordsTask.Result;

            // ── 获取 BPMN XML ──────────────────────────────────────
            var doc = await GetBpmnDocumentAsync(metadata.ProcessDefinitionKey, metadata.ProcessDefinitionVersion);
            if (doc == null)
            {
                _logger.LogWarning(
                    "未找到 BPMN XML: ProcessDefinitionKey={Key}，将返回空节点列表",
                    metadata.ProcessDefinitionKey);
            }

            // ── 构建节点和边 ───────────────────────────────────────
            List<FlowNodeDto> nodes = new();
            List<FlowEdgeDto> edges = new();
            List<string> walkedNodeIds = new();

            if (doc != null)
            {
                var completedNodeIds = historicTasks
                    .Where(h => h.EndTime.HasValue)
                    .Select(h => h.TaskDefinitionKey)
                    .ToHashSet();
                var activeNodeIds = activeTasks
                    .Select(t => t.TaskDefinitionKey)
                    .ToHashSet();

                nodes = BuildNodes(doc, completedNodeIds, activeNodeIds,
                    activeTasks, historicTasks, auditRecords);
                edges = BuildEdges(doc, completedNodeIds, activeNodeIds, auditRecords);

                walkedNodeIds = nodes
                    .Where(n => n.State == "completed" || n.State == "active"
                                || n.State == "rejected")
                    .Select(n => n.Id)
                    .ToList();
            }

            // ── 构建 activeTasks 渲染数据 ──────────────────────────
            var activeTaskRenders = await BuildActiveTaskRendersAsync(activeTasks);
            var names = await _displayNames.ResolveAsync(
                nodes.SelectMany(node => node.Assignees)
                    .Concat(activeTaskRenders.SelectMany(task => task.CandidateUsers.Append(task.Assignee))));
            foreach (var node in nodes)
                node.AssigneeNames = WorkflowDisplayNames.ForUsers(node.Assignees, names, metadata);
            foreach (var task in activeTaskRenders)
            {
                task.AssigneeName = WorkflowDisplayNames.Get(task.Assignee, names, metadata);
                task.CandidateUserNames = WorkflowDisplayNames.ForUsers(task.CandidateUsers, names, metadata);
            }

            // ── 构建 completedRecords 渲染数据 ─────────────────────
            var completedRecords = CompletedRecordRenderBuilder.Build(auditRecords, historicTasks);

            // ── 构建 rejectHistory ─────────────────────────────────
            var rejectHistory = BuildRejectHistory(auditRecords, nodes);
            var hasRejectHistory = rejectHistory.Any();

            return new ProcessFlowRenderDto
            {
                BusinessId = metadata.BusinessId,
                ProcessInstanceId = metadata.ProcessInstanceId,
                ProcessDefinitionKey = metadata.ProcessDefinitionKey,
                BusinessType = metadata.BusinessType,
                Status = metadata.Status,
                CreatedBy = metadata.CreatedBy,
                CreatedByName = metadata.CreatedByName,
                CreatedTime = metadata.CreatedTime,
                CompletedTime = metadata.CompletedTime,
                HasRejectHistory = hasRejectHistory,
                WalkedNodeIds = walkedNodeIds,
                Nodes = nodes,
                Edges = edges,
                ActiveTasks = activeTaskRenders,
                CompletedRecords = completedRecords,
                RejectHistory = rejectHistory
            };
        }

        // ═══════════════════════════════════════════════════════════
        // 节点构建
        // ═══════════════════════════════════════════════════════════

        /// <summary>
        /// 从 BPMN XML 解析所有节点，结合执行状态染色
        ///
        /// 节点状态染色规则：
        ///   active    = Flowable 当前有活动任务
        ///   completed = 历史任务中已结束（且无驳回记录）
        ///   rejected  = 审计记录中有 reject，该节点被驳回过
        ///   pending   = 尚未流转到
        /// </summary>
        private List<FlowNodeDto> BuildNodes(
            XDocument doc,
            HashSet<string> completedNodeIds,
            HashSet<string> activeNodeIds,
            List<FlowableTask> activeTasks,
            List<FlowableHistoricTask> historicTasks,
            List<ProcessAuditRecord> auditRecords)
        {
            var result = new List<FlowNodeDto>();

            // 解析 DI 坐标（BPMNShape → bounds）
            var diCoords = ParseDiCoords(doc);

            // 审计记录中驳回过的节点
            var rejectedNodeIds = auditRecords
                .Where(r => r.Action == "reject")
                .Select(r => r.TaskDefinitionKey)
                .ToHashSet();

            // 历史任务中各节点的 assignee
            var historicAssigneeMap = historicTasks
                .GroupBy(h => h.TaskDefinitionKey)
                .ToDictionary(g => g.Key,
                    g => g.Select(h => h.Assignee)
                          .Where(a => !string.IsNullOrWhiteSpace(a))
                          .Distinct()
                          .ToList());

            // 当前活动任务的 assignee
            var activeAssigneeMap = activeTasks
                .GroupBy(t => t.TaskDefinitionKey)
                .ToDictionary(g => g.Key,
                    g => g.Select(t => t.Assignee)
                          .Where(a => !string.IsNullOrWhiteSpace(a))
                          .Distinct()
                          .ToList());

            // 历史任务中各节点最新完成时间
            var completedAtMap = historicTasks
                .Where(h => h.EndTime.HasValue)
                .GroupBy(h => h.TaskDefinitionKey)
                .ToDictionary(g => g.Key,
                    g => g.Max(h => h.EndTime));

            // 遍历所有 BPMN 元素
            var process = doc.Descendants(BpmnNs + "process").FirstOrDefault();
            if (process == null) return result;

            foreach (var element in process.Elements())
            {
                var id = element.Attribute("id")?.Value;
                var name = element.Attribute("name")?.Value ?? "";
                var nodeType = element.Name.LocalName;

                if (string.IsNullOrWhiteSpace(id)) continue;

                // 只处理可渲染的节点类型
                if (!IsRenderableNode(nodeType)) continue;

                var state = DetermineNodeState(id, nodeType,
                    completedNodeIds, activeNodeIds, rejectedNodeIds);

                // Assignees
                var assignees = new List<string>();
                if (activeAssigneeMap.TryGetValue(id, out var aa)) assignees = aa;
                else if (historicAssigneeMap.TryGetValue(id, out var ha)) assignees = ha;

                // 多实例标记
                var isMultiInstance =
                    element.Element(BpmnNs + "multiInstanceLoopCharacteristics") != null;

                // DI 坐标
                diCoords.TryGetValue(id, out var coord);

                result.Add(new FlowNodeDto
                {
                    Id = id,
                    Label = name,
                    NodeType = nodeType,
                    State = state,
                    Assignees = assignees,
                    CompletedAt = completedAtMap.GetValueOrDefault(id),
                    IsMultiInstance = isMultiInstance,
                    X = coord?.X,
                    Y = coord?.Y,
                    Width = coord?.Width,
                    Height = coord?.Height
                });
            }

            return result;
        }

        /// <summary>
        /// 节点状态判断
        /// </summary>
        private string DetermineNodeState(
            string nodeId,
            string nodeType,
            HashSet<string> completedNodeIds,
            HashSet<string> activeNodeIds,
            HashSet<string> rejectedNodeIds)
        {
            // 非 userTask 节点（网关/事件）：走过即 completed
            if (nodeType != "userTask")
            {
                if (completedNodeIds.Contains(nodeId) || activeNodeIds.Contains(nodeId))
                    return "completed";
                return "pending";
            }

            // userTask 节点
            if (activeNodeIds.Contains(nodeId)) return "active";
            if (rejectedNodeIds.Contains(nodeId)) return "rejected";
            if (completedNodeIds.Contains(nodeId)) return "completed";
            return "pending";
        }

        // ═══════════════════════════════════════════════════════════
        // 边构建
        // ═══════════════════════════════════════════════════════════

        /// <summary>
        /// 从 BPMN XML 解析所有边，并根据节点走过情况染色
        ///
        /// 边状态染色规则：
        ///   walked   = source 节点已完成（包含驳回），边已走过
        ///   active   = source 节点 active，边正在流转
        ///   rejected = 驳回回退边（source 有驳回，target 是被回退的节点）
        ///   pending  = 其他
        /// </summary>
        private List<FlowEdgeDto> BuildEdges(
            XDocument doc,
            HashSet<string> completedNodeIds,
            HashSet<string> activeNodeIds,
            List<ProcessAuditRecord> auditRecords)
        {
            var result = new List<FlowEdgeDto>();

            // 驳回回退边：审计记录 action=reject 时，source=驳回节点，target=被回退节点
            // 通过查 Flowable 历史序列流来识别（简化处理：凡是 completed 节点连向 completed 节点
            // 且顺序反向的，标记为 rejected 边）
            // 当前实现：从审计记录推断驳回边
            var rejectPairs = auditRecords
                .Where(r => r.Action == "reject")
                .Select(r => r.TaskDefinitionKey)
                .ToHashSet();

            var process = doc.Descendants(BpmnNs + "process").FirstOrDefault();
            if (process == null) return result;

            foreach (var sf in process.Elements(BpmnNs + "sequenceFlow"))
            {
                var id = sf.Attribute("id")?.Value ?? Guid.NewGuid().ToString();
                var source = sf.Attribute("sourceRef")?.Value;
                var target = sf.Attribute("targetRef")?.Value;
                var branchLabel = GetFlowableField(sf, "branchLabel");

                if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(target))
                    continue;

                var state = DetermineEdgeState(
                    source, target, completedNodeIds, activeNodeIds, rejectPairs);

                result.Add(new FlowEdgeDto
                {
                    Id = id,
                    Source = source,
                    Target = target,
                    State = state,
                    Label = branchLabel
                });
            }

            return result;
        }

        private string DetermineEdgeState(
            string source,
            string target,
            HashSet<string> completedNodeIds,
            HashSet<string> activeNodeIds,
            HashSet<string> rejectSourceNodeIds)
        {
            // 驳回边：source 节点有驳回记录，且 target 是已走过的节点（回退）
            if (rejectSourceNodeIds.Contains(source)
                && completedNodeIds.Contains(target))
                return "rejected";

            if (completedNodeIds.Contains(source)) return "walked";
            if (activeNodeIds.Contains(source)) return "active";
            return "pending";
        }

        // ═══════════════════════════════════════════════════════════
        // 活动任务渲染
        // ═══════════════════════════════════════════════════════════

        private async Task<List<ActiveTaskRenderDto>> BuildActiveTaskRendersAsync(
            List<FlowableTask> activeTasks)
        {
            var result = new List<ActiveTaskRenderDto>();

            // 并行查候选人
            var candidateChecks = activeTasks.Select(async task =>
            {
                List<string> candidates;
                try
                {
                    candidates = await _taskService.GetCandidateUsersAsync(task.Id);
                }
                catch
                {
                    candidates = new List<string>();
                }
                return (task, candidates);
            });

            var taskWithCandidates = await Task.WhenAll(candidateChecks);

            foreach (var (task, candidates) in taskWithCandidates)
            {
                var waitingSeconds = (long)(DateTime.UtcNow - task.CreateTime).TotalSeconds;
                result.Add(new ActiveTaskRenderDto
                {
                    TaskId = task.Id,
                    NodeId = task.TaskDefinitionKey,
                    NodeName = task.Name,
                    Assignee = task.Assignee,
                    CandidateUsers = candidates,
                    CreatedAt = task.CreateTime,
                    WaitingSeconds = Math.Max(0, waitingSeconds)
                });
            }

            return result;
        }

        // ═══════════════════════════════════════════════════════════
        // 驳回轨迹
        // ═══════════════════════════════════════════════════════════

        private List<RejectHistoryRenderDto> BuildRejectHistory(
            List<ProcessAuditRecord> auditRecords,
            List<FlowNodeDto> nodes)
        {
            var nodeNameMap = nodes.ToDictionary(n => n.Id, n => n.Label);

            // 驳回记录：取 action=reject 的审计记录
            // targetNode 优先从审计记录的 RejectTargetNodeKey 字段直接读取（P2 新增）
            // 兜底兼容：旧记录无此字段时通过时序推断（存量数据不受影响）
            var rejectRecords = auditRecords
                .Where(r => r.Action == "reject")
                .OrderBy(r => r.OperatedAt)
                .ToList();

            var result = new List<RejectHistoryRenderDto>();

            foreach (var rr in rejectRecords)
            {
                // 优先读审计记录中直接存储的目标节点 Key（新字段，P2 写入）
                // 兼容兜底：旧记录 RejectTargetNodeKey 为 null 时，回退到时序推断，存量数据不受影响
                string targetNodeId;
                if (!string.IsNullOrWhiteSpace(rr.RejectTargetNodeKey))
                {
                    targetNodeId = rr.RejectTargetNodeKey;
                }
                else
                {
                    // 旧逻辑：找驳回后的下一条审计记录，其节点即为回退目标
                    // 缺陷：驳回后流程立即终止、或同毫秒并发时可能取到错误记录
                    // 仅作存量数据兜底，新记录不走此分支
                    var nextRecord = auditRecords
                        .Where(r => r.OperatedAt > rr.OperatedAt)
                        .OrderBy(r => r.OperatedAt)
                        .FirstOrDefault();
                    targetNodeId = nextRecord?.TaskDefinitionKey ?? "";
                }

                var targetNodeName = nodeNameMap.GetValueOrDefault(targetNodeId, targetNodeId);

                nodeNameMap.TryGetValue(rr.TaskDefinitionKey, out var rejectNodeName);

                result.Add(new RejectHistoryRenderDto
                {
                    RejectId = rr.Id,
                    RejectBy = rr.OperatorId,
                    RejectNodeId = rr.TaskDefinitionKey,
                    RejectNodeName = rejectNodeName ?? rr.TaskDefinitionKey,
                    TargetNodeId = targetNodeId,
                    TargetNodeName = targetNodeName,
                    RejectReason = rr.RejectReason,
                    RejectTime = rr.OperatedAt
                });
            }

            return result;
        }

        // ═══════════════════════════════════════════════════════════
        // BPMN DI 坐标解析
        // ═══════════════════════════════════════════════════════════

        private record DiCoord(double X, double Y, double Width, double Height);

        /// <summary>
        /// 从 BPMN BPMNDiagram 段解析节点坐标
        /// 若 BPMN 无 DI 段（纯代码部署），返回空字典，前端走 dagre 自动布局
        /// </summary>
        private Dictionary<string, DiCoord> ParseDiCoords(XDocument doc)
        {
            var result = new Dictionary<string, DiCoord>();

            var shapes = doc.Descendants(BpmnDiNs + "BPMNShape");
            foreach (var shape in shapes)
            {
                var bpmnElement = shape.Attribute("bpmnElement")?.Value;
                if (string.IsNullOrWhiteSpace(bpmnElement)) continue;

                var bounds = shape.Element(DcNs + "Bounds");
                if (bounds == null) continue;

                if (double.TryParse(bounds.Attribute("x")?.Value, out var x) &&
                    double.TryParse(bounds.Attribute("y")?.Value, out var y) &&
                    double.TryParse(bounds.Attribute("width")?.Value, out var w) &&
                    double.TryParse(bounds.Attribute("height")?.Value, out var h))
                {
                    result[bpmnElement] = new DiCoord(x, y, w, h);
                }
            }

            return result;
        }

        // ═══════════════════════════════════════════════════════════
        // 辅助方法
        // ═══════════════════════════════════════════════════════════

        private static bool IsRenderableNode(string nodeType) => nodeType is
            "userTask" or "serviceTask" or
            "startEvent" or "endEvent" or
            "parallelGateway" or "exclusiveGateway" or "inclusiveGateway";

        private static string GetFlowableField(XElement element, string fieldName)
        {
            var ext = element.Element(BpmnNs + "extensionElements");
            if (ext == null) return null;
            return ext.Elements(FlowableNs + "field")
                .FirstOrDefault(f => f.Attribute("name")?.Value == fieldName)
                ?.Attribute("stringValue")?.Value;
        }

        private async Task<ProcessMetadataDocument> GetMetadataAnyStatusAsync(
            string businessId)
        {
            // 先查 running
            var meta = await _esService.GetProcessMetadataByBusinessIdAsync(businessId);
            if (meta != null) return meta;

            // 查已结束的
            var (items, _) = await _esService.QueryProcessListAsync(
                new ProcessListRequest
                {
                    BusinessId = businessId,
                    PageIndex = 1,
                    PageSize = 1
                });
            meta = items.FirstOrDefault(m =>
                string.Equals(m.BusinessId, businessId, StringComparison.OrdinalIgnoreCase));

            if (meta == null)
                throw new BusinessException($"未找到 businessId 对应的流程: {businessId}");

            return meta;
        }

        private async Task<XDocument?> GetBpmnDocumentAsync(string processDefinitionKey, int? version)
        {
            try
            {
                FlowableProcessDefinition? definition;
                if (version.HasValue && _definitionCache != null)
                {
                    definition = await _definitionCache.GetOrLoadVersionedDefinitionAsync(
                        processDefinitionKey,
                        version.Value,
                        () => _repositoryService.GetProcessDefinitionByKeyAndVersionAsync(processDefinitionKey, version.Value));
                }
                else
                {
                    definition = version.HasValue
                        ? await _repositoryService.GetProcessDefinitionByKeyAndVersionAsync(processDefinitionKey, version.Value)
                        : await _repositoryService.GetLatestProcessDefinitionByKeyAsync(processDefinitionKey);
                }

                if (definition == null)
                {
                    _logger.LogWarning(
                        "未找到流程定义: {Key}", processDefinitionKey);
                    return null;
                }

                if (_definitionCache != null)
                {
                    var cached = await _definitionCache.GetOrLoadBpmnAsync(
                        definition.Id,
                        () => _repositoryService.GetBpmnXmlByDefinitionIdAsync(definition.Id));
                    return cached.Document;
                }

                var xml = await _repositoryService
                    .GetBpmnXmlByDefinitionIdAsync(definition.Id);

                if (string.IsNullOrWhiteSpace(xml))
                {
                    _logger.LogWarning(
                        "BPMN XML 内容为空: ProcessDefinitionKey={Key}, DefinitionId={Id}",
                        processDefinitionKey, definition.Id);
                    return null;
                }

                return XDocument.Parse(xml);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "获取 BPMN XML 失败: {Key}，前端走 dagre 自动布局",
                    processDefinitionKey);
                return null;
            }
        }
    }
}
