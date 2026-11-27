using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using FlowableWrapper.Application.Dtos;
using FlowableWrapper.Domain.Abstractions;
using FlowableWrapper.Domain.ElasticSearch;
using FlowableWrapper.Domain.Flowable;
using FlowableWrapper.Domain.Reliability;
using FlowableWrapper.Domain.Services;
using FlowableWrapper.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using process.Domain.DistributedLock;

namespace FlowableWrapper.Application.Services
{
    public class BpmnDeploymentAppService
    {
        private static readonly XNamespace BpmnNs = "http://www.omg.org/spec/BPMN/20100524/MODEL";

        private static readonly JsonSerializerOptions JsonOpts = new()
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private readonly IFlowableRepositoryService _repositoryService;
        private readonly IElasticSearchService _esService;
        private readonly ILogger<BpmnDeploymentAppService> _logger;
        private readonly IWorkflowReliabilityStore _reliabilityStore;
        private readonly IDistributedLockService _distributedLockService;
        private readonly ICurrentUser _currentUser;
        private readonly Dm8Options _dm8Options;

        public BpmnDeploymentAppService(
            IFlowableRepositoryService repositoryService,
            IElasticSearchService esService,
            IWorkflowReliabilityStore reliabilityStore,
            IDistributedLockService distributedLockService,
            ICurrentUser currentUser,
            IOptions<Dm8Options> dm8Options,
            ILogger<BpmnDeploymentAppService> logger)
        {
            _repositoryService = repositoryService;
            _esService = esService;
            _reliabilityStore = reliabilityStore;
            _distributedLockService = distributedLockService;
            _currentUser = currentUser;
            _dm8Options = dm8Options.Value;
            _logger = logger;
        }

        // ═══════════════════════════════════════════════════════════
        // DeployAsync
        // ═══════════════════════════════════════════════════════════

        /// <summary>
        /// 部署 BPMN 文件并写入节点语义配置
        ///
        /// 执行顺序（防不一致）：
        ///   解析XML → 校验slotConfig → 部署Flowable → 写ES
        /// </summary>
        public async Task<BpmnDeploymentResponse> DeployAsync(
            IFormFile file,
            string? nodeConfigJson,
            string deploymentRequestId = null,
            string businessVersion = null)
        {
            if (file == null || file.Length == 0)
                throw new BusinessException("BPMN 文件不能为空");
            if (!_dm8Options.Enabled)
                throw new BusinessException(
                    "生产化部署要求启用 DM8 幂等与状态门禁",
                    "DM8_RELIABILITY_REQUIRED");

            var fileName = file.FileName;
            if (!fileName.EndsWith(".bpmn", StringComparison.OrdinalIgnoreCase)
                && !fileName.EndsWith(".bpmn20.xml", StringComparison.OrdinalIgnoreCase))
                throw new BusinessException("只支持 .bpmn 或 .bpmn20.xml 文件");

            string bpmnXml;
            using (var reader = new StreamReader(file.OpenReadStream()))
                bpmnXml = await reader.ReadToEndAsync();

            if (string.IsNullOrWhiteSpace(bpmnXml))
                throw new BusinessException("BPMN 文件内容为空");

            var artifact = WorkflowArtifactCompiler.Compile(new WorkflowArtifactRequest
            {
                BpmnXml = bpmnXml,
                NodeConfigJson = nodeConfigJson
            });
            if (!artifact.Valid)
                throw new BusinessException(
                    "流程文件校验失败：" + string.Join("；", artifact.Issues
                        .Where(x => x.Severity == "error").Select(x => $"[{x.ElementId}] {x.Message}")),
                    "WORKFLOW_ARTIFACT_INVALID");
            bpmnXml = artifact.BpmnXml;
            var processDefinitionKey = artifact.ProcessDefinitionKey;
            var doc = WorkflowArtifactCompiler.Parse(bpmnXml);
            var processDefinitionName = (string?)doc.Root?.Element(BpmnNs + "process")?.Attribute("name");

            _logger.LogInformation(
                "开始部署 BPMN: {FileName}, Key={Key}", fileName, processDefinitionKey);

            var nodeSemanticMap = ReadArtifactNodeMap(doc);

            var configJson = JsonSerializer.Serialize(nodeSemanticMap, JsonOpts);
            var bpmnSha256 = ComputeSha256(CanonicalizeBpmn(doc));
            var configSha256 = ComputeSha256(configJson);
            var artifactSha256 = ComputeSha256(
                $"{bpmnSha256}:{configSha256}");
            businessVersion = NormalizeBusinessVersion(
                businessVersion,
                artifactSha256);
            deploymentRequestId = string.IsNullOrWhiteSpace(deploymentRequestId)
                ? $"{processDefinitionKey}:{businessVersion}"
                : deploymentRequestId.Trim();
            if (deploymentRequestId.Length > 480)
                throw new BusinessException(
                    "deploymentRequestId 长度不能超过 480");

            var deploymentIdempotencyKey =
                $"deployment:{processDefinitionKey}:{businessVersion}";
            var deploymentRequestIdempotencyKey =
                $"deployment-request:{deploymentRequestId}";
            var deploymentJournal = JsonSerializer.Serialize(
                new DeploymentJournalPayload
                {
                    DeploymentRequestId = deploymentRequestId,
                    ProcessDefinitionKey = processDefinitionKey,
                    BusinessVersion = businessVersion,
                    BpmnSha256 = bpmnSha256,
                    ConfigSha256 = configSha256,
                    ArtifactSha256 = artifactSha256,
                    FileName = fileName
                },
                JsonOpts);
            var lockKey = $"flow:deployment:{deploymentIdempotencyKey}";
            var lockValue = Guid.NewGuid().ToString("N");
            var lockAcquired = false;
            WorkflowTaskAction deploymentAction = null;
            WorkflowTaskAction deploymentRequestAction = null;
            var deploymentActionValidated = false;
            var deploymentRequestActionValidated = false;
            var flowableDeployed = false;
            var reusedFlowableDeployment = false;
            try
            {
                lockAcquired = await _distributedLockService.TryAcquireAsync(
                    lockKey,
                    lockValue,
                    TimeSpan.FromMinutes(5));
                if (!lockAcquired)
                {
                    throw new BusinessException(
                        $"流程 [{processDefinitionKey}] 业务版本 [{businessVersion}] 正在部署，请稍后使用相同请求重试",
                        "DEPLOYMENT_IN_PROGRESS");
                }

                deploymentRequestAction =
                    await _reliabilityStore.PrepareTaskActionAsync(
                        new PrepareTaskActionCommand
                        {
                            ActionId = Guid.NewGuid().ToString("N"),
                            IdempotencyKey =
                                deploymentRequestIdempotencyKey,
                            BusinessId =
                                $"deployment:{processDefinitionKey}",
                            ProcessInstanceId = businessVersion,
                            TaskDefinitionKey = processDefinitionKey,
                            ActionType = "deployment_request",
                            OperatorId =
                                _currentUser.UserId
                                ?? "authenticated-user",
                            RequestJson = deploymentJournal
                        });
                ValidateDeploymentRetry(
                    deploymentRequestAction,
                    deploymentJournal,
                    processDefinitionKey,
                    businessVersion);
                deploymentRequestActionValidated = true;

                deploymentAction = await _reliabilityStore.PrepareTaskActionAsync(
                    new PrepareTaskActionCommand
                    {
                        ActionId = Guid.NewGuid().ToString("N"),
                        IdempotencyKey = deploymentIdempotencyKey,
                        BusinessId = $"deployment:{processDefinitionKey}",
                        ProcessInstanceId = businessVersion,
                        TaskDefinitionKey = processDefinitionKey,
                        ActionType = "deployment",
                        OperatorId = _currentUser.UserId ?? "authenticated-user",
                        RequestJson = deploymentJournal
                    });

                ValidateDeploymentRetry(
                    deploymentAction,
                    deploymentJournal,
                    processDefinitionKey,
                    businessVersion);
                deploymentActionValidated = true;

                var latest = await _repositoryService
                    .GetLatestProcessDefinitionByKeyAsync(processDefinitionKey);
                if (latest != null)
                {
                    var activeConfig = _dm8Options.Enabled
                        ? await _reliabilityStore.GetDefinitionConfigAsync(
                            processDefinitionKey,
                            latest.Version)
                        : null;
                    if (activeConfig != null
                        && string.Equals(
                            activeConfig.ProcessDefinitionId,
                            latest.Id,
                            StringComparison.Ordinal)
                        && string.Equals(
                            activeConfig.ContentHash,
                            artifactSha256,
                            StringComparison.OrdinalIgnoreCase))
                    {
                        await _reliabilityStore.MarkTaskActionResultAsync(
                            deploymentAction.ActionId,
                            "applied",
                            "active",
                            null);
                        await _reliabilityStore.MarkTaskActionResultAsync(
                            deploymentRequestAction.ActionId,
                            "applied",
                            "active",
                            null);
                        return BuildDeploymentResponse(
                            deploymentRequestId,
                            businessVersion,
                            bpmnSha256,
                            reused: true,
                            latest.DeploymentId,
                            processDefinitionKey,
                            processDefinitionName,
                            latest.Version,
                            DateTime.UtcNow,
                            nodeSemanticMap);
                    }

                    if (deploymentAction.FlowableResult == "flowable_deployed"
                        || deploymentAction.ResultState
                            is "reconcile_required" or "failed")
                    {
                        var deployedXml = await _repositoryService
                            .GetBpmnXmlByDefinitionIdAsync(latest.Id);
                        if (!string.IsNullOrWhiteSpace(deployedXml)
                            && string.Equals(
                                ComputeSha256(CanonicalizeBpmn(
                                    XDocument.Parse(deployedXml))),
                                bpmnSha256,
                                StringComparison.OrdinalIgnoreCase))
                        {
                            flowableDeployed = true;
                            reusedFlowableDeployment = true;
                        }
                    }
                }

                FlowableDeployment deployment;
                if (!flowableDeployed)
                {
                    deployment = await _repositoryService.DeployBpmnAsync(
                        fileName,
                        bpmnXml);
                    flowableDeployed = true;
                }
                else
                {
                    var reusedDefinition = await _repositoryService
                        .GetLatestProcessDefinitionByKeyAsync(
                            processDefinitionKey);
                    deployment = new FlowableDeployment
                    {
                        Id = reusedDefinition.DeploymentId,
                        Name = fileName,
                        DeploymentTime = DateTime.UtcNow
                    };
                }

                var processDefinition = await _repositoryService
                    .GetLatestProcessDefinitionByKeyAsync(processDefinitionKey);

                if (processDefinition == null)
                    throw new BusinessException(
                        "Flowable 部署成功，但无法读取已部署的流程定义版本",
                        "FLOWABLE_DEFINITION_VERSION_MISSING");

                await _reliabilityStore.MarkTaskActionResultAsync(
                    deploymentAction.ActionId,
                    "reconcile_required",
                    "flowable_deployed",
                    null);
                await _reliabilityStore.MarkTaskActionResultAsync(
                    deploymentRequestAction.ActionId,
                    "reconcile_required",
                    "flowable_deployed",
                    null);

                // Existing WORKFLOW_DEFINITION_CONFIG rows are the ACTIVE
                // gate. This remains CRUD-only and requires no production DDL.
                if (_dm8Options.Enabled)
                {
                    await _reliabilityStore.SaveDefinitionConfigAsync(
                        new WorkflowDefinitionConfig
                        {
                            ProcessDefinitionKey = processDefinitionKey,
                            ProcessDefinitionVersion = processDefinition.Version,
                            ProcessDefinitionId = processDefinition.Id,
                            ContentHash = artifactSha256,
                            ConfigJson = configJson
                        });
                }

                try
                {
                    await _esService.SaveNodeSemanticMapAsync(
                        processDefinitionKey,
                        nodeSemanticMap);
                }
                catch (Exception projectionException)
                {
                    _logger.LogError(
                        projectionException,
                        "Deployment became ACTIVE but ES projection failed and must be rebuilt. DeploymentRequestId={DeploymentRequestId}, ProcessDefinitionKey={ProcessDefinitionKey}, BusinessVersion={BusinessVersion}, ProcessDefinitionId={ProcessDefinitionId}",
                        deploymentRequestId,
                        processDefinitionKey,
                        businessVersion,
                        processDefinition.Id);
                }

                await _reliabilityStore.MarkTaskActionResultAsync(
                    deploymentAction.ActionId,
                    "applied",
                    "active",
                    null);
                await _reliabilityStore.MarkTaskActionResultAsync(
                    deploymentRequestAction.ActionId,
                    "applied",
                    "active",
                    null);

                _logger.LogInformation(
                    "部署完成: DeploymentRequestId={DeploymentRequestId}, BusinessVersion={BusinessVersion}, BpmnSha256={BpmnSha256}, Key={Key}, Version={Version}, 节点数={Count}, DeploymentId={Id}",
                    deploymentRequestId,
                    businessVersion,
                    bpmnSha256,
                    processDefinitionKey,
                    processDefinition.Version,
                    nodeSemanticMap.Count,
                    deployment.Id);

                return BuildDeploymentResponse(
                    deploymentRequestId,
                    businessVersion,
                    bpmnSha256,
                    reused: reusedFlowableDeployment,
                    deployment.Id,
                    processDefinitionKey,
                    processDefinitionName,
                    processDefinition.Version,
                    deployment.DeploymentTime,
                    nodeSemanticMap);
            }
            catch (Exception ex)
            {
                if (deploymentAction != null && deploymentActionValidated)
                {
                    try
                    {
                        await _reliabilityStore.MarkTaskActionResultAsync(
                            deploymentAction.ActionId,
                            flowableDeployed ? "reconcile_required" : "failed",
                            flowableDeployed
                                ? "flowable_deployed"
                                : "flowable_not_deployed",
                            ex.Message);
                    }
                    catch (Exception journalException)
                    {
                        _logger.LogError(
                            journalException,
                            "Failed to persist deployment failure state. DeploymentRequestId={DeploymentRequestId}",
                            deploymentRequestId);
                    }
                }
                if (deploymentRequestAction != null
                    && deploymentRequestActionValidated)
                {
                    try
                    {
                        await _reliabilityStore.MarkTaskActionResultAsync(
                            deploymentRequestAction.ActionId,
                            flowableDeployed
                                ? "reconcile_required"
                                : "failed",
                            flowableDeployed
                                ? "flowable_deployed"
                                : "flowable_not_deployed",
                            ex.Message);
                    }
                    catch (Exception journalException)
                    {
                        _logger.LogError(
                            journalException,
                            "Failed to persist deployment request failure state. DeploymentRequestId={DeploymentRequestId}",
                            deploymentRequestId);
                    }
                }

                if (ex is BusinessException)
                    throw;
                throw new BusinessException(
                    $"BPMN 部署失败: {ex.Message}",
                    flowableDeployed
                        ? "DEPLOYMENT_SYNC_INCOMPLETE"
                        : "FLOWABLE_DEPLOYMENT_FAILED");
            }
            finally
            {
                if (lockAcquired)
                {
                    try
                    {
                        await _distributedLockService.ReleaseAsync(
                            lockKey,
                            lockValue);
                    }
                    catch (Exception releaseException)
                    {
                        _logger.LogWarning(
                            releaseException,
                            "Failed to release deployment coordination lock. LockKey={LockKey}",
                            lockKey);
                    }
                }
            }
        }

        // ═══════════════════════════════════════════════════════════
        // GetProcessDefinitionNodesAsync
        // ═══════════════════════════════════════════════════════════

        public async Task<List<ProcessDefinitionNodeDto>> GetProcessDefinitionNodesAsync(
            string processDefinitionKey)
        {
            if (string.IsNullOrWhiteSpace(processDefinitionKey))
                throw new BusinessException("processDefinitionKey 不能为空");

            Dictionary<string, NodeSemanticInfo> map;
            var definition = await _repositoryService.GetLatestProcessDefinitionByKeyAsync(processDefinitionKey);
            var xml = definition == null ? null : await _repositoryService.GetBpmnXmlByDefinitionIdAsync(definition.Id);
            if (!string.IsNullOrWhiteSpace(xml)
                && WorkflowArtifactCompiler.ReadEmbeddedConfiguration(WorkflowArtifactCompiler.Parse(xml)) != null)
                map = ReadArtifactNodeMap(xml);
            else
                map = await _esService.GetNodeSemanticMapAsync(processDefinitionKey);

            return map.Values.Select(n => new ProcessDefinitionNodeDto
            {
                TaskDefinitionKey = n.TaskDefinitionKey,
                NodeSemantic = n.NodeSemantic,
                PageCode = n.PageCode,
                IsStarterNode = n.IsStarterNode,
                CanReject = n.CanReject,
                CanReassign = n.CanReassign,
                RestrictToRecommended = n.RestrictToRecommended,
                RejectOptions = n.RejectOptions ?? new List<RejectOption>(),
                CallbackUrl = n.CallbackUrl
            }).ToList();
        }

        /// <summary>只读前置检查：与启动门禁核对同一个最新定义和 DM 配置，不创建实例或幂等记录。</summary>
        public async Task<ProcessDefinitionStartabilityDto> GetStartabilityAsync(string processDefinitionKey)
        {
            if (string.IsNullOrWhiteSpace(processDefinitionKey))
                throw new BusinessException("processDefinitionKey 不能为空");
            var latest = await _repositoryService.GetLatestProcessDefinitionByKeyAsync(processDefinitionKey);
            if (latest == null)
                throw new BusinessException($"流程定义 [{processDefinitionKey}] 不存在", "PROCESS_DEFINITION_NOT_FOUND");
            var config = _dm8Options.Enabled
                ? await _reliabilityStore.GetDefinitionConfigAsync(processDefinitionKey, latest.Version)
                : null;
            if (config == null || !string.Equals(config.ProcessDefinitionId, latest.Id, StringComparison.Ordinal))
                throw new BusinessException(
                    $"流程定义 [{processDefinitionKey}] 版本 [{latest.Version}] 尚未完成 ACTIVE 门禁，禁止创建制度或文件版本",
                    "PROCESS_DEFINITION_NOT_ACTIVE");
            return new ProcessDefinitionStartabilityDto
            {
                ProcessDefinitionKey = processDefinitionKey,
                ProcessDefinitionId = latest.Id,
                Version = latest.Version,
                CanStart = true
            };
        }

        public async Task<BpmnDeploymentStatusResponse> GetDeploymentStatusAsync(
            string processDefinitionKey,
            string businessVersion)
        {
            if (string.IsNullOrWhiteSpace(processDefinitionKey)
                || string.IsNullOrWhiteSpace(businessVersion))
                throw new BusinessException(
                    "processDefinitionKey 和 businessVersion 不能为空");

            var action = await _reliabilityStore
                .GetTaskActionByIdempotencyKeyAsync(
                    $"deployment:{processDefinitionKey}:{businessVersion}");
            if (action == null)
                throw new BusinessException(
                    $"未找到流程 [{processDefinitionKey}] 业务版本 [{businessVersion}] 的部署记录",
                    "DEPLOYMENT_NOT_FOUND");

            DeploymentJournalPayload journal = null;
            try
            {
                journal = JsonSerializer.Deserialize<DeploymentJournalPayload>(
                    action.RequestJson ?? string.Empty,
                    JsonOpts);
            }
            catch
            {
                // The journal state below remains visible even if an old row
                // contains malformed request JSON.
            }

            var latest = await _repositoryService
                .GetLatestProcessDefinitionByKeyAsync(processDefinitionKey);
            WorkflowDefinitionConfig active = null;
            if (latest != null)
            {
                active = await _reliabilityStore.GetDefinitionConfigAsync(
                    processDefinitionKey,
                    latest.Version);
            }
            var canStart = action.ResultState == "applied"
                           && action.FlowableResult == "active"
                           && latest != null
                           && active != null
                           && string.Equals(
                               active.ProcessDefinitionId,
                               latest.Id,
                               StringComparison.Ordinal);

            return new BpmnDeploymentStatusResponse
            {
                ProcessDefinitionKey = processDefinitionKey,
                BusinessVersion = businessVersion,
                DeploymentRequestId = journal?.DeploymentRequestId,
                BpmnSha256 = journal?.BpmnSha256,
                Status = canStart
                    ? "ACTIVE"
                    : action.ResultState.ToUpperInvariant(),
                CompletedStep = action.FlowableResult,
                LastError = action.LastError,
                ProcessDefinitionId = latest?.Id,
                FlowableVersion = latest?.Version,
                CanStart = canStart
            };
        }

        // ═══════════════════════════════════════════════════════════
        // DeleteDeploymentAsync（保留原有方法签名）
        // ═══════════════════════════════════════════════════════════

        public async Task DeleteDeploymentAsync(string deploymentId, bool cascade)
        {
            if (string.IsNullOrWhiteSpace(deploymentId))
                throw new ArgumentException("deploymentId 不能为空");

            await _repositoryService.DeleteDeploymentAsync(deploymentId, cascade);
            _logger.LogInformation("部署已删除: {DeploymentId}", deploymentId);
        }

        // ═══════════════════════════════════════════════════════════
        // 私有：XML 解析
        // ═══════════════════════════════════════════════════════════

        internal Dictionary<string, NodeSemanticInfo> ReadArtifactNodeMap(string bpmnXml)
            => ReadArtifactNodeMap(WorkflowArtifactCompiler.Parse(bpmnXml));

        private static Dictionary<string, NodeSemanticInfo> ReadArtifactNodeMap(XDocument document)
            => WorkflowArtifactCompiler.ReadNodeMap(document);

        private static string CanonicalizeBpmn(XDocument document)
            => document.ToString(SaveOptions.DisableFormatting);

        private static string ComputeSha256(string value)
            => Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(value)));

        private static string NormalizeBusinessVersion(
            string businessVersion,
            string artifactSha256)
        {
            var resolved = string.IsNullOrWhiteSpace(businessVersion)
                ? $"auto-{artifactSha256[..16].ToLowerInvariant()}"
                : businessVersion.Trim();
            if (resolved.Length > 100)
                throw new BusinessException(
                    "businessVersion 长度不能超过 100");
            return resolved;
        }

        private static void ValidateDeploymentRetry(
            WorkflowTaskAction action,
            string expectedRequestJson,
            string processDefinitionKey,
            string businessVersion)
        {
            DeploymentJournalPayload existing;
            DeploymentJournalPayload expected;
            try
            {
                existing = JsonSerializer.Deserialize<DeploymentJournalPayload>(
                    action.RequestJson ?? string.Empty,
                    JsonOpts);
                expected = JsonSerializer.Deserialize<DeploymentJournalPayload>(
                    expectedRequestJson,
                    JsonOpts);
            }
            catch (Exception exception)
            {
                throw new BusinessException(
                    $"部署幂等记录无法解析: {exception.Message}",
                    "DEPLOYMENT_JOURNAL_INVALID");
            }

            if (existing == null
                || expected == null
                || !string.Equals(
                    existing.ProcessDefinitionKey,
                    expected.ProcessDefinitionKey,
                    StringComparison.OrdinalIgnoreCase)
                || !string.Equals(
                    existing.BusinessVersion,
                    expected.BusinessVersion,
                    StringComparison.Ordinal)
                || !string.Equals(
                    existing.ArtifactSha256,
                    expected.ArtifactSha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new BusinessException(
                    $"流程 [{processDefinitionKey}] 的业务版本 [{businessVersion}] 已绑定其他 BPMN 或节点配置，禁止覆盖",
                    "DEPLOYMENT_VERSION_CONTENT_CONFLICT");
            }
        }

        private static BpmnDeploymentResponse BuildDeploymentResponse(
            string deploymentRequestId,
            string businessVersion,
            string bpmnSha256,
            bool reused,
            string deploymentId,
            string processDefinitionKey,
            string processDefinitionName,
            int version,
            DateTime deploymentTime,
            Dictionary<string, NodeSemanticInfo> nodeSemanticMap)
            => new()
            {
                DeploymentRequestId = deploymentRequestId,
                BusinessVersion = businessVersion,
                BpmnSha256 = bpmnSha256,
                DeploymentStatus = "ACTIVE",
                Reused = reused,
                DeploymentId = deploymentId,
                ProcessDefinitionKey = processDefinitionKey,
                ProcessDefinitionName = processDefinitionName,
                Version = version,
                DeploymentTime = deploymentTime,
                NodeSemanticCount = nodeSemanticMap.Count,
                Nodes = nodeSemanticMap.Values.Select(n => new NodeSemanticSummary
                {
                    TaskDefinitionKey = n.TaskDefinitionKey,
                    NodeSemantic = n.NodeSemantic,
                    PageCode = n.PageCode,
                    IsStarterNode = n.IsStarterNode,
                    CanReject = n.CanReject,
                    CanReassign = n.CanReassign,
                RestrictToRecommended = n.RestrictToRecommended,
                    RejectOptionCount = n.RejectOptions?.Count ?? 0,
                    CallbackUrl = n.CallbackUrl
                }).ToList()
            };

        private sealed class DeploymentJournalPayload
        {
            public string DeploymentRequestId { get; init; }
            public string ProcessDefinitionKey { get; init; }
            public string BusinessVersion { get; init; }
            public string BpmnSha256 { get; init; }
            public string ConfigSha256 { get; init; }
            public string ArtifactSha256 { get; init; }
            public string FileName { get; init; }
        }
    }
}
