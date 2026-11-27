using System.Reflection;
using FlowableWrapper.Application.Dtos;
using FlowableWrapper.Application.Services;
using FlowableWrapper.Domain.Abstractions;
using FlowableWrapper.Domain.Flowable;
using Xunit;

namespace FlowableWrapper.Test.ProcessCenter;

public class WorkflowNextStepTests
{
    private const string Xml = @"<definitions xmlns=""http://www.omg.org/spec/BPMN/20100524/MODEL"" xmlns:flowable=""http://flowable.org/bpmn"" targetNamespace=""urn:test""><process id=""branch""><userTask id=""current""/><exclusiveGateway id=""gateway""/><userTask id=""yes"" name=""测试审批"" flowable:assignee=""${yesUser}""/><userTask id=""no"" name=""正式审批"" flowable:assignee=""${noUser}""/><sequenceFlow id=""toGateway"" sourceRef=""current"" targetRef=""gateway""/><sequenceFlow id=""trueFlow"" sourceRef=""gateway"" targetRef=""yes""><conditionExpression>${IS_TEST == true}</conditionExpression></sequenceFlow><sequenceFlow id=""falseFlow"" sourceRef=""gateway"" targetRef=""no""><conditionExpression>${IS_TEST == false}</conditionExpression></sequenceFlow></process></definitions>";

    [Theory]
    [InlineData(true, "yes", "trueFlow")]
    [InlineData(false, "no", "falseFlow")]
    public void ExclusiveChoosesTheDeclaredPath(bool answer, string node, string edge)
    {
        var result = WorkflowNextStepResolver.Resolve(Xml, "current", new() { ["IS_TEST"] = answer });
        Assert.True(result.Resolved);
        Assert.Equal(node, Assert.Single(result.NextNodes).Id);
        Assert.Equal(new[] { "toGateway", edge }, result.FlowIds);
    }

    [Fact]
    public void ADefaultDoesNotStandInForAnUnknownCondition()
    {
        var xml = Xml.Replace("id=\"gateway\"/>", "id=\"gateway\" default=\"falseFlow\"/>");
        var pending = WorkflowNextStepResolver.Resolve(xml, "current", new());
        Assert.False(pending.Resolved);
        Assert.Empty(pending.NextNodes);
        var known = WorkflowNextStepResolver.Resolve(xml, "current", new() { ["IS_TEST"] = false });
        Assert.Equal("no", Assert.Single(known.NextNodes).Id);
    }

    [Fact]
    public void DirectEndHasNoAssigneeAndCanBeChosenExplicitly()
    {
        var xml = Xml.Replace("<userTask id=\"no\" name=\"正式审批\" flowable:assignee=\"${noUser}\"/>", "<endEvent id=\"no\"/>");
        var result = WorkflowNextStepResolver.Resolve(xml, "current", new() { ["IS_TEST"] = false });
        Assert.True(result.Resolved);
        Assert.Equal("endEvent", Assert.Single(result.NextNodes).NodeType);
    }

    [Fact]
    public void ParallelGatewayProducesMultipleIndependentNextNodes()
    {
        var result = WorkflowNextStepResolver.Resolve(Xml.Replace("exclusiveGateway", "parallelGateway"), "current", new());
        Assert.True(result.Resolved);
        Assert.Equal(new[] { "no", "yes" }, result.NextNodes.Select(node => node.Id).OrderBy(id => id));
    }

    [Fact]
    public void AnUnknownExpressionDoesNotCauseOtherBranchesToWin()
    {
        var result = WorkflowNextStepResolver.Resolve(Xml.Replace("IS_TEST == true", "bean.test()"), "current", new() { ["IS_TEST"] = false });
        Assert.False(result.Resolved);
        Assert.True(result.ManualConfigurationRequired);
        Assert.Empty(result.NextNodes);
    }

    [Fact]
    public async Task PreviewUsesExactDefinitionAndReturnsCandidatesAndExplicitDefaults()
    {
        var repository = DispatchProxy.Create<IFlowableRepositoryService, TestProxy>();
        ((TestProxy)(object)repository).InvokeMethod = (method, args) =>
        {
            Assert.Equal("branch:7:engine", args![0]);
            return Task.FromResult(Xml);
        };
        var runtime = DispatchProxy.Create<IFlowableRuntimeService, TestProxy>();
        ((TestProxy)(object)runtime).InvokeMethod = (_, _) =>
            Task.FromResult(new Dictionary<string, object> { ["yesUser"] = "001" });
        var service = new WorkflowNextStepAppService(repository, runtime);
        var task = new FlowableTask { ProcessDefinitionId = "branch:7:engine", TaskDefinitionKey = "current", ProcessInstanceId = "instance" };
        var (preview, nodes) = await service.ResolveAsync(task, new() { ["IS_TEST"] = true }, new() { ["yes"] = new() { "001", "002" } });
        var assignment = Assert.Single(preview.Assignments);
        Assert.Equal("yes", assignment.NodeId);
        Assert.Equal(new[] { "001" }, assignment.DefaultUsers);
        Assert.Equal(new[] { "001", "002" }, assignment.Candidates);
        Assert.Throws<BusinessException>(() => WorkflowNextStepAppService.CheckBusinessVariables(new() { ["noUser"] = "003" }, nodes));
    }

    [Fact]
    public void LockedNodesRejectExternalAndMissingCandidates()
    {
        var outside = Assert.Throws<BusinessException>(() =>
            WorkflowNextStepAppService.ValidateUsers("review", new[] { "outside" }, new[] { "A" }, true, false, true));
        Assert.Equal("ASSIGNEE_OUT_OF_RECOMMENDED_RANGE", outside.Code);
        Assert.Throws<BusinessException>(() =>
            WorkflowNextStepAppService.ValidateUsers("review", new[] { "A" }, Array.Empty<string>(), true, false, true));
        Assert.Equal(new[] { "A" }, WorkflowNextStepAppService.ValidateUsers("review", new[] { "A" }, Array.Empty<string>(), false, true, true));
    }

    public class TestProxy : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object>? InvokeMethod { get; set; }
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => InvokeMethod!(targetMethod!, args);
    }
}
