using FlowableWrapper.Application.Slots;
using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace FlowableWrapper.Application.Dtos
{
    /// <summary>
    /// 启动流程请求
    /// </summary>
    public class StartProcessRequest
    {
        /// <summary>发起人姓名。留空时按 JWT 姓名 claim 配置解析。</summary>
        [StringLength(128)]
        public string? UserName { get; set; }

        [Required(ErrorMessage = "businessType 不能为空")]
        public string BusinessType { get; set; }

        [Required(ErrorMessage = "businessId 不能为空")]
        public string BusinessId { get; set; }

        /// <summary>
        /// 业务单据标题，用于待办列表直接展示。调用方未传时返回空值，
        /// 流程中心不会从 businessVariables 猜测标题字段。
        /// </summary>
        public string? BusinessTitle { get; set; }

        /// <summary>
        /// Stable caller request identifier. Network retries must reuse it.
        /// A new approval round must use a new value.
        /// </summary>
        public string? RequestId { get; set; }

        public Dictionary<string, WorkflowStartAssignment> NodeAssignments { get; set; } = new();
        public Dictionary<string, object> BusinessVariables { get; set; } = new();
        public CallbackConfigDto? Callback { get; set; }
    }

    public sealed class WorkflowStartAssignment
    {
        public List<string> Candidates { get; set; } = new();
        public List<string> DefaultUsers { get; set; } = new();
        public string? Description { get; set; }
    }

    public class CallbackConfigDto
    {
        public string Url { get; set; }
        public int TimeoutSeconds { get; set; } = 30;
        public int RetryCount { get; set; } = 3;
        public Dictionary<string, string> Headers { get; set; }
            = new Dictionary<string, string>();
    }

    public class StartProcessResponse
    {
        public string ProcessInstanceId { get; set; }
        public string BusinessId { get; set; }
        public string FirstTaskId { get; set; }
        public string FirstNodeSemantic { get; set; }
        public string FirstPageCode { get; set; }
    }

    /// <summary>
    /// 流程列表查询请求
    /// </summary>
    public class ProcessListRequest
    {
        public string? BusinessId { get; set; }
        public string? BusinessType { get; set; }
        public string? Status { get; set; }
        public string? CreatedBy { get; set; }
        public DateTime? CreatedTimeFrom { get; set; }
        public DateTime? CreatedTimeTo { get; set; }
        public int PageIndex { get; set; } = 1;
        public int PageSize { get; set; } = 20;
        /// <summary>游标分页用于全部流程；DM8 和 ES 各自使用对应存储的稳定排序游标。</summary>
        public bool UseCursor { get; set; }
        public string? Cursor { get; set; }
    }
}
