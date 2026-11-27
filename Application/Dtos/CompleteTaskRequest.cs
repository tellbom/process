using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using FlowableWrapper.Application.Slots;

namespace FlowableWrapper.Application.Dtos
{
    public class CompleteTaskRequest
    {
        [Required(ErrorMessage = "businessId 不能为空")]
        public string BusinessId { get; set; }

        /// <summary>
        /// 指定任务 ID（可选）
        /// 并行场景同一用户有多个任务时必填，从待办列表的 taskId 字段取值
        /// </summary>
        public string? TaskId { get; set; }

        /// <summary>操作人工号（可选，不传则使用当前 JWT 用户）</summary>
        public string? EmployeeId { get; set; }

        /// <summary>1=通过，2=驳回</summary>
        [Required(ErrorMessage = "action 不能为空")]
        public ApprovalAction Action { get; set; }

        /// <summary>
        /// 驳回模式代码（Action=Reject 时必填）
        /// 必须是当前节点 CanReject=true 且 RejectOptions 中存在的 rejectCode
        /// 示例：TO_STARTER / TO_DEPT_HEAD / TO_DEPT_APPROVE
        /// </summary>
        public string? RejectCode { get; set; }

        /// <summary>驳回原因（Action=Reject 时必填）</summary>
        public string? RejectReason { get; set; }

        /// <summary>审批意见（可选，写入审计记录）</summary>
        public string? Comment { get; set; }

        /// <summary>
        /// 下一节点选人（Action=Approve 且下一节点有 Slot 时填写）
        /// 框架通过 SlotVariableConverter 转换为 Flowable 变量
        /// </summary>
        public Dictionary<string, List<string>> NextAssignees { get; set; } = new();

        /// <summary>
        /// 业务变量（注入 Flowable，用于网关条件判断）
        /// 例：{ "needFeedback": true }
        /// </summary>
        public Dictionary<string, object> BusinessVariables { get; set; }
            = new Dictionary<string, object>();
    }
    /// <summary>
    /// 完成任务响应（修正版）
    ///
    /// ⚠ 移除了 ProcessEnded 字段
    /// 流程是否结束由 Flowable 自己走到 endEvent 后触发 HTTP Task 回调通知
    /// 框架在 ProcessCallbackAppService 中处理，更新 ES status = completed
    /// 前端查询流程状态请调用 GET /api/processes/{businessId}/progress
    /// </summary>
    public class CompleteTaskResponse
    {
        /// <summary>
        /// 操作是否成功
        /// </summary>
        public bool Success { get; set; }

        /// <summary>
        /// 提示信息
        /// </summary>
        public string Message { get; set; }
    }

    /// <summary>
    /// 转派任务请求
    /// </summary>
    public class ReassignTaskRequest
    {
        public string? ProcessInstanceId { get; set; }
        [Required(ErrorMessage = "businessId 不能为空")]
        public string BusinessId { get; set; }

        /// <summary>
        /// 指定转派哪个任务（可选）
        /// 并行场景下必传，单节点场景不传时转派该流程下所有待办任务
        /// </summary>
        [Required(ErrorMessage = "taskId 不能为空")]
        public string TaskId { get; set; }

        [Required(ErrorMessage = "newAssignees 不能为空")]
        public List<string> NewAssignees { get; set; } = new List<string>();

        /// <summary>
        /// 转派原因（可选，写入审计记录）
        /// </summary>
        public string Reason { get; set; }

        /// <summary>
        /// 操作人工号（可选，不传则使用当前 JWT 用户）
        /// </summary>
        public string? OperatorId { get; set; }
    }

    /// <summary>
    /// 终止流程请求
    /// </summary>
    public class TerminateProcessRequest
    {
        [Required(ErrorMessage = "businessId 不能为空")]
        public string BusinessId { get; set; }
        /// <summary>列表操作时传入所选轮次，防止历史记录误终止最新一轮。</summary>
        public string? ProcessInstanceId { get; set; }

        [Required(ErrorMessage = "reason 不能为空")]
        public string Reason { get; set; }
    }
}
