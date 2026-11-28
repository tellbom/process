# 流程中心 API 完整参考手册

本文档基于流程中心服务端源码编写，涵盖流程编排发布、流程生命周期、任务待办办理、全量审签历史查询、业务回调推送规范、投递运维及嵌入表单 iframe 通信协议。

> 相关文档：
> - [快速接入规范 (README.md)](../README.md)
> - [BPMN 极简编排设计说明](./workflow-authoring-simplification.md)
> - [流程开发工作台说明](./workflow-workbench.md)
> - [嵌入表单前端接入指南（前端仓库 `docs/iframe-integration.md`）](../../web/flow/web/docs/iframe-integration.md)

---

## 一、基础约定与认证模式

### 1.1 接口地址与统一包装
- **后端直连地址**：`http://<process-host>:5012`（测试环境：`http://192.168.124.2:5012`）
- **前端 Nginx 反代前缀**：`/process-api`（如 `http://192.168.124.2:1640/process-api/...`）
- **统一响应格式（`ApiResult<T>`）**：除 `BpmnController`（`/api/flowable/bpmn/*`）及迁移接口返回原始 DTO 外，其余业务接口统一包裹为：
  ```json
  {
    "success": true,
    "data": { ... },
    "message": null
  }
  ```
- **全局异常响应**：错误时按状态码返回 `{ "code": "...", "message": "..." }` 或 `{ "success": false, "message": "..." }`。

### 1.2 认证模式（OIDC / TrustedJwt）、免鉴权查询与姓名解析
流程中心在 `Program.cs` 中保留了**两种 JWT 解析模式**（通过 `Jwt:Mode` 配置切换），并配合接口分级鉴权：

| 模式 | `Jwt:Mode` | 适用场景 | 校验方式 |
|---|---|---|---|
| **OIDC 标准校验** | `Oidc`（默认） | 生产对接 Keycloak / 标准 OIDC | 使用 `Jwt:Authority` 拉取 JWKS 公钥严格校验 JWT 签名与过期时间（`MapInboundClaims=false` 保留原始 claim） |
| **内网信任外部 JWT** | `TrustedJwt` | 内网多系统协同（Keycloak / 公司级系统 JWT） | 使用 `TrustedJwtAuthenticationHandler` 无条件解析传入 Bearer JWT 中的 Claims（不向认证中心验签）；当 `Jwt:AllowHeaderIdentity=true` 且未传 Bearer Token 时，也支持通过 `X-User-Id` / `X-User-Name` 请求头识别操作人 |

> 两种模式都会经过 `HttpContextCurrentUser` 统一提取 `UserId`（默认 `preferred_username`，回退 `sub` / `employee_id` / `uid`）与 `UserName`（默认 `name`，回退 `FallbackUserNameClaims`）。

**Keycloak 中文姓名顺序自动纠正（`Jwt:PreferFamilyNameFirstForChinese=true`，默认开启）**：
- Keycloak 对中文用户通常返回 `given_name`（名）在前的 `"名 姓"`（如 `name="子强 付"`、`given_name="子强"`、`family_name="付"`）；
- 流程中心在读取 JWT 的 `name` 时，若检测到 `family_name` 或 `given_name` 含中文且 `name` 与 `"{given_name} {family_name}"`（或连写）一致，会自动按中国姓名习惯拼接为 **姓在前名在后**（`"付子强"`）；缺少 `name` 仅传 `family_name`/`given_name` 时同理拼接，纯英文名（如 `"John Smith"`）或公司级自定义姓名 claim（如 `cn`、`real_name`）保持原样不变。

#### 1) 免鉴权只读查询接口（已标注 `[AllowAnonymous]`，无需传 JWT / `X-User-Id`）
适合业务系统在收到流程回调后直接回查审签明细、流程进度、流程图及实例变量：
- `GET /api/processes/{businessId}/audit-history`
- `GET /api/processes/{businessId}/progress`
- `GET /api/processes/{businessId}/status`
- `GET /api/processes`
- `GET /api/processes/{businessId}/flow-render`
- `GET /api/processes/{businessId}/operations`
- `GET /api/flowable/bpmn/{processDefinitionKey}/nodes`、`.../startability`、`GET /api/flowable/bpmn/deployments/status`
- `GET /api/flowable/workbench/definitions`、`.../artifact`、`.../readiness`、`GET /api/flowable/workbench/instances/{processInstanceId}/variables`
- `POST /api/test/workbench-callback`、`POST /api/callback/flowable`、`GET /health/live`、`GET /health/ready`

> 如前端页面仍携带 `Authorization: Bearer <jwt>` 调用上述接口，身份解析依然生效，不受影响。

#### 2) 需身份认证接口（发起 / 办理 / 转派 / 撤回 / 查待办 / 部署 / 运维管理）
必须在以下两种方式中任选其一携带身份（推荐业务系统带真实操作人身份）：

| 方式 | 请求头要求 | 适用场景 |
|---|---|---|
| **Keycloak Bearer Token** | `Authorization: Bearer <jwt>` | 前端工作台 / 门户用户态直调 |
| **内网请求头直通**（`Jwt:AllowHeaderIdentity=true`） | `X-User-Id: <工号>`<br>`X-User-Name: <URL编码姓名>`（可选） | 业务后端服务间调用 / 无登录联调 |

**关键行为说明**：
- 当启用 `Jwt:AllowDelegatedOperator=true` 时：
  - `POST /api/processes/start` 若未传 `requestId` 会自动生成；未传 `userName` 且 Token 中无姓名 claim 时回退为工号。
  - `POST /api/tasks/complete`、`POST /api/tasks/reassign` 可通过请求体 `employeeId` / `operatorId` 指定实际办理人。
- **审签历史 `operatorName` 解析规则**：
  - 写入时仅当「实际操作人工号 `operatorId` == 当前请求认证用户 `_currentUser.UserId`」才固化当前 JWT/`X-User-Name` 姓名（防止张冠李戴）；
  - 查询时 `WorkflowDisplayNames` 会根据 DM8 历史发起表/已办操作表投影补全已知工号姓名；若某工号从未用自己身份发起或办理过流程，则 `operatorName` 为 `null`。

---

## 二、流程生命周期接口（`ProcessController`）

### 2.1 启动流程 `POST /api/processes/start`

- **请求体（`StartProcessRequest`）**：

| 字段 | 类型 | 必填 | 说明 |
|---|---|---|---|
| `businessType` | `string` | 是 | 业务类型或流程定义 Key |
| `businessId` | `string` | 是 | 业务单据唯一标识 |
| `businessTitle` | `string?` | 否 | 业务单据标题（待办列表展示） |
| `userName` | `string?` | 否 | 发起人姓名（最长达 128 字符，留空从身份声明读取） |
| `requestId` | `string?` | 按配置 | 幂等请求标识；网络重试必须复用同一值，驳回或终止后发起新轮次必须更换 |
| `nodeAssignments` | `object` | 否 | 预置各节点候选/默认处理人：`{ "<nodeId>": { "candidates": [], "defaultUsers": [], "description": "" } }` |
| `businessVariables` | `object` | 否 | 初始流程变量（如分支判断变量），不可覆盖系统保留变量 |
| `callback` | `object?` | 否 | 流程级回调配置：`{ "url": "https://...", "timeoutSeconds": 30, "retryCount": 3, "headers": {} }` |

- **响应（`ApiResult<StartProcessResponse>`）**：
  - `data` 字段：`processInstanceId`、`businessId`、`firstTaskId`、`firstNodeSemantic`、`firstPageCode`。

### 2.2 终止（收回）流程 `POST /api/processes/terminate`

- **请求体（`TerminateProcessRequest`）**：

| 字段 | 类型 | 必填 | 说明 |
|---|---|---|---|
| `businessId` | `string` | 是 | 业务 ID |
| `processInstanceId` | `string?` | 建议传 | 指定目标实例，防止历史旧轮次列表误终止最新一轮（不一致返回 `PROCESS_INSTANCE_CHANGED`） |
| `reason` | `string` | 是 | 终止/收回原因 |

- **响应**：`ApiResult`（`success: true`, `message: "流程已终止"`）。

---

## 三、任务待办与办理接口（`TaskController`）

### 3.1 查询待办列表 `GET /api/tasks/pending`

- **Query 参数（`GetPendingTasksRequest`）**：
  - `employeeId`（可选，默认当前认证用户）
  - `taskId`（可选，精确查单条待办）
  - `businessId`（可选，按业务 ID 过滤）
  - `businessType`（可选数组，支持重复传参 `businessType=a&businessType=b` 做 OR 过滤）
  - `pageIndex`（默认 `1`）、`pageSize`（默认 `20`，上限 `100`）

- **响应 `data`（`PendingTaskPageResult`）**：
  - `total`、`totalIsExact`（有 `businessType` 过滤时采用有界扫描，可能为 `false`）、`hasMore`、`pageIndex`、`pageSize`
  - `items[]`（`PendingTaskDto`）：
    - 任务标识：`taskId`、`taskName`、`taskDefinitionKey`、`nodeSemantic`、`processInstanceId`、`processDefinitionKey`、`processDefinitionVersion`
    - 业务上下文：`businessId`、`businessType`、`businessTitle`、`businessDisplayName`、`createdBy`、`createdByName`、`processCreatedTime`、`processStatus`、`nodeDescription`、`actionDescription`
    - 办理人信息：`assignee`、`assigneeName`、`owner`、`ownerName`、`dueDate`、`isOverdue`、`createTime`、`priority`
    - 页面渲染：`pageCode`（原始配置）、`pageUrl`（当 `pageCode` 为 `http/https` 地址时，后端自动附加 `businessId`、`taskId`、`businessType`、`nodeId` 等参数，供 iframe 直接打开；否则为 `null`）
    - 操作权限：`canReject`、`rejectOptions`（`[{ rejectCode, label }]`，新版 `rejectCode` 即目标节点 ID）、`canReassign`、`restrictToRecommended`、`assignmentCandidates`

### 3.2 完成（通过 / 驳回）任务 `POST /api/tasks/complete`

- **请求体（`CompleteTaskRequest`）**：

| 字段 | 类型 | 必填 | 说明 |
|---|---|---|---|
| `businessId` | `string` | 是 | 业务 ID |
| `taskId` | `string?` | 并行必传 | 从 `PendingTaskDto.taskId` 获取 |
| `employeeId` | `string?` | 否 | 办理人工号（省略则取当前登录人） |
| `action` | `int` | 是 | `1` = 同意通过；`2` = 驳回退回 |
| `comment` | `string?` | 否 | 审批意见 |
| `nextAssignees` | `object` | 条件必填 | `action=1` 时为下一步需要人工选人的节点指定人员：`{ "<nextNodeId>": ["EMP_002"] }` |
| `businessVariables` | `object` | 否 | 注入引擎的业务变量（如分支条件 `{ "ac": false }`） |
| `rejectCode` | `string?` | `action=2` 必填 | 必须匹配当前任务 `rejectOptions[].rejectCode` |
| `rejectReason` | `string?` | `action=2` 必填 | 驳回原因 |

- **响应（`ApiResult<CompleteTaskResponse>`）**：`data: { "success": true, "message": "审批通过" }`。

### 3.3 转派任务 `POST /api/tasks/reassign`

- **请求体（`ReassignTaskRequest`）**：

| 字段 | 类型 | 必填 | 说明 |
|---|---|---|---|
| `businessId` | `string` | 是 | 业务 ID |
| `processInstanceId` | `string?` | 否 | 实例 ID |
| `taskId` | `string` | 是 | 待办任务 ID |
| `newAssignees` | `string[]` | 是 | 新办理人工号列表 |
| `reason` | `string?` | 否 | 转派原因（写入审计记录） |
| `operatorId` | `string?` | 否 | 操作人工号（默认取当前登录人） |

---

## 四、流程查询与全量审签历史（`ProcessQueryController` / `ProcessFlowRenderController` / `ProcessOperationsController`）

### 4.1 分页查询流程列表 `GET /api/processes`
- **Query 参数（`ProcessListRequest`）**：`businessId`、`businessType`、`status`、`createdBy`、`createdTimeFrom`、`createdTimeTo`、`pageIndex`、`pageSize`、`useCursor`、`cursor`。
- **响应 `data`（`ProcessListResult`）**：`items[]`（含 `approvalRound`、`processDefinitionVersion`、`createdByName` 等）、`total`、`pageIndex`、`pageSize`、`hasMore`、`nextCursor`。

### 4.2 查询单条流程状态 `GET /api/processes/{businessId}/status`
- 轻量轮询接口，返回 `ProcessListItemDto`（仅基本信息与最新状态 `running`/`completed`/`terminated` 等）。

### 4.3 查询全量审签历史 `GET /api/processes/{businessId}/audit-history?processInstanceId={optional}`
- **行为保证**：
  - 返回按 `operatedAt` **从早到晚升序排列的全量操作流水**（不是按节点去重的结果）；
  - 包含**通过（`approve`）、驳回（`reject`）、转派（`reassign`）**全部历史操作；
  - 同一节点被驳回重走会保留多条记录，且每次重走拥有新的唯一 `taskId`；转派与该任务后续办理共用同一 `taskId`；
  - 多人会签/或签仅记录实际点击提交的人。
- **单条元素字段（`AuditRecordDto`）**：

| 字段 | 类型 | 说明 |
|---|---|---|
| `nodeName` | `string?` | 节点名称 |
| `taskId` | `string` | Flowable 任务 ID |
| `taskDefinitionKey` | `string` | BPMN 节点 ID |
| `nodeSemantic` | `string` | 节点语义（通常与节点 ID 一致） |
| `pageCode` | `string?` | 操作发生时固化的业务页面编码/URL 快照 |
| `action` | `string` | `approve` / `reject` / `reassign` |
| `operatorId` | `string` | 操作人工号 |
| `operatorName` | `string?` | 操作人姓名（见 1.2 节解析规则） |
| `comment` | `string?` | 审批意见 / 转派说明 |
| `rejectReason` | `string?` | 驳回原因（非驳回为 `null`；**对接驳回必须读此字段，勿只读 `comment`**） |
| `rejectCode` | `string?` | 驳回目标 code（非驳回为 `null`） |
| `rejectTargetNodeKey` | `string?` | 驳回退回的目标节点 ID（非驳回为 `null`） |
| `operatedAt` | `string` | 操作时间（UTC ISO-8601） |
| `slotSelections` | `array` | 为下一节点选人快照：`[{ slotKey, label, users, userNames }]` |
| `hasOutOfRecommendedRange` | `bool?` | 是否超出推荐人员范围 |
| `recommendedUsersSnapshot` | `object` | 推荐人快照 `{ nodeId: string[] }` |
| `recommendedUserNames` | `object` | 推荐人姓名映射 |
| `restrictToRecommendedSnapshot` | `object` | 是否限选推荐人快照 `{ nodeId: bool }` |

- **真实返回示例（包含发起通过 → 转派 → 驳回 → 重提 → 最终通过）**：
```json
{
  "success": true,
  "data": [
    {
      "nodeName": "发起申请",
      "taskId": "7041bc8d-e944-11f1-a33f-0242c0a81003",
      "taskDefinitionKey": "Task_1",
      "nodeSemantic": "Task_1",
      "pageCode": null,
      "action": "approve",
      "operatorId": "196045",
      "operatorName": "子强 付",
      "comment": "同意",
      "rejectReason": null,
      "rejectCode": null,
      "rejectTargetNodeKey": null,
      "operatedAt": "2026-11-26T02:53:04.144Z",
      "slotSelections": [
        {
          "slotKey": "Activity_163xykp",
          "label": "支工会主席审批",
          "users": ["196045"],
          "userNames": { "196045": "张倩" }
        }
      ],
      "hasOutOfRecommendedRange": null,
      "recommendedUsersSnapshot": {},
      "recommendedUserNames": {},
      "restrictToRecommendedSnapshot": {}
    },
    {
      "nodeName": "支工会主席审批",
      "taskId": "801a6f49-e944-11f1-a33f-0242c0a81003",
      "taskDefinitionKey": "Activity_163xykp",
      "nodeSemantic": "Activity_163xykp",
      "pageCode": null,
      "action": "reassign",
      "operatorId": "196045",
      "operatorName": "子强 付",
      "comment": "xx（转派给 296106）",
      "rejectReason": null,
      "rejectCode": null,
      "rejectTargetNodeKey": null,
      "operatedAt": "2026-11-26T02:53:21.8262338Z",
      "slotSelections": [],
      "hasOutOfRecommendedRange": null,
      "recommendedUsersSnapshot": {},
      "recommendedUserNames": {},
      "restrictToRecommendedSnapshot": {}
    },
    {
      "nodeName": "支工会主席审批",
      "taskId": "801a6f49-e944-11f1-a33f-0242c0a81003",
      "taskDefinitionKey": "Activity_163xykp",
      "nodeSemantic": "Activity_163xykp",
      "pageCode": null,
      "action": "reject",
      "operatorId": "296106",
      "operatorName": null,
      "comment": "xx",
      "rejectReason": "x",
      "rejectCode": "Task_1",
      "rejectTargetNodeKey": "Task_1",
      "operatedAt": "2026-11-26T02:53:36.224Z",
      "slotSelections": [],
      "hasOutOfRecommendedRange": null,
      "recommendedUsersSnapshot": {},
      "recommendedUserNames": {},
      "restrictToRecommendedSnapshot": {}
    }
  ],
  "message": null
}
```

### 4.4 查询完整流程进度 `GET /api/processes/{businessId}/progress?processInstanceId={optional}`
- **响应 `data`（`ProcessProgressDto`）**：`businessId`、`processInstanceId`、`processDefinitionKey`、`businessType`、`status`、`createdBy`、`createdByName`、`createdTime`、`completedTime`、`currentNodes[]`（实时待办节点列表）、`auditHistory[]`（同 `AuditRecordDto[]`）。

### 4.5 流程图渲染数据 `GET /api/processes/{businessId}/flow-render?processInstanceId={optional}`
- **响应 `data`（`ProcessFlowRenderDto`）**：`walkedNodeIds`、`nodes[]`、`edges[]`、`activeTasks[]`、`completedRecords[]`、`hasRejectHistory`、`rejectHistory[]`（含 `rejectId`、`rejectBy`、`rejectNodeId`、`rejectNodeName`、`targetNodeId`、`targetNodeName`、`rejectReason`、`rejectTime`）。

### 4.6 运行态可操作项 `GET /api/processes/{businessId}/operations?processInstanceId={required}`
- **响应 `data`（`ProcessOperationsDto`）**：`flowState`、`isLatestRound`、`isActive`、`availableActions`（如 `["terminate"]`）、`tasks[]`（含当前活动任务的 `assignee`/`candidateUsers`/`canReassign`/`restrictToRecommended`/`assignmentCandidates`）。

---

## 五、流程定义与工作台接口（`BpmnController` / `WorkflowWorkbenchController`）

### 5.1 极简 `nodeConfigJson` 规范
仅存放 BPMN 之外的补充策略（数组；无附加配置时传 `[]`）：
```json
[
  {
    "taskDefinitionKey": "Activity_Dept",
    "pageCode": "http://192.168.124.5:1660/preview/clue-disposal",
    "canReassign": true,
    "restrictToRecommended": false,
    "rejectTo": ["Task_1"],
    "callbackUrl": "http://192.168.124.5:1660/api/wf/node-callback",
    "inputHints": [{ "name": "ac", "stage": "complete", "description": "是否同意" }]
  }
]
```
> - 禁止填入 `nodeSemantic`、`isStarterNode`、`roleKey` 等废弃字段；
> - `callbackUrl` 支持三态：有效 URL string（走节点级地址）、`null`（显式禁用该节点回调，不继承流程默认地址）、省略 `callbackUrl` 键（继承流程发起时的 `callback.url`）。

### 5.2 BPMN 部署与校验接口
- **校验编译 `POST /api/flowable/workbench/compile`**
  - 请求 `{ "bpmnXml": "...", "nodeConfigJson": "..." }`；返回 `ApiResult<WorkflowArtifactResult>`（`valid`、`processDefinitionKey`、`bpmnXml`（已补齐变量绑定并嵌入 `pc:nodeConfigurations`）、`nodeConfigJson`、`issues[]`）。
  - 含排他网关重复条件检测（错误码 `DUPLICATE_BRANCH_CONDITION`，防止同一网关两条出口出现完全相同条件）。
- **部署激活 `POST /api/flowable/bpmn/deploy`**（`multipart/form-data`，返回**原始 `BpmnDeploymentResponse`**，不包 `ApiResult`）：
  - Form 字段：`file`（`.bpmn`）、`nodeConfigJson`（可选）、`deploymentRequestId`（可选）、`businessVersion`（可选）。
- **定义节点查询 `GET /api/flowable/bpmn/{processDefinitionKey}/nodes`**（返回原始 `ProcessDefinitionNodeDto[]`）
- **可发起状态门禁 `GET /api/flowable/bpmn/{processDefinitionKey}/startability`**（返回原始 `ProcessDefinitionStartabilityDto`）
- **异步部署状态 `GET /api/flowable/bpmn/deployments/status?processDefinitionKey=...&businessVersion=...`**
- **删除部署 `DELETE /api/flowable/bpmn/deployments/{deploymentId}?cascade=true`**

### 5.3 工作台辅助接口（`api/flowable/workbench`）
- `GET /api/flowable/workbench/definitions?keyword=&pageIndex=1&pageSize=20`：分页查询已发布流程定义。
- `GET /api/flowable/workbench/definitions/{key}/artifact?version=`：读取指定版本 BPMN XML、规范化 `nodeConfigJson` 与自动提取的 `assignmentNodes`。
- `GET /api/flowable/workbench/definitions/{key}/readiness`：发起前门禁检查（流程是否存在、激活、DM8 定义配置版本同步）。
- `POST /api/flowable/workbench/instances/{processInstanceId}/next-step`：按当前实例实时计算下一步路径与所需选人，请求体 `WorkflowNextStepRequest`（`businessId`、`taskId`、`employeeId?`、`businessVariables`）。
- `GET /api/flowable/workbench/instances/{processInstanceId}/variables?businessId=...`：读取运行中实例的流程变量。

---

## 六、业务回调推送规范与投递管理

### 6.1 回调触发与地址优先级
1. **节点完成 / 驳回回调**：每次调用 `/api/tasks/complete`（通过、驳回）或多实例/并行汇聚完成时：
   - 先看节点 `nodeConfigJson.callbackUrl`：有 URL 则投递该地址；显式为 `null` 则跳过；未声明该键则降级使用 `StartProcessRequest.callback.url`。
2. **流程结束回调**：Flowable 走到 `endEvent` 前的框架回调节点触发，**仅使用发起时的 `StartProcessRequest.callback.url`**。
3. **自动附带幂等请求头**：`CallbackInboxWorker` 投递时会附带：
   - `X-Callback-Event-Id`: 回调事件唯一 ID
   - `Idempotency-Key`: 回调幂等键

### 6.2 业务系统接收的 JSON 格式（全部 `camelCase` 小驼峰）

- **1. 节点完成 / 驳回回调（`NodeCompletedCallbackPayload`）**：
```json
{
  "businessId": "BIZ_20261125_001",
  "processInstanceId": "proc-inst-uuid",
  "processDefinitionKey": "caseflow_clue_disposal",
  "businessType": "caseflow_clue_disposal",
  "callbackType": "NODE_COMPLETED",
  "taskDefinitionKey": "ut_department",
  "nodeSemantic": "ut_department",
  "rejectTargetNodeKey": "",
  "lastAuditRecord": {
    "nodeName": "科室意见",
    "action": "approve",
    "operatorId": "196045",
    "operatorName": "子强 付",
    "comment": "同意",
    "rejectReason": "",
    "rejectCode": "",
    "rejectTargetNodeKey": "",
    "operatedAt": "2026-11-27T01:00:00Z",
    "slotSelections": [
      { "slotKey": "ut_discipline_head", "label": "纪检部门负责人批示", "users": ["296106"] }
    ]
  },
  "triggeredAt": "2026-11-27T01:00:00Z",
  "multiInstance": {
    "enabled": false,
    "nrOfInstances": 0,
    "nrOfCompletedInstances": 0,
    "nrOfActiveInstances": 0
  }
}
```
> `callbackType` 枚举：`"NODE_COMPLETED"`、`"REJECT_OCCURRED"`、`"MULTI_INSTANCE_COMPLETED"`、`"PARALLEL_JOIN_COMPLETED"`；驳回时 `rejectTargetNodeKey` 为目标节点 ID，`lastAuditRecord.action` 为 `"reject"`。

- **2. 流程结束回调（`BusinessCallbackPayload`）**：
```json
{
  "businessId": "BIZ_20261125_001",
  "processInstanceId": "proc-inst-uuid",
  "processDefinitionKey": "caseflow_clue_disposal",
  "businessType": "caseflow_clue_disposal",
  "status": "completed",
  "completedTime": "2026-11-27T01:05:00Z"
}
```

### 6.3 回调投递查询与死信重试（`FailedDeliveryAdminController`）
- `GET /api/admin/failed-deliveries?businessId=&processInstanceId=&status=&deliveryType=&pageIndex=1&pageSize=20`
  - 返回 `FailedDeliveryDto` 分页列表，包含 `deliveryId`、`deliveryType`、`target`、`targetSystem`、`payloadJson`（实际发往业务系统的 JSON 请求体原文）、`requestHeaders`（自定义请求头）、`status`（`pending`/`processing`/`retry_waiting`/`succeeded`/`dead_letter`/`cancelled`）、`attemptCount`、`lastHttpStatus`、`lastError`、`availableActions`。
- `GET /api/admin/failed-deliveries/{deliveryId}`：查单条完整详情（含完整 `lastError` 堆栈与 `payloadJson`）。
- `GET /api/admin/failed-deliveries/metrics`：Outbox 队列积压与 Worker 投递统计。
- `POST /api/admin/failed-deliveries/{deliveryId}/retry`（Body `{ "reason": "..." }`）：人工重放死信回调。
- `POST /api/admin/failed-deliveries/{deliveryId}/cancel`（Body `{ "reason": "..." }`）：永久取消死信回调。

### 6.4 联调测试内置端点（`TestController`）
- `POST /api/test/workbench-callback`（`[AllowAnonymous]`）：工作台默认内置模拟接收地址 `http://127.0.0.1:5012/api/test/workbench-callback`，可接收任意节点/结束 JSON 回调并返回 HTTP 200 `{ "ok": true, "receivedAt": "...", "eventId": "...", "idempotencyKey": "...", "received": { ... } }`。
- 另有压测端点：`POST /api/test/node-callback`、`POST /api/test/process-callback/{group?}`、`GET /api/test/callbacks`、`GET /api/test/callback-metrics`、`DELETE /api/test/callbacks`。

---

## 七、内网业务表单 iframe 通信协议

流程中心前端在「我的待办」「我的申请」及外链容器嵌入第三方业务表单时，通过 `window.postMessage` 提供两种无侵入协作能力：

1. **表单状态通知（Child → Parent）**：
   - `{ type: 'WF_EVENT', event: 'formLoading' }`（锁定父抽屉同意按钮）
   - `{ type: 'WF_EVENT', event: 'formReady', payload: { variables?: Record<string, any> } }`（解锁并回传需参与分支判断的变量）
   - `{ type: 'WF_EVENT', event: 'formError', payload: { reason?: string } }`（拦截提并展示错误原因）
2. **身份 Token 全放开透传（Child ⇄ Parent，不限域名与路径）**：
   - 加载完成主动推送（Parent → Child）：`{ type: 'WF_TOKEN_PUSH', accessToken, token, userId, userName }`
   - 按需拉取/401 强制刷新（Child → Parent → Child）：
     - 请求：`{ type: 'WF_TOKEN_REQUEST', requestId: '...', forceRefresh?: boolean }`
     - 响应：`{ type: 'WF_TOKEN_RESPONSE', requestId: '...', accessToken, token, userId, userName }`
   - 向下兼容旧协议：`POLICY_EMBED_TOKEN_REQUEST` ↔ `POLICY_EMBED_TOKEN_RESPONSE`。

详细业务子页面接入代码示例见前端仓库 `docs/iframe-integration.md`。

---

## 八、运维健康与迁移接口

- `GET /health/live`（`AllowAnonymous`）：进程存活检查。
- `GET /health/ready`（`AllowAnonymous`）：返回 `{ "status": "ready", "readySince": "...", "dependencies": { "redis", "dm8", "flowable", "elasticsearch", "callbackWorker" } }`，未就绪返回 HTTP 503。
- `GET /api/admin/workflow-migrations/bindings/{businessId}`、`POST /api/admin/workflow-migrations/es-bindings?pageIndex=1&pageSize=100&dryRun=true`：ES 到 DM8 存量绑定迁移。
