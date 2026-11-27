using System.Reflection;
using System.Text.Json;
using FlowableWrapper.Application.Dtos;
using FlowableWrapper.Application.Services;
using FlowableWrapper.Application.Slots;
using FlowableWrapper.Configuration;
using FlowableWrapper.Domain.Abstractions;
using FlowableWrapper.Domain.ElasticSearch;
using FlowableWrapper.Domain.Flowable;
using FlowableWrapper.Domain.Reliability;
using FlowableWrapper.Domain.Services;
using FlowableWrapper.Infrastructure.Slots;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace FlowableWrapper.Test.ProcessCenter;

public class WorkflowWorkbenchTests
{
    private const string Xml = @"
        <definitions xmlns=""http://www.omg.org/spec/BPMN/20100524/MODEL"" xmlns:flowable=""http://flowable.org/bpmn"" targetNamespace=""urn:test"">
          <process id=""workbench_test"" name=""测试"" isExecutable=""true"">
            <startEvent id=""start""/><userTask id=""review"" flowable:assignee=""${starterAssignee}""/><endEvent id=""end""/>
            <sequenceFlow id=""a"" sourceRef=""start"" targetRef=""review""/><sequenceFlow id=""b"" sourceRef=""review"" targetRef=""end""/>
          </process>
        </definitions>
        ";
    private const string Config = @"[{""taskDefinitionKey"":""review"",""canReassign"":true}]";

    [Fact]
    public void CompiledResourceCarriesSparsePolicies()
    {
        var result = WorkflowArtifactCompiler.Compile(new() { BpmnXml = Xml, NodeConfigJson = Config });
        Assert.True(result.Valid, string.Join(";", result.Issues.Select(x => x.Message)));
        var embedded = WorkflowArtifactCompiler.ReadEmbeddedConfiguration(WorkflowArtifactCompiler.Parse(result.BpmnXml));
        Assert.Equal(result.NodeConfigJson, embedded);
        using var json = JsonDocument.Parse(embedded!);
        Assert.True(json.RootElement[0].GetProperty("canReassign").GetBoolean());
        Assert.False(json.RootElement[0].TryGetProperty("callbackUrl", out _));
        var second = WorkflowArtifactCompiler.Compile(new() { BpmnXml = result.BpmnXml });
        Assert.Equal(result.BpmnXml, second.BpmnXml);
    }

    [Fact]
    public void ExplicitEmptyCallbackSurvivesRoundTripAndSidecarOverridesEmbedded()
    {
        var original = WorkflowArtifactCompiler.Compile(new() { BpmnXml = Xml, NodeConfigJson = Config });
        var result = WorkflowArtifactCompiler.Compile(new() { BpmnXml = original.BpmnXml, NodeConfigJson = @"[{""taskDefinitionKey"":""review"",""callbackUrl"":null}]" });
        using var json = JsonDocument.Parse(result.NodeConfigJson);
        Assert.Equal(JsonValueKind.Null, json.RootElement[0].GetProperty("callbackUrl").ValueKind);
        Assert.Single(WorkflowArtifactCompiler.Parse(result.BpmnXml).Descendants(WorkflowArtifactCompiler.Configuration + "nodeConfigurations"));
    }

    [Theory]
    [InlineData("[{\"taskDefinitionKey\":\"missing\"}]", "UNKNOWN_TASK")]
    [InlineData("[{\"taskDefinitionKey\":\"review\"},{\"taskDefinitionKey\":\"review\"}]", "INVALID_CONFIGURATION")]
    [InlineData("[null]", "INVALID_CONFIGURATION")]
    [InlineData("{}", "INVALID_CONFIGURATION")]
    [InlineData("[{\"taskDefinitionKey\":\"review\",\"canReject\":true}]", "INVALID_CONFIGURATION")]
    [InlineData("[{\"taskDefinitionKey\":\"review\",\"rejectTo\":[\"missing\"]}]", "INVALID_REJECT_TARGET")]
    public void InvalidConfigurationReturnsNodeIssues(string json, string code)
    {
        var result = WorkflowArtifactCompiler.Compile(new() { BpmnXml = Xml, NodeConfigJson = json });
        Assert.False(result.Valid);
        Assert.Contains(result.Issues, x => x.Code == code && x.Severity == "error");
    }

    [Fact]
    public void DanglingFlowAndDuplicateXmlIdsCannotBeDeployed()
    {
        var result = WorkflowArtifactCompiler.Compile(new() { BpmnXml = Xml.Replace("targetRef=\"review\"", "targetRef=\"absent\"").Replace("id=\"end\"", "id=\"review\""), NodeConfigJson = Config });
        Assert.False(result.Valid);
        Assert.Contains(result.Issues, x => x.Code == "DUPLICATE_ID");
        Assert.Contains(result.Issues, x => x.Code == "INVALID_FLOW_REFERENCE");
    }

    [Fact]
    public void DtdAndExternalEntityAreRejected()
    {
        var result = WorkflowArtifactCompiler.Compile(new() { BpmnXml = "<!DOCTYPE definitions [<!ENTITY x SYSTEM 'file:///unreadable'>]>" + Xml });
        Assert.False(result.Valid);
        Assert.Contains(result.Issues, x => x.Code == "INVALID_XML");
    }

    [Fact]
    public void ManagedParallelTaskGetsItsBindingFromBpmn()
    {
        var xml = Xml.Replace("<endEvent id=\"end\"/>",
            "<userTask id=\"joint\"><multiInstanceLoopCharacteristics isSequential=\"false\"/></userTask><endEvent id=\"end\"/>");
        var result = WorkflowArtifactCompiler.Compile(new() { BpmnXml = xml, NodeConfigJson = Config });
        Assert.True(result.Valid, string.Join(";", result.Issues.Select(x => x.Message)));
        var node = WorkflowArtifactCompiler.ReadNodeMap(WorkflowArtifactCompiler.Parse(result.BpmnXml))["joint"];
        Assert.Equal("multiple", node.Assignment!.Mode);
        Assert.StartsWith("assignees_", node.Assignment.VariableName);
        Assert.DoesNotContain("assignees_", result.NodeConfigJson);
    }

    [Fact]
    public async Task EmbeddedConfigurationIsReadFromExactFlowableDefinitionWithoutConsultingProjection()
    {
        var artifact = WorkflowArtifactCompiler.Compile(new() { BpmnXml = Xml, NodeConfigJson = Config });
        var repository = Proxy<IFlowableRepositoryService>((method, args) => method switch
        {
            "GetProcessDefinitionByKeyAndVersionAsync" => Task.FromResult(new FlowableProcessDefinition { Id = "workbench_test:12:engine", Key = "workbench_test", Version = 12 }),
            "GetBpmnXmlByDefinitionIdAsync" => args![0]!.Equals("workbench_test:12:engine") ? Task.FromResult(artifact.BpmnXml) : throw new Exception("Wrong engine definition"),
            _ => throw new Exception("Unexpected query: " + method)
        });
        var store = Proxy<IWorkflowReliabilityStore>((_, _) => throw new Exception("Projection must not become truth"));
        var es = Proxy<IElasticSearchService>((_, _) => throw new Exception("ES must not become truth"));
        var deployment = new BpmnDeploymentAppService(repository, es, store, null!, null!, Options.Create(new Dm8Options { Enabled = true }), NullLogger<BpmnDeploymentAppService>.Instance);
        var provider = new Dm8ProcessSlotConfigProvider(store, es, Options.Create(new Dm8Options { Enabled = true }), NullLogger<Dm8ProcessSlotConfigProvider>.Instance, repository, deployment);
        var map = await provider.GetNodeSemanticMapAsync("workbench_test", 12);
        Assert.True(map["review"].CanReassign);
        Assert.True(map["review"].IsStarterNode);
    }

    [Fact]
    public async Task WorkbenchAssetReadsEngineResourceWithoutProjection()
    {
        var artifact = WorkflowArtifactCompiler.Compile(new() { BpmnXml = Xml, NodeConfigJson = Config });
        var repository = Proxy<IFlowableRepositoryService>((method, _) => method switch
        {
            "GetLatestProcessDefinitionByKeyAsync" => Task.FromResult(new FlowableProcessDefinition { Id = "workbench_test:13:engine", Key = "workbench_test", Version = 13 }),
            "GetBpmnXmlByDefinitionIdAsync" => Task.FromResult(artifact.BpmnXml),
            _ => throw new Exception("Unexpected query")
        });
        var service = new WorkflowWorkbenchAppService(repository, null!, null!);
        var asset = await service.GetArtifactAsync("workbench_test");
        Assert.Equal(artifact.NodeConfigJson, asset.NodeConfigJson);
    }

    [Fact]
    public async Task RunnerReadsTheTasksExactDefinitionAfterOverwrite()
    {
        var config = @"[{""taskDefinitionKey"":""review"",""inputHints"":[{""name"":""decision"",""stage"":""complete""}]}]";
        var artifact = WorkflowArtifactCompiler.Compile(new() { BpmnXml = Xml, NodeConfigJson = config });
        var repository = Proxy<IFlowableRepositoryService>((method, args) => method switch
        {
            "GetProcessDefinitionByKeyAndVersionAsync" when args![0]!.Equals("workbench_test") && args[1]!.Equals(4)
                => Task.FromResult(new FlowableProcessDefinition { Id = "workbench_test:4:engine", Key = "workbench_test", Version = 4 }),
            "GetBpmnXmlByDefinitionIdAsync" when args![0]!.Equals("workbench_test:4:engine") => Task.FromResult(artifact.BpmnXml),
            _ => throw new Exception("Runner must not read the latest definition or projection")
        });
        var service = new WorkflowWorkbenchAppService(repository, null!, null!);
        var result = await service.GetArtifactAsync("workbench_test", 4);
        Assert.Equal(4, result.Definition.Version);
        using var json = JsonDocument.Parse(result.NodeConfigJson);
        Assert.Equal("decision", json.RootElement[0].GetProperty("inputHints")[0].GetProperty("name").GetString());
        await Assert.ThrowsAsync<BusinessException>(() => service.GetArtifactAsync("workbench_test", 0));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[null]")]
    [InlineData("[{\"name\":\"\",\"stage\":\"complete\"}]")]
    [InlineData("[{\"name\":\"flag\",\"stage\":\"unknown\"}]")]
    public void InvalidInputHintsCannotBePublished(string hints)
    {
        var config = "[{\"taskDefinitionKey\":\"review\",\"inputHints\":" + hints + "}]";
        var result = WorkflowArtifactCompiler.Compile(new() { BpmnXml = Xml, NodeConfigJson = config });
        Assert.Contains(result.Issues, issue => issue.Code == "INVALID_CONFIGURATION");
        Assert.False(result.Valid);
    }

    [Fact]
    public async Task CallbackResolvesTheInstancesEngineVersionAfterOverwrite()
    {
        object? observedVersion = null;
        var slots = Proxy<IProcessSlotConfigProvider>((method, args) =>
        {
            observedVersion = args![1];
            return Task.FromResult(new Dictionary<string, NodeSemanticInfo>
            {
                ["review"] = new() { CallbackUrlSpecified = true, CallbackUrl = null! }
            });
        });
        var service = new ProcessCallbackAppService(null!, null!, slots, null!, Options.Create(new Dm8Options()), NullLogger<ProcessCallbackAppService>.Instance);
        var method = typeof(ProcessCallbackAppService).GetMethod("ResolveNodeCallbackUrlAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var url = await (Task<string?>)method.Invoke(service, new object?[] { "review", "workbench_test", "https://business.invalid/callback", 7 })!;
        Assert.Equal(7, observedVersion);
        Assert.Null(url);
    }

    [Fact]
    public async Task CallbackDoesNotGuessAnotherTargetWhenBoundConfigurationCannotBeRead()
    {
        var slots = Proxy<IProcessSlotConfigProvider>((_, _) => throw new InvalidOperationException("engine unavailable"));
        var service = new ProcessCallbackAppService(null!, null!, slots, null!, Options.Create(new Dm8Options()), NullLogger<ProcessCallbackAppService>.Instance);
        var method = typeof(ProcessCallbackAppService).GetMethod("ResolveNodeCallbackUrlAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var url = await (Task<string?>)method.Invoke(service, new object?[] { "review", "workbench_test", "https://business.invalid/callback", 7 })!;
        Assert.Null(url);
    }

    [Fact]
    public async Task CallbackAuditIsScopedToTheSameInstance()
    {
        object? observedInstance = null;
        var es = Proxy<IElasticSearchService>((method, args) =>
        {
            observedInstance = args![1];
            return Task.FromResult(new List<ProcessAuditRecord>());
        });
        var service = new ProcessCallbackAppService(es, null!, null!, null!, Options.Create(new Dm8Options()), NullLogger<ProcessCallbackAppService>.Instance);
        var method = typeof(ProcessCallbackAppService).GetMethod("BuildNodeCallbackContextAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)method.Invoke(service, new object?[] { "old-round", "business", "workbench_test", "review", new ProcessMetadataDocument { ProcessDefinitionKey = "workbench_test" } })!;
        Assert.Equal("old-round", observedInstance);
    }

    [Fact]
    public void SparseConfigurationAllowsEmptyArrayAndOmitsStarterPlaceholder()
    {
        var emptyResult = WorkflowArtifactCompiler.Compile(new() { BpmnXml = Xml, NodeConfigJson = "[]" });
        Assert.True(emptyResult.Valid, string.Join(";", emptyResult.Issues.Select(x => x.Message)));
        Assert.Equal("[]", emptyResult.NodeConfigJson);
        var emptyMap = WorkflowArtifactCompiler.ReadNodeMap(WorkflowArtifactCompiler.Parse(emptyResult.BpmnXml));
        Assert.True(emptyMap["review"].IsStarterNode);

        var twoTaskXml = @"
        <definitions xmlns=""http://www.omg.org/spec/BPMN/20100524/MODEL"" xmlns:flowable=""http://flowable.org/bpmn"" targetNamespace=""urn:test"">
          <process id=""workbench_two_step"" name=""两步测试"" isExecutable=""true"">
            <startEvent id=""start""/>
            <userTask id=""review"" flowable:assignee=""${starterAssignee}""/>
            <userTask id=""approve""/>
            <endEvent id=""end""/>
            <sequenceFlow id=""f1"" sourceRef=""start"" targetRef=""review""/>
            <sequenceFlow id=""f2"" sourceRef=""review"" targetRef=""approve""/>
            <sequenceFlow id=""f3"" sourceRef=""approve"" targetRef=""end""/>
          </process>
        </definitions>";
        var sparseConfig = @"[{""taskDefinitionKey"":""approve"",""rejectTo"":[""review""]}]";
        var twoStepResult = WorkflowArtifactCompiler.Compile(new() { BpmnXml = twoTaskXml, NodeConfigJson = sparseConfig });
        Assert.True(twoStepResult.Valid, string.Join(";", twoStepResult.Issues.Select(x => x.Message)));
        var twoStepMap = WorkflowArtifactCompiler.ReadNodeMap(WorkflowArtifactCompiler.Parse(twoStepResult.BpmnXml));
        Assert.True(twoStepMap["review"].IsStarterNode);
        Assert.False(twoStepMap["approve"].IsStarterNode);
        Assert.True(twoStepMap["approve"].CanReject);
        Assert.Single(twoStepMap["approve"].RejectOptions);
        Assert.Equal("review", twoStepMap["approve"].RejectOptions[0].RejectCode);
    }

    [Fact]
    public void DuplicateExclusiveBranchConditionCannotBePublished()
    {
        static string BuildBranchXml(string secondCondition) => $@"
        <definitions xmlns=""http://www.omg.org/spec/BPMN/20100524/MODEL""
                     xmlns:xsi=""http://www.w3.org/2001/XMLSchema-instance""
                     xmlns:flowable=""http://flowable.org/bpmn""
                     targetNamespace=""urn:test"">
          <process id=""dup_branch_test"" name=""分支重复测试"" isExecutable=""true"">
            <startEvent id=""start""/>
            <userTask id=""review"" flowable:assignee=""${{starterAssignee}}""/>
            <exclusiveGateway id=""gw""/>
            <userTask id=""yesTask"" name=""联合主席审批""/>
            <userTask id=""noTask"" name=""主管审批""/>
            <endEvent id=""end""/>
            <sequenceFlow id=""f1"" sourceRef=""start"" targetRef=""review""/>
            <sequenceFlow id=""f2"" sourceRef=""review"" targetRef=""gw""/>
            <sequenceFlow id=""flowYes"" name=""是"" sourceRef=""gw"" targetRef=""yesTask"">
              <conditionExpression xsi:type=""bpmn:tFormalExpression"">${{ac == true}}</conditionExpression>
            </sequenceFlow>
            <sequenceFlow id=""flowNo"" name=""否"" sourceRef=""gw"" targetRef=""noTask"">
              <conditionExpression xsi:type=""bpmn:tFormalExpression"">{secondCondition}</conditionExpression>
            </sequenceFlow>
            <sequenceFlow id=""f3"" sourceRef=""yesTask"" targetRef=""end""/>
            <sequenceFlow id=""f4"" sourceRef=""noTask"" targetRef=""end""/>
          </process>
        </definitions>";

        var dupResult = WorkflowArtifactCompiler.Compile(new() { BpmnXml = BuildBranchXml("${ac==true}"), NodeConfigJson = "[]" });
        Assert.False(dupResult.Valid);
        Assert.Contains(dupResult.Issues, x => x.Code == "DUPLICATE_BRANCH_CONDITION" && x.ElementId == "flowNo" && x.Severity == "error");

        var distinctResult = WorkflowArtifactCompiler.Compile(new() { BpmnXml = BuildBranchXml("${ac == false}"), NodeConfigJson = "[]" });
        Assert.True(distinctResult.Valid, string.Join(";", distinctResult.Issues.Select(x => x.Message)));
    }

    private static T Proxy<T>(Func<string, object?[]?, object?> handler) where T : class
    {
        var value = DispatchProxy.Create<T, Handler>();
        ((Handler)(object)value).Execute = handler;
        return value;
    }
    public class Handler : DispatchProxy
    {
        public Func<string, object?[]?, object?> Execute { get; set; } = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Execute(method!.Name, args);
    }
}
