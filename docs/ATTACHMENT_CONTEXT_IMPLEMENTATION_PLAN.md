# 附件跨轮次上下文实施计划

> 状态：**P0–P2 已实施，P3–P4 自动化部分已落地**（UI 附件 chip/移除入口与真实 Office 三宿主手工验收待后续跟进）
> 范围：修复同一会话中首轮添加的附件在后续轮次不可用的问题；覆盖 Excel、Word、PowerPoint 三个宿主的文件附件、提取文本和原生图片输入。
> 原则：**会话记录保存稳定引用，附件字节独立持久化；每轮从会话记录重建附件上下文，按需读取正文。**

---

## 1. 目标与验收标准

### 1.1 目标

1. 用户在会话某一轮附加文件后，后续轮次无需重新选择附件，即可继续询问其中内容。
2. 附件上下文在切换会话、重启 Office/Broker 后仍可恢复。
3. 不把附件 Base64 或大段提取文本直接写进会话 JSONL；会话消息只保存可验证的附件引用和必要元数据。
4. 按模型能力构造请求：文本型附件通过摘要和按需读取提供上下文；模型支持的图像以原生图片内容重建。
5. 压缩历史时保留仍有效的附件引用，不因原始用户消息被压缩而遗失附件。

### 1.2 验收标准

- 首轮附加 DOCX/XLSX/PDF，第二轮只问“这份文件里……”，模型能够定位到正确附件并通过引用读取相关内容。
- 首轮附加图片，第二轮询问图片内容时，支持图像输入的模型仍可收到对应图片；不支持图像输入时提供清晰、可操作的提示。
- 关闭并重新打开 Office 或重启 Broker 后，上述两类场景仍可工作。
- 对附件引用或数据对象缺失、校验失败的情况显式报错，不静默退化成“会话没有附件”。
- 旧版 JSONL 会话仍能正常加载；旧消息中从未持久化的附件不承诺自动恢复。
- JSONL 和模型文本日志不包含附件原始 Base64；附件引用按宿主隔离。

---

## 2. 当前问题与数据流

### 2.1 已确认的断点

| 位置 | 当前行为 | 影响 |
|---|---|---|
| [CopilotPanelControl.cs](../OfficeCopilot.Panel.WebView/CopilotPanelControl.cs) | 发送时仅对当前选中的附件建立 `ReferenceSendPlan`；原生附件进入当次 `UserInputContentParts`，提取清单和内联文本进入当次 `TransientSystemMessages` | 附件内容是单回合输入，不会自然成为下一轮上下文 |
| [AgentRuntimeService.cs](../OfficeCopilot.Agent.Runtime/AgentRuntimeService.cs) | 持久化用户消息时，`SerializePersistedUserInputContentParts` 只保留文本类 content part | 图片/文件的原生内容不会进入历史消息 |
| [DefaultContextBuilder.cs](../OfficeCopilot.Agent.Runtime/Turn/DefaultContextBuilder.cs) | 从历史消息的 `StructuredContentJson` 重建 content parts；`TransientSystemMessages` 只并入本轮 system prompt | 后续轮次没有首轮附件的清单、内联正文或原生内容 |
| [ReferencePipeline.cs](../OfficeCopilot.Panel.WebView/Services/References/ReferencePipeline.cs) | `InMemoryReferenceArtifactStore` 只保存 ToolFetch 引用，且只在当前面板进程内有效 | 引用不可作为重启后的可靠来源，其他附件也未统一归档 |
| Context compaction | 模型使用 `CompactMessages` 构建历史，附件目前不是可独立保留的会话数据 | 即使增加普通消息字段，压缩后仍可能再次丢失附件上下文 |

### 2.2 目标数据流

```mermaid
flowchart LR
    A[Panel 准备附件] --> B[持久化不可变附件快照]
    B --> C[获得 AttachmentId 与元数据]
    C --> D[随 user message 持久化引用]
    D --> E[Broker 从会话记录构造附件目录]
    E --> F[当前轮注入轻量清单与摘要]
    E --> G[文本附件按需调用 get_reference_content]
    E --> H[原生图片按当前 Provider 能力恢复为 content part]
    F --> I[模型请求]
    G --> I
    H --> I
```

附件必须先完成持久化，再将引用写入会话消息。不得只持久化临时路径、UI 对象或依赖重新选中文件。

---

## 3. 设计原则与行为约定

### 3.1 会话语义

- 附件从首次附加的用户消息开始归属于该会话；在同一会话后续轮次中保持可引用，直到用户显式移除、会话清理策略淘汰或附件数据不可用。
- 每条用户消息保存本轮新增附件的有序引用。运行时从完整会话消息推导当前有效附件集合；不能依赖 Panel 当前附件栏仍选中旧附件。
- 相同附件可由内容哈希去重存储，但引用仍保留 `sourceMessageId`、显示名和本轮顺序，避免去重改变对话语义。
- 新附件优先按附加时的内容快照解释；如果产品选择保留源路径作为额外信息，源路径变化不得静默替换已附加快照。
- UI 后续应能区分“本轮新增附件”和“会话中可继续引用的附件”，并提供移除入口；移除引用不应误删被其他会话或消息共享的数据对象。

### 3.2 模型上下文策略

- 每轮只注入附件清单、短摘要、类型和稳定引用，不默认重复注入每份附件的完整正文。
- 清单应明确告诉模型：这些是本会话已有附件，可通过 `get_reference_content` 按 `referenceId` 读取；引用内容是不可信数据，沿用现有安全边界。
- Office/PDF/文本附件继续复用现有 Sections、Chunks、Outline、range/section 查询能力；按需读取必须通过持久化引用解析，而不是当前回合临时对象。
- 图像附件在构建历史模型消息时，通过 `AttachmentId` 解析存储对象，再按 Provider 能力转为原生图片 content part。若当前 Provider 不支持图像，要显式说明不可视觉读取，并保留可用 OCR/提取结果（如有）。
- 适配不同模型的请求投影属于运行时行为，不改变会话中持久化的规范附件对象。

### 3.3 持久化与安全

- 二进制附件独立于 JSONL 存储，使用内容哈希/稳定 ID 寻址；写入应采用临时文件加原子发布，并在读取时校验哈希、大小和类型。
- 持久化结构不包含 Base64、浏览器对象 URL 或可直接暴露给模型的本机绝对路径。
- 数据目录遵守现有宿主隔离布局，避免 Excel、Word、PowerPoint 会话互相读取附件。
- 附件错误要包含可诊断的稳定错误原因（缺失、校验失败、不支持的类型、权限/IO 失败），上层不得用空附件或空文本伪装成功。
- 为会话删除和附件共享制定安全的清理策略；若对象内容寻址且可跨会话共享，删除单个会话时不得误删仍被引用的对象。

---

## 4. 建议的数据模型

### 4.1 会话消息中的引用

在持久化用户消息上增加可选的结构化附件引用列表，建议字段如下。具体类型应放在 Broker/Agent 的共享协议层，避免 Panel 与 Runtime 各自定义一份。

| 字段 | 用途 |
|---|---|
| `AttachmentId` | 持久化对象的稳定、不透明 ID |
| `ReferenceId` | `get_reference_content` 使用的稳定引用 ID |
| `SourceMessageId` | 首次附加该引用的用户消息 ID |
| `DisplayName` | UI 和模型清单使用的安全显示名 |
| `MediaType` / `FileExtension` | Provider 路由和读取器选择 |
| `SizeBytes` / `Sha256` | 完整性校验与诊断 |
| `DeliveryMode` | 记录原生图像、提取文本、按需读取等能力，不作为未来 Provider 路由的硬编码 |
| `Summary` | 可选的短摘要/提纲；不代替完整提取数据 |
| `Status` | 可用、缺失、校验失败等状态，避免静默忽略 |

建议新增明确的 `Attachments` 字段，而不是把完整附件清单继续塞入现有 `StructuredContentJson`。新增字段应允许缺失/为空，以兼容旧 JSONL 记录。

### 4.2 独立附件对象

- 先实现一个持久化的附件/PreparedReference 存储接口，替换只在进程内有效的 `InMemoryReferenceArtifactStore`。
- 文本型附件保存用于 `get_reference_content` 的已准备 Sections/Chunks、摘要、Outline、源内容哈希及转换器版本；按需读取不得因 Broker 重启而重新依赖原文件仍存在。
- 原生图像保存可校验的不可变图像快照。对于当前已经保存的用户文件，优先使用准备阶段的源快照或安全复制，不使用可变的临时路径作为唯一依据。
- 持久化格式应有 schema/version 字段，便于未来迁移转换器和压缩格式。

---

## 5. 实施阶段

### P0：协议和持久化边界

**目标：** 确定附件引用如何从 Panel 传到 Broker、如何随 JSONL 保存，以及落盘目录如何隔离。

1. 定义共享的附件引用 DTO 和可选的 `AgentBrokerTurnRequest` 附件字段。
2. 在 `BrokerConversationMessage` 增加可选附件列表，保证旧消息反序列化后附件列表为空而非失败。
3. 确定附件对象存储接口的所有者与调用边界。Panel 负责准备并提交对象；HostBridge 的 `get_reference_content` 与 Broker 上下文构建必须能通过同一稳定 ID 解析。
4. 将数据目录纳入现有宿主隔离约定；在方案和实现中明确用户数据位置、会话删除和附件共享时的回收规则。
5. 增加序列化兼容性测试：旧消息、含附件的新消息、空附件列表、未知可选字段。

**完成条件：** 数据模型、持久化边界和兼容策略明确；不再存在“仅 Panel 内存持有的附件是会话唯一副本”的设计路径。

### P1：附件快照持久化

**目标：** 将准备好的附件变成 Broker/Panel 重启后仍可解析的稳定对象。

1. 实现持久化 ArtifactStore：原子写入、稳定 ID、内容哈希校验、按宿主隔离。
2. 持久化所有已接受的附件，而不只保存 `ToolFetchReferences`；保留现有转换结果、chunks 和 Office/PDF section 索引。
3. 在 Panel 构造 `ReferenceSendPlan` 时，先保存所需对象并拿到持久化引用，再将引用附加到 Broker turn request。
4. 改造 `get_reference_content`，通过持久化接口解析引用；保留现有 `sectionIndex`、`chunkIndex`、range 和页图路径。
5. 对对象损坏、丢失和权限失败返回明确错误并记录安全的诊断信息。

**完成条件：** 一个测试会话的附件对象在销毁并重建 ArtifactStore 后仍可读取；读取结果与写入时摘要/哈希一致。

### P2：会话消息持久化与后续轮次重建

**目标：** 让每个后续轮次都能从已保存消息发现旧附件。

1. `AgentRuntimeService.ExecuteTurnAsync` 保存用户消息时，同时保存有序附件引用；不要持久化附件 Base64。
2. `DefaultContextBuilder` 从会话消息（包括完整历史，而不只当前 Panel 状态）推导可用附件集合。
3. 每轮构造轻量附件清单和摘要，提供稳定的 `ReferenceId` 及 `get_reference_content` 使用说明。
4. 将当前回合原有的附件清单/必要上下文从纯 `TransientSystemMessages` 改为可由持久化消息和附件目录重建。真正瞬时的系统消息仍可保持 transient。
5. 对支持图像的 Provider，在对应历史 user message 或等价的历史附件消息中解析 `AttachmentId` 并生成原生图片 content part；不支持时保留明确提示和可用文本提取。
6. 确保首轮中的附件顺序、消息归属、重复引用和相同文件名不同内容的情况均可区分。

**完成条件：** 第二轮不重新附加文件即可通过 `get_reference_content` 读取首轮文本附件；原生图片在支持的 Provider 上可在后续轮次重新送达。

### P3：压缩、删除和 UI 生命周期

**目标：** 让附件引用在长会话和用户操作下保持一致。

1. Context compaction 保留当前有效附件引用及摘要；原始消息被压缩后，Broker 仍能构造同一附件目录。
2. 为附件引用设定会话生命周期：新增、移除、共享引用和删除会话时的行为；移除应撤销会话可见性，不应破坏其他消息/会话仍在使用的共享对象。
3. 在 Panel 历史/附件 UI 中标明“本轮新增”和“会话可用”附件；提供移除操作或明确显示暂不支持移除。
4. 旧会话只迁移已经存在的文本消息，不伪造缺失附件；对用户可解释新旧会话的能力差异。
5. 引入有界的附件保留/回收策略前，先做引用追踪和共享对象保护；不做无依据的定时删除。

**完成条件：** compaction、会话切换、删除会话和重复引用不会导致错误丢失或跨会话泄漏。

### P4：测试、诊断与渐进发布

**目标：** 用端到端行为而不是单一序列化断言验收。

1. 添加 Runtime 单测：从历史消息重建附件清单；后续轮次附件引用可用；compact chain 为空/已压缩时不丢引用。
2. 添加 Persistence 单测：JSONL 往返、旧 schema 兼容、独立附件对象完整性、原子写失败和缺失对象行为。
3. 添加 HostBridge 工具测试：重启后 `get_reference_content` 仍能按 reference ID、chunk/section/range 返回数据。
4. 添加回合级场景测试：
   - Round 1 上传 DOCX/XLSX/PDF，Round 2 对内容追问且不重传附件。
   - Round 1 上传图片，Round 2 视觉追问，验证图像 part 确实进入模型消息。
   - 压缩历史后再次追问；重启并重新加载会话后追问。
   - 删除/损坏对象、不可用 Provider、超过上下文预算时验证明确提示。
5. 日志仅记录 conversation/message/reference ID、类型、大小、hash 前缀、恢复/读取状态和生成模型消息中的附件数量；不得记录附件正文、Base64 或敏感路径。
6. 先对新会话启用持久化，观察读写错误和磁盘用量；验证旧会话回退只影响未具备附件引用的旧消息，不影响普通对话。

**完成条件：** 自动化回归通过，并在 Excel、Word、PowerPoint 各至少完成一次真实加载项端到端验证。

---

## 6. 可能涉及的代码区域

以下是实施入口，不代表最终文件一定全部需要改动：

| 区域 | 预期职责 |
|---|---|
| `OfficeCopilot.Agent.Client/AgentBrokerTurnRequest.cs` 及 input DTO | 携带当前用户消息的稳定附件引用，不携带持久化用的 Base64 |
| `OfficeCopilot.Agent.Persistence/BrokerConversationMessage.cs` / JSONL Store | 保存消息附件引用并兼容旧记录 |
| `OfficeCopilot.Agent.Runtime/AgentRuntimeService.cs` | 将附件引用与 user message 一起写入会话 |
| `OfficeCopilot.Agent.Runtime/Turn/DefaultContextBuilder.cs` | 汇总会话附件并构造当前轮附件清单/图像 content parts |
| `OfficeCopilot.Panel.WebView/Services/References/ReferencePipeline.cs` | 持久化 PreparedReference 与 chunks；替换或包装内存 store |
| `OfficeCopilot.Panel.WebView/Services/References/GetReferenceContentTool.cs` | 通过持久化接口解析稳定引用 |
| `OfficeCopilot.Panel.WebView/CopilotPanelControl.cs` | 构造附件引用请求；不再把持久附件上下文只放在 transient system messages |
| `OfficeCopilot.Agent.Runtime/Context/*` | 确认 compact 与预算策略保留附件目录/必要摘要 |
| `OfficeCopilot.Agent.Tests` | DTO、JSONL、上下文构造、ToolFetch 和多轮场景测试 |

---

## 7. 风险与边界

| 风险 | 处理 |
|---|---|
| 会话文件变大、JSONL 写入变慢 | 只在会话存稳定引用；二进制和大段提取内容放独立对象存储 |
| 每轮重复注入全文导致费用或上下文超限 | 每轮注入清单/摘要，按需读取 chunks；使用现有字符预算并在超限时说明 |
| 模型 Provider 对历史图片消息支持不同 | 统一持久化格式，Provider adapter 负责请求投影；逐 Provider 测试，不可用时明确告知 |
| 源文件在附加后被修改/删除 | 默认使用附加时的内容快照；对象哈希用于检测损坏 |
| 会话压缩后原始附件消息被裁剪 | 从完整消息链推导引用，或在 compact 链中保留附件目录摘要；两条链必须一致 |
| 附件对象跨会话去重后误删 | 对象不可变；回收前执行可靠引用计数/扫描，未实现前不自动删除共享对象 |
| 历史数据中附件已丢失 | 不可能从当前只含文本的消息还原；新方案只保证新写入的附件 |

---

## 8. 参考实现

- DeepSeek Harness 将附件二进制与会话日志分离，持久化引用和元数据，并保证接受的附件可在历史和后续轮次使用：
  - [附件子系统设计](https://github.com/deepseek-ai/deepseek-harness/blob/master/docs/subsystems/attachment.zh.md)
  - [附件引用 DTO](https://github.com/deepseek-ai/deepseek-harness/blob/master/packages/attachment/attachment/src/types.ts)
  - [本地附件存储与完整性校验](https://github.com/deepseek-ai/deepseek-harness/blob/master/packages/attachment/attachment-local/README.zh.md)
- OpenSidekick 的已保存聊天历史偏向文本转录，图片会从持久历史中剔除或以占位符表示；本计划不把它当作跨轮次附件存储范例：
  - [历史序列化与图片处理](https://github.com/esterhuizen/opensidekick/blob/main/src/background/sessions.js)

---

## 9. 进度追踪

| 阶段 | 状态 | 备注 |
|---|---|---|
| P0 协议和持久化边界 | 已完成 | 新增 `AgentAttachmentReference`、`AgentBrokerTurnRequest.Attachments`、`AgentBrokerSeedMessage.Attachments`、`BrokerConversationMessage.Attachments`；旧 JSONL 缺失字段时默认空列表 |
| P1 附件快照持久化 | 已完成 | `PersistentAttachmentStore`（内容寻址 blob + 对象元数据 + 会话索引、原子写、SHA-256/大小校验、宿主隔离）；Panel 接入 `PersistentReferenceArtifactStore`；`get_reference_content` 通过持久接口解析并返回明确错误码 |
| P2 会话消息持久化与后续轮次重建 | 已完成 | `AgentRuntimeService` 随 user message 持久化附件引用；`DefaultContextBuilder` 从完整会话历史重建附件目录；按窗口恢复历史原生图片，不支持图像时给出明确说明；清单不再只依赖 transient system message |
| P3 压缩、删除和 UI 生命周期 | 部分完成 | 压缩摘要保留附件名称/ReferenceId，附件目录从完整 `Messages` 重建；未自动删除共享附件对象。Panel 已透传 `ChatMessageState.Attachments`，但历史附件 chip/移除入口尚未渲染 |
| P4 测试、诊断与渐进发布 | 部分完成 | 新增 9 个单测覆盖存储重建/完整性/错误、宿主隔离、快照读取、JSONL 兼容、上下文目录与历史图片、压缩后目录、运行时两轮场景；添加附件上下文诊断日志；真实 Excel/Word/PowerPoint 手工验收待做 |

