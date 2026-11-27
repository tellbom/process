using System.Security.Claims;
using FlowableWrapper.Application.Services;
using FlowableWrapper.Configuration;
using FlowableWrapper.Domain.ElasticSearch;
using FlowableWrapper.Domain.Flowable;
using FlowableWrapper.Domain.Reliability;
using FlowableWrapper.Infrastructure.CurrentUser;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace FlowableWrapper.Test.ProcessCenter;

public class WorkflowDisplayNameTests
{
    [Fact]
    public void ResolvesNameClaimsInConfiguredOrderAndKeepsEmployeeIdSeparate()
    {
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var jwt = Options.Create(new JwtOptions
        {
            UseridClaim = "employee_id",
            UserNameClaim = "custom_name",
            FallbackUserNameClaims = new[] { "cn", "name" }
        });
        accessor.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("employee_id", "EMP-001"),
            new Claim("custom_name", " "),
            new Claim("name", "其他名字"),
            new Claim("cn", " 张三 ")
        }, "test"));

        var user = new HttpContextCurrentUser(accessor, jwt);
        Assert.Equal("EMP-001", user.UserId);
        Assert.Equal("张三", user.UserName);

        accessor.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("employee_id", "EMP-001")
        }, "test"));
        Assert.Null(user.UserName);
    }

    [Fact]
    public void HistoryUsesFlowableTitleAndExcludesUnfinishedAndCanceledApprovals()
    {
        var flow = new ProcessMetadataDocument { ProcessInstanceId = "instance" };
        var history = new[]
        {
            Task("complete", "部门审签", "EMP-002", ended: true),
            Task("active", "等待审签", "EMP-001", ended: false),
            Task("canceled", "会签", "EMP-001", ended: true, deleteReason: "Change activity to submit")
        };
        var projection = new[]
        {
            Audit("complete", "EMP-002", "李四", "approve"),
            Audit("active", "EMP-001", "张三", "approve"),
            Audit("canceled", "EMP-001", "张三", "approve"),
            Audit("canceled", "EMP-001", "张三", "reject")
        };

        var records = WorkflowAuditHistory.Merge(flow, history, projection, Array.Empty<WorkflowTaskAction>());
        Assert.Collection(records,
            record =>
            {
                Assert.Equal("会签", record.NodeName);
                Assert.Equal("reject", record.Action);
            },
            record =>
            {
                Assert.Equal("部门审签", record.NodeName);
                Assert.Equal("EMP-002", record.OperatorId);
                Assert.Equal("李四", record.OperatorName);
            });
    }

    [Fact]
    public void RestoresApprovalDetailsFromDm8AfterTheEngineCompletes()
    {
        var flow = new ProcessMetadataDocument { ProcessInstanceId = "instance", BusinessId = "business" };
        var task = Task("complete", "部门审签", "EMP-002", ended: true);
        var action = new WorkflowTaskAction
        {
            TaskId = task.Id, ActionType = "complete", OperatorId = "EMP-002", OperatorName = "李四",
            ResultState = "reconcile_required", RequestJson = "{\"Comment\":\"同意\"}"
        };

        var record = Assert.Single(WorkflowAuditHistory.Merge(flow, new[] { task },
            Array.Empty<ProcessAuditRecord>(), new[] { action }));
        Assert.Equal("同意", record.Comment);
        Assert.Equal("李四", record.OperatorName);
        Assert.Equal("部门审签", record.NodeName);
    }

    internal static WorkflowDisplayNames DisplayNames() => new(null!,
        new HttpContextCurrentUser(new HttpContextAccessor(), Options.Create(new JwtOptions())),
        Options.Create(new Dm8Options()), NullLogger<WorkflowDisplayNames>.Instance);

    private static FlowableHistoricTask Task(string id, string title, string assignee, bool ended, string? deleteReason = null)
        => new() { Id = id, TaskDefinitionKey = id, Name = title, Assignee = assignee,
            EndTime = ended ? new DateTime(2026, 11, 17, 8, 0, 0, DateTimeKind.Utc) : null,
            DeleteReason = deleteReason! };

    private static ProcessAuditRecord Audit(string id, string userId, string name, string action)
        => new() { Id = id, TaskId = id, ProcessInstanceId = "instance", Action = action,
            OperatorId = userId, OperatorName = name, NodeName = "旧索引名称" };
}
