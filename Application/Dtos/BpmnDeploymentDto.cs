using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using FlowableWrapper.Domain.ElasticSearch;
using Microsoft.AspNetCore.Http;

namespace FlowableWrapper.Application.Dtos
{
    public class BpmnDeploymentResponse
    {
        public string DeploymentRequestId { get; set; }
        public string BusinessVersion { get; set; }
        public string BpmnSha256 { get; set; }
        public string DeploymentStatus { get; set; }
        public bool Reused { get; set; }
        public string DeploymentId { get; set; }
        public string ProcessDefinitionKey { get; set; }
        public string ProcessDefinitionName { get; set; }
        public int Version { get; set; }
        public DateTime DeploymentTime { get; set; }
        public int NodeSemanticCount { get; set; }
        public List<NodeSemanticSummary> Nodes { get; set; } = new();
    }

    public class ProcessDefinitionStartabilityDto
    {
        public string ProcessDefinitionKey { get; set; }
        public string ProcessDefinitionId { get; set; }
        public int Version { get; set; }
        public bool CanStart { get; set; }
    }

    public class BpmnDeploymentStatusResponse
    {
        public string ProcessDefinitionKey { get; set; }
        public string BusinessVersion { get; set; }
        public string DeploymentRequestId { get; set; }
        public string BpmnSha256 { get; set; }
        public string Status { get; set; }
        public string CompletedStep { get; set; }
        public string LastError { get; set; }
        public string ProcessDefinitionId { get; set; }
        public int? FlowableVersion { get; set; }
        public bool CanStart { get; set; }
    }
    /// <summary>
    /// 部署响应中的节点语义摘要（便于调用方确认部署结果）
    /// </summary>
    public class NodeSemanticSummary
    {
        public string TaskDefinitionKey { get; set; }
        public string NodeSemantic { get; set; }
        public string PageCode { get; set; }
        public bool IsStarterNode { get; set; }
        public bool CanReject { get; set; }
        public bool CanReassign { get; set; }
        public bool RestrictToRecommended { get; set; }
        public int RejectOptionCount { get; set; }
        public string CallbackUrl { get; set; }
    }


    /// <summary>
    /// GET /api/flowable/bpmn/{processDefinitionKey}/nodes 响应
    /// </summary>
    public class ProcessDefinitionNodeDto
    {
        public string TaskDefinitionKey { get; set; }
        public string NodeSemantic { get; set; }
        public string PageCode { get; set; }
        public bool IsStarterNode { get; set; }
        public bool CanReject { get; set; }
        public bool CanReassign { get; set; }
        public bool RestrictToRecommended { get; set; }
        public List<RejectOption> RejectOptions { get; set; } = new();
        public string CallbackUrl { get; set; }
    }
}
