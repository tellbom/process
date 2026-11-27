using FlowableWrapper.Domain.ElasticSearch;

namespace FlowableWrapper.Application.Dtos;

public sealed class WorkflowNextStepRequest
{
    public string BusinessId { get; set; } = "";
    public string TaskId { get; set; } = "";
    public string? EmployeeId { get; set; }
    public Dictionary<string, object> BusinessVariables { get; set; } = new();
}

public sealed class WorkflowNextStepDto
{
    public bool Resolved { get; set; }
    public bool RequiresPresetAssignees { get; set; }
    internal bool HasParallelSplit { get; set; }
    public bool ManualConfigurationRequired { get; set; }
    public string Message { get; set; } = "";
    public List<WorkflowBranchVariable> Variables { get; set; } = new();
    public List<WorkflowNextNode> NextNodes { get; set; } = new();
    public List<WorkflowAssignmentOption> Assignments { get; set; } = new();
    public List<string> FlowIds { get; set; } = new();
}

public sealed class WorkflowBranchVariable
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "json";
    public bool Missing { get; set; }
    public bool ReadOnly { get; set; }
    public object? Value { get; set; }
    public List<WorkflowBranchOption> Options { get; set; } = new();
}

public sealed class WorkflowBranchOption
{
    public object? Value { get; set; }
    public string Label { get; set; } = "";
    public List<string> TargetNames { get; set; } = new();
}

public sealed class WorkflowNextNode
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string NodeType { get; set; } = "userTask";
}

public sealed class WorkflowAssignmentOption
{
    public string NodeId { get; set; } = "";
    public string Label { get; set; } = "";
    public string Mode { get; set; } = "single";
    public bool RestrictToRecommended { get; set; }
    public List<string> Candidates { get; set; } = new();
    public List<string> DefaultUsers { get; set; } = new();
}
