using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using FlowableWrapper.Api.Controllers;
using FlowableWrapper.Application.Dtos;
using FlowableWrapper.Application.Services;
using FlowableWrapper.Configuration;
using FlowableWrapper.Domain.Abstractions;
using FlowableWrapper.Domain.Flowable;
using FlowableWrapper.Domain.Reliability;
using FlowableWrapper.Domain.Services;
using FlowableWrapper.HttpApi.Controllers;
using FlowableWrapper.Infrastructure.Caching;
using FlowableWrapper.Infrastructure.CurrentUser;
using FlowableWrapper.Infrastructure.Dm8;
using FlowableWrapper.Infrastructure.Readiness;
using FlowableWrapper.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Xunit;

namespace FlowableWrapper.Test.ProcessCenter;

public class WorkflowOptimizationTests
{
    [Fact]
    public async Task ReadinessProbeSucceedsWhenCallbackWorkerDisabledAndRedisEsDegraded()
    {
        var pingCalled = false;
        var services = new ServiceCollection();
        services.AddScoped(_ => Proxy<IWorkflowReliabilityStore>((method, _) =>
        {
            if (method == nameof(IWorkflowReliabilityStore.PingAsync))
            {
                pingCalled = true;
                return Task.CompletedTask;
            }
            throw new Exception("Should use PingAsync instead of full table scan: " + method);
        }));
        services.AddScoped(_ => Proxy<IFlowableRepositoryService>((method, _) =>
            Task.FromResult<FlowableProcessDefinition?>(null)));
        using var sp = services.BuildServiceProvider();

        var redis = Proxy<IConnectionMultiplexer>((_, _) => throw new InvalidOperationException("redis down"));
        var es = Proxy<IElasticSearchService>((_, _) => throw new InvalidOperationException("es down"));
        var warmup = new ReadinessWarmupService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            redis,
            es,
            new CallbackWorkerTelemetry(),
            new ApplicationReadinessState(),
            Options.Create(new ReadinessOptions { Enabled = true, RequireRedis = false, RequireElasticSearch = false }),
            Options.Create(new Dm8Options { Enabled = true }),
            Options.Create(new CallbackWorkerOptions { Enabled = false }),
            NullLogger<ReadinessWarmupService>.Instance);

        var dependencies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await warmup.ProbeDependenciesAsync(dependencies, CancellationToken.None);

        Assert.True(pingCalled);
        Assert.Equal("degraded", dependencies["redis"]);
        Assert.Equal("ready", dependencies["dm8"]);
        Assert.Equal("ready", dependencies["flowable"]);
        Assert.Equal("degraded_allowed", dependencies["elasticsearch"]);
        Assert.Equal("disabled", dependencies["callbackWorker"]);
    }

    [Fact]
    public async Task DefinitionCacheReusesParsedBpmnAndDocumentResolveMatchesXmlResolve()
    {
        const string xml = @"<definitions xmlns=""http://www.omg.org/spec/BPMN/20100524/MODEL"" xmlns:flowable=""http://flowable.org/bpmn"" targetNamespace=""urn:test""><process id=""cache_proc"" isExecutable=""true""><startEvent id=""start""/><userTask id=""first"" flowable:assignee=""${starterAssignee}""/><userTask id=""second"" name=""复审"" flowable:assignee=""${secondUser}""/><sequenceFlow id=""f1"" sourceRef=""start"" targetRef=""first""/><sequenceFlow id=""f2"" sourceRef=""first"" targetRef=""second""/></process></definitions>";
        var loadCount = 0;
        using var cache = new WorkflowDefinitionCache();

        var first = await cache.GetOrLoadBpmnAsync("cache_proc:1:id", () =>
        {
            loadCount++;
            return Task.FromResult(xml);
        });
        var second = await cache.GetOrLoadBpmnAsync("cache_proc:1:id", () =>
        {
            loadCount++;
            return Task.FromResult(xml);
        });

        Assert.Equal(1, loadCount);
        Assert.Same(first.Document, second.Document);

        var fromXml = WorkflowNextStepResolver.Resolve(xml, "first", new());
        var fromDoc = WorkflowNextStepResolver.Resolve(second.Document, "first", new());
        Assert.Equal(fromXml.Resolved, fromDoc.Resolved);
        Assert.Equal(Assert.Single(fromXml.NextNodes).Id, Assert.Single(fromDoc.NextNodes).Id);
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(true, true, "张三")]
    public async Task TrustedJwtHandlerSupportsHeaderIdentityOnlyWhenEnabled(
        bool allowHeaderIdentity,
        bool expectedSucceeded,
        string? expectedName)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["X-User-Id"] = "EMP007";
        context.Request.Headers["X-User-Name"] = "%E5%BC%A0%E4%B8%89";

        var jwtOptions = Options.Create(new JwtOptions
        {
            UseridClaim = "preferred_username",
            UserNameClaim = "name",
            AllowHeaderIdentity = allowHeaderIdentity
        });

        var optionsMonitor = Proxy<IOptionsMonitor<AuthenticationSchemeOptions>>((method, args) =>
            method == "get_CurrentValue" || method == "Get"
                ? new AuthenticationSchemeOptions()
                : null);

        var handler = new TrustedJwtAuthenticationHandler(
            optionsMonitor,
            NullLoggerFactory.Instance,
            UrlEncoder.Default,
            new SystemClock(),
            jwtOptions);

        await handler.InitializeAsync(
            new AuthenticationScheme("Bearer", null, typeof(TrustedJwtAuthenticationHandler)),
            context);
        var result = await handler.AuthenticateAsync();

        Assert.Equal(expectedSucceeded, result.Succeeded);
        if (expectedSucceeded)
        {
            context.User = result.Principal!;
            var accessor = new HttpContextAccessor { HttpContext = context };
            var currentUser = new HttpContextCurrentUser(accessor, jwtOptions);
            Assert.Equal("EMP007", currentUser.UserId);
            Assert.Equal(expectedName, currentUser.UserName);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void DelegatedOperatorModeAllowsActingOnBehalfOfEmployeeId(bool allowDelegated, bool allowed)
    {
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[]
                {
                    new Claim("preferred_username", "EMP_ADMIN")
                }, "test"))
            }
        };
        var jwtOptions = Options.Create(new JwtOptions
        {
            UseridClaim = "preferred_username",
            AllowDelegatedOperator = allowDelegated
        });
        var currentUser = new HttpContextCurrentUser(accessor, jwtOptions);
        var service = new TaskExecutionAppService(
            null!, null!, null!, null!,
            currentUser,
            NullLogger<TaskExecutionAppService>.Instance,
            null!, null!, null!,
            Options.Create(new Dm8Options()),
            jwtOptions: jwtOptions);

        var method = typeof(TaskExecutionAppService).GetMethod("ResolveOperatorId", BindingFlags.Instance | BindingFlags.NonPublic)!;
        if (allowed)
        {
            var resolved = (string)method.Invoke(service, new object?[] { "EMP_002" })!;
            Assert.Equal("EMP_002", resolved);
        }
        else
        {
            var ex = Assert.Throws<TargetInvocationException>(() => method.Invoke(service, new object?[] { "EMP_002" }));
            var biz = Assert.IsType<BusinessException>(ex.InnerException);
            Assert.Equal("OPERATOR_MISMATCH", biz.Code);
        }
    }

    [Theory]
    [InlineData("serial", true)]
    [InlineData("branch", true)]
    [InlineData("parallel", true)]
    public void WorkbenchStarterTemplatesCompileCleanly(string kind, bool expectedValid)
    {
        const string cb = @"<flowable:field name=""requestMethod""><flowable:string>POST</flowable:string></flowable:field><flowable:field name=""requestUrl""><flowable:expression>${frameworkCallbackUrl}</flowable:expression></flowable:field>";
        var (xml, config) = kind switch
        {
            "serial" => (
                $@"<?xml version=""1.0"" encoding=""UTF-8""?><bpmn:definitions xmlns:bpmn=""http://www.omg.org/spec/BPMN/20100524/MODEL"" xmlns:flowable=""http://flowable.org/bpmn"" targetNamespace=""urn:test""><bpmn:process id=""tpl_serial"" name=""多级串行"" isExecutable=""true""><bpmn:startEvent id=""StartEvent_1""/><bpmn:userTask id=""Task_1"" name=""发起申请"" flowable:assignee=""${{starterAssignee}}""/><bpmn:userTask id=""Task_Dept"" name=""部门初审""/><bpmn:userTask id=""Task_Leader"" name=""领导终审""/><bpmn:serviceTask id=""Callback_1"" flowable:type=""http""><bpmn:extensionElements>{cb}</bpmn:extensionElements></bpmn:serviceTask><bpmn:endEvent id=""EndEvent_1""/><bpmn:sequenceFlow id=""F1"" sourceRef=""StartEvent_1"" targetRef=""Task_1""/><bpmn:sequenceFlow id=""F2"" sourceRef=""Task_1"" targetRef=""Task_Dept""/><bpmn:sequenceFlow id=""F3"" sourceRef=""Task_Dept"" targetRef=""Task_Leader""/><bpmn:sequenceFlow id=""F4"" sourceRef=""Task_Leader"" targetRef=""Callback_1""/><bpmn:sequenceFlow id=""F5"" sourceRef=""Callback_1"" targetRef=""EndEvent_1""/></bpmn:process></bpmn:definitions>",
                @"[{""taskDefinitionKey"":""Task_1""},{""taskDefinitionKey"":""Task_Dept"",""rejectTo"":[""Task_1""]},{""taskDefinitionKey"":""Task_Leader"",""rejectTo"":[""Task_1""]}]"
            ),
            "branch" => (
                $@"<?xml version=""1.0"" encoding=""UTF-8""?><bpmn:definitions xmlns:bpmn=""http://www.omg.org/spec/BPMN/20100524/MODEL"" xmlns:xsi=""http://www.w3.org/2001/XMLSchema-instance"" xmlns:flowable=""http://flowable.org/bpmn"" targetNamespace=""urn:test""><bpmn:process id=""tpl_branch"" name=""条件分支"" isExecutable=""true""><bpmn:startEvent id=""StartEvent_1""/><bpmn:userTask id=""Task_1"" name=""发起申请"" flowable:assignee=""${{starterAssignee}}""/><bpmn:userTask id=""Task_Review"" name=""初审办理""/><bpmn:exclusiveGateway id=""Gateway_1"" default=""Flow_DirectEnd""/><bpmn:userTask id=""Task_Final"" name=""领导复审""/><bpmn:serviceTask id=""Callback_1"" flowable:type=""http""><bpmn:extensionElements>{cb}</bpmn:extensionElements></bpmn:serviceTask><bpmn:endEvent id=""EndEvent_1""/><bpmn:sequenceFlow id=""F1"" sourceRef=""StartEvent_1"" targetRef=""Task_1""/><bpmn:sequenceFlow id=""F2"" sourceRef=""Task_1"" targetRef=""Task_Review""/><bpmn:sequenceFlow id=""F3"" sourceRef=""Task_Review"" targetRef=""Gateway_1""/><bpmn:sequenceFlow id=""Flow_NeedFinal"" sourceRef=""Gateway_1"" targetRef=""Task_Final""><bpmn:conditionExpression xsi:type=""bpmn:tFormalExpression"">${{needFinal == true}}</bpmn:conditionExpression></bpmn:sequenceFlow><bpmn:sequenceFlow id=""Flow_DirectEnd"" sourceRef=""Gateway_1"" targetRef=""Callback_1""/><bpmn:sequenceFlow id=""F4"" sourceRef=""Task_Final"" targetRef=""Callback_1""/><bpmn:sequenceFlow id=""F5"" sourceRef=""Callback_1"" targetRef=""EndEvent_1""/></bpmn:process></bpmn:definitions>",
                @"[{""taskDefinitionKey"":""Task_1""},{""taskDefinitionKey"":""Task_Review"",""rejectTo"":[""Task_1""]},{""taskDefinitionKey"":""Task_Final"",""rejectTo"":[""Task_1""]}]"
            ),
            _ => (
                $@"<?xml version=""1.0"" encoding=""UTF-8""?><bpmn:definitions xmlns:bpmn=""http://www.omg.org/spec/BPMN/20100524/MODEL"" xmlns:flowable=""http://flowable.org/bpmn"" targetNamespace=""urn:test""><bpmn:process id=""tpl_parallel"" name=""多人会签"" isExecutable=""true""><bpmn:startEvent id=""StartEvent_1""/><bpmn:userTask id=""Task_1"" name=""发起申请"" flowable:assignee=""${{starterAssignee}}""/><bpmn:userTask id=""Task_Countersign"" name=""多人会签""><bpmn:multiInstanceLoopCharacteristics isSequential=""false""/></bpmn:userTask><bpmn:serviceTask id=""Callback_1"" flowable:type=""http""><bpmn:extensionElements>{cb}</bpmn:extensionElements></bpmn:serviceTask><bpmn:endEvent id=""EndEvent_1""/><bpmn:sequenceFlow id=""F1"" sourceRef=""StartEvent_1"" targetRef=""Task_1""/><bpmn:sequenceFlow id=""F2"" sourceRef=""Task_1"" targetRef=""Task_Countersign""/><bpmn:sequenceFlow id=""F3"" sourceRef=""Task_Countersign"" targetRef=""Callback_1""/><bpmn:sequenceFlow id=""F4"" sourceRef=""Callback_1"" targetRef=""EndEvent_1""/></bpmn:process></bpmn:definitions>",
                @"[{""taskDefinitionKey"":""Task_1""},{""taskDefinitionKey"":""Task_Countersign"",""rejectTo"":[""Task_1""]}]"
            )
        };

        var compiled = WorkflowArtifactCompiler.Compile(new WorkflowArtifactRequest
        {
            BpmnXml = xml,
            NodeConfigJson = config
        });
        Assert.Equal(expectedValid, compiled.Valid);
        Assert.Empty(compiled.Issues.Where(i => i.Severity == "error"));
    }

    [Fact]
    public void ReadOnlyQueryEndpointsAllowAnonymousWhileMutationEndpointsRequireAuthentication()
    {
        static bool AllowsAnonymous(Type controller, string methodName)
        {
            var method = controller.GetMethod(methodName)!;
            return controller.IsDefined(typeof(AllowAnonymousAttribute), inherit: true)
                || method.IsDefined(typeof(AllowAnonymousAttribute), inherit: true);
        }

        Assert.True(AllowsAnonymous(typeof(ProcessQueryController), nameof(ProcessQueryController.GetAuditHistory)));
        Assert.True(AllowsAnonymous(typeof(ProcessQueryController), nameof(ProcessQueryController.GetProgress)));
        Assert.True(AllowsAnonymous(typeof(ProcessQueryController), nameof(ProcessQueryController.GetStatus)));
        Assert.True(AllowsAnonymous(typeof(ProcessQueryController), nameof(ProcessQueryController.GetProcessList)));
        Assert.True(AllowsAnonymous(typeof(ProcessFlowRenderController), nameof(ProcessFlowRenderController.GetFlowRender)));
        Assert.True(AllowsAnonymous(typeof(ProcessOperationsController), nameof(ProcessOperationsController.Get)));
        Assert.True(AllowsAnonymous(typeof(BpmnController), nameof(BpmnController.GetNodes)));
        Assert.True(AllowsAnonymous(typeof(BpmnController), nameof(BpmnController.GetStartability)));
        Assert.True(AllowsAnonymous(typeof(BpmnController), nameof(BpmnController.GetDeploymentStatus)));
        Assert.True(AllowsAnonymous(typeof(WorkflowWorkbenchController), nameof(WorkflowWorkbenchController.Definitions)));
        Assert.True(AllowsAnonymous(typeof(WorkflowWorkbenchController), nameof(WorkflowWorkbenchController.Artifact)));
        Assert.True(AllowsAnonymous(typeof(WorkflowWorkbenchController), nameof(WorkflowWorkbenchController.Readiness)));
        Assert.True(AllowsAnonymous(typeof(WorkflowWorkbenchController), nameof(WorkflowWorkbenchController.Variables)));

        Assert.False(AllowsAnonymous(typeof(ProcessController), nameof(ProcessController.StartProcess)));
        Assert.False(AllowsAnonymous(typeof(ProcessController), nameof(ProcessController.TerminateProcess)));
        Assert.False(AllowsAnonymous(typeof(TaskController), nameof(TaskController.GetPendingTasks)));
        Assert.False(AllowsAnonymous(typeof(TaskController), nameof(TaskController.CompleteTask)));
        Assert.False(AllowsAnonymous(typeof(TaskController), nameof(TaskController.ReassignTask)));
        Assert.False(AllowsAnonymous(typeof(BpmnController), nameof(BpmnController.Deploy)));
        Assert.False(AllowsAnonymous(typeof(BpmnController), nameof(BpmnController.DeleteDeployment)));
        Assert.False(AllowsAnonymous(typeof(WorkflowWorkbenchController), nameof(WorkflowWorkbenchController.Compile)));
        Assert.False(AllowsAnonymous(typeof(WorkflowWorkbenchController), nameof(WorkflowWorkbenchController.NextStep)));
        Assert.False(AllowsAnonymous(typeof(FailedDeliveryAdminController), nameof(FailedDeliveryAdminController.Retry)));
    }

    private static T Proxy<T>(Func<string, object?[]?, object?> handler) where T : class
    {
        var value = DispatchProxy.Create<T, TestProxy>();
        ((TestProxy)(object)value).Execute = handler;
        return value;
    }

    public class TestProxy : DispatchProxy
    {
        public Func<string, object?[]?, object?> Execute { get; set; } = null!;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => Execute(method!.Name, args);
    }
}
