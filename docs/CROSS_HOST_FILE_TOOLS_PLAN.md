# 跨 Copilot 文件级内置工具统合实施计划

> 状态：**阶段 1–3 已实施**（阶段 4 为可选后续；真实 Office 加载项手工验收待执行）
> 范围：把 Excel / Word / PowerPoint 三个 Copilot 的文件级（OpenXml、按文件路径）内置工具统一到共享目录；宿主活动文档（COM）工具继续按宿主隔离。支持在任意宿主中解析/处理 docx / xlsx / pptx 附件及磁盘文件。
> 原则：**工具定义共用、文件能力跨宿主；当前打开文档的操作仍走宿主原生工具；上传附件保持不可变快照。**

---

## 1. 背景

当前三个加载项的工具目录是分别维护的：

- Excel 目录只注册 `ExcelFile*` + `OpenXmlFile*`
- Word 目录只注册 `WordFile*`（仍位于 `Host.Word`）+ `OpenXmlFile*`
- PowerPoint 目录只注册 `PowerPointFile*` + `OpenXmlFile*`

但底层引擎 `OfficeCopilot.OpenXml.*` 已经是按格式拆分、与 Office 进程无关的共享实现，
`DocumentEngineBootstrapper` 也会同时注册 docx / xlsx / pptx 三个引擎。

这导致典型场景无法自然完成：

- 在 **Excel Copilot** 中附加了一个 `.pptx`，希望解析并处理它；
- 在 **PowerPoint Copilot** 中附加了一个 `.docx`，希望解析并处理它；
- 在 Excel 中需要读取/生成 docx，或在 PowerPoint 中读取/生成 xlsx，但对应文件级工具不在当前工具目录中；
- 模型找不到可用的原生文件工具时，容易回退到 `runtime.powershell` 拆包 Office 附件。

另一方面，三个宿主的 COM/活动文档工具（`excel_*`、`word_*`、`ppt_*` 等）属于宿主进程能力，不能简单互相通用。

---

## 2. 目标与非目标

### 2.1 目标

1. 建立**唯一的共享文件级工具目录**，三个宿主都注册同一份工具列表。
2. 让任意 Copilot 都能按文件路径读取/修改 `.docx` / `.xlsx` / `.pptx`。
3. 新增格式无关的读取入口 `office_file_read`，复用 `OfficeCopilot.Documents.Markdown` 的解析能力，
   与附件解析使用同一套 Markdown/Sections 语义。
4. 将 `WordFile*` 从 `Host.Word` 迁入 `OfficeCopilot.OpenXml.Tools`，去掉对 Word 宿主服务的依赖。
5. 保留各宿主活动文档工具，不把 COM/渲染/Deck 工具互相通用。
6. 附件快照继续由 `get_reference_content` 读取；文件级工具处理磁盘路径和新生成文件。
7. 不破坏既有工具名、用户工具开关配置和权限/确认策略。

### 2.2 非目标

- 不把 `excel_*` / `word_*` / `ppt_*` 全部注册到三个宿主；
- 不让 Excel 进程通过 COM 启动 Word/PowerPoint 来执行其他宿主的活动文档工具；
- 不改变附件持久化格式（JSONL / `PersistentAttachmentStore`）；
- 不默认向模型暴露附件本地 blob 路径；
- 不把文件级工具替换成通用 PowerShell 文件操作。

---

## 3. 现状盘点

### 3.1 工具分层

| 层 | 代表工具 | 运行位置 | 跨宿主策略 |
|---|---|---|---|
| 宿主活动文档 / COM 工具 | `excel_read_range`、`word_read_document`、`ppt_read_slide`、`ppt_deck_build` | 当前宿主进程 + 宿主适配器 | **保持宿主隔离** |
| 文件级 OpenXml 工具 | `excel_file_*`、`ppt_file_*`、`word_file_*`、`openxml_file_*` | 任意宿主进程，按文件路径操作 | **改为全宿主共享** |
| 附件读取工具 | `get_reference_content` | Panel 注册，经 HostBridge 暴露 | 已经是跨宿主共享（上一轮已修复技能白名单豁免） |
| Runtime 工具 | `runtime.powershell`、`runtime.calculate` 等 | Broker 进程 | 三宿主通用 |

### 3.2 当前共享文件工具清单

`OfficeCopilot.OpenXml.Tools` 现有 24 个文件级工具：

| 类别 | 数量 | 工具 |
|---|---:|---|
| Excel 文件级 | 12 | `excel_file_read_range`、`excel_file_read_table`、`excel_file_read_chart`、`excel_file_write_range`、`excel_file_write_table`、`excel_file_set_formula`、`excel_file_add_table`、`excel_file_insert_rows`、`excel_file_add_named_range`、`excel_file_add_validation`、`excel_file_add_data_bar`、`excel_file_add_chart` |
| PowerPoint 文件级 | 9 | `ppt_file_read_text`、`ppt_file_add_slide`、`ppt_file_add_textbox`、`ppt_file_set_shape_text`、`ppt_file_add_table`、`ppt_file_add_picture`、`ppt_file_add_notes`、`ppt_file_set_background`、`ppt_file_add_chart` |
| OpenXml 通用 | 3 | `openxml_file_validate`、`openxml_file_create`、`openxml_file_merge` |

`OfficeCopilot.Host.Word/Tools/File` 另有 4 个文件级工具：

| 工具 | 当前实现 | 问题 |
|---|---|---|
| `word_file_toc` | `WordDocumentEngine` OpenXml | 位于 Host.Word，其他宿主无法调用 |
| `word_file_watermark` | `WordDocumentEngine` OpenXml | 同上 |
| `word_file_numbering` | `WordDocumentEngine` OpenXml | 同上 |
| `word_file_field` | `WordDocumentEngine` OpenXml | 同上 |

现状缺口：

1. Word 没有纯 OpenXml 的**按路径读取 docx** 工具（`word_read_*` 是 COM 活动文档工具）；
2. 没有格式无关的 `office_file_read`，跨格式解析没有统一入口；
3. 同一批文件工具三端各自手写工具列表，注册逻辑重复；
4. Word 文件工具继承 `WordFileToolBase -> WordToolBase`，理论上绑定 `IWordToolHost`（虽然 4 个工具实际都要求显式 `filePath`，没有使用 `ResolveFilePath`）；
5. PowerPoint 测试 `PowerPointToolCatalogTests.Catalog_UsesPptPrefixAndGroups` 当前要求所有分组名以 `ppt.` 开头，共享注册时需要明确分组策略。

### 3.3 宿主活动文档工具（保留）

以下分组工具不进入共享目录，继续由对应宿主的 HostAdapter 执行：

- Excel：`excel.context` / `excel.read` / `excel.write` / `excel.advanced`
- Word：`word.context` / `word.read` / `word.write` / `word.navigation` / `word.advanced`
- PowerPoint：`ppt.context` / `ppt.read` / `ppt.write` / `ppt.backup` / `ppt.style` / `ppt.deck` / `ppt.vba`

它们提供了文件级工具无法替代的能力：当前未保存状态、COM 撤销、确认弹窗、备份、Excel 写入影响预检、PowerPoint 渲染/Deck 构建等。

### 3.4 附件读取链路现状

- `OfficeCopilot.Documents.Markdown.DocumentMarkdownService` 已支持 `.docx/.xlsx/.pptx`（以及旧 `.doc/.xls/.ppt` 归一化）转换；
- `ReferencePreparationCoordinator` 在附件准备时生成 `PreparedReference`（Sections / Outline / Chunks）；
- 附件持久化到 `PersistentAttachmentStore`（内容寻址 blob + 元数据 + 会话索引，按宿主隔离）；
- `GetReferenceContentTool`（`get_reference_content`）已支持 chunk/section/range/pageNumber 读取；
- 上一轮已修复：技能白名单豁免 `get_reference_content` 和 `*_file_*` 工具，防止 Excel 默认技能隐藏附件读取工具。

因此，附件“解析”本身已有跨宿主基础；本次重点是把**文件级读写工具**真正跨宿主共享，并补统一读取入口。

### 3.5 设置与状态现状

| 区域 | 文件 | 现状 |
|---|---|---|
| 共享工具目录 | `OfficeCopilot.OpenXml.Tools` | 已有 ExcelFile* / PowerPointFile* / OpenXmlFile*，但无统一目录工厂 |
| 宿主目录 | `ExcelBuiltInToolCatalog.CreateFileTools`、`WordBuiltInToolCatalog.CreateFileTools`、`PowerPointBuiltInToolCatalog.CreateFileTools` | 各自手写文件工具列表 |
| 目录包装 | `ToolCatalogBuilder.CreateGroupTools` | 负责 GroupName / HostKind / 覆盖项 / 安全字段归一化 |
| 设置界面 | `fmBuiltinToolConfig`、`fmConfig`、`fmToolEditor` | 按宿主目录枚举；`fmToolEditor` 用宿主目录测试工具 |
| 设置存储 | `BuiltinToolSettingsStore` | `builtin_tools.shared.json` + `builtin_tools.{app}.json`；当前按 app 前缀迁移旧配置 |
| 技能白名单 | `SkillPlanSupport`、`OfficeSkillCatalog` | 已豁免 `*_file_*` 前缀和 `get_reference_content`；需增加 `office_file_` |
| 测试 | `ToolCatalogRegistrationTests`、`PowerPointHostFoundationTests`、`LocalizationTests`、`OfficeSkillCatalogTests`、`SkillPlanSupportTests` | 需补充共享文件目录/新工具覆盖 |

---

## 4. 设计决策

### 4.1 两层模型

- **Host 层**：保留现有活动文档/COM 工具，仅本宿主注册。
- **Shared File 层**：`OfficeCopilot.OpenXml.Tools` 提供唯一的文件级工具目录，三个宿主都注册完整集合。

不把 Host 层工具合并到共享目录。

### 4.2 共享目录的分组与配置策略

**推荐方案（本期采用）：代码层共享，分组保持各宿主 `.file`。**

- `OfficeFileToolCatalog` 提供共享的 `CreateTools()`；
- 各宿主 `CreateFileTools(options)` 使用 `ToolCatalogBuilder.CreateGroupTools(hostKind, <宿主 File 组>, overrides, sharedTools)` 包装；
- 分组名仍为 `excel.file` / `word.file` / `ppt.file`；
- 同一共享工具在每个宿主的设置页各有一份开关，继续存 `builtin_tools.{app}.json`；
- 不破坏既有用户设置、不触发 `BuiltinToolSettingsStore` 迁移；
- 现有 `PowerPointToolCatalogTests.Catalog_UsesPptPrefixAndGroups` 继续成立。

后续若需要“一次开关三端同步”，再另立任务增加 `office.file` 共享分组与迁移（不在本期范围）。

### 4.3 工具命名与迁移

- 保留已有工具名不变：`excel_file_*`、`ppt_file_*`、`word_file_*`、`openxml_file_*`；
- 新增格式无关读取工具：`office_file_read`；
- WordFile 4 个工具仍叫 `word_file_toc/watermark/numbering/field`，避免设置与技能文本迁移；
- `SourceName` 统一为 `OpenXml`（与现有共享文件工具一致）；
- 工具 description 明确“按文件路径操作，不要求文件在 Office 中打开”。

### 4.4 新增 `office_file_read`

实现位置：`OfficeCopilot.OpenXml.Tools`（新增对 `OfficeCopilot.Documents.Markdown` 的项目引用）。

职责：按文件路径读取 docx / xlsx / pptx 的解析结果，复用附件同款解析器。

建议参数：

| 参数 | 类型 | 说明 |
|---|---|---|
| `filePath` | string，必填 | 目标 Office 文件绝对/相对路径 |
| `sectionIndex` | integer，可选，1-based | 读取指定 section（Word/PPT 页/Excel Sheet） |
| `maxChars` | integer，可选 | 输出字符上限，默认由 `MarkdownConversionOptions` 控制 |
| `includeOutline` | boolean，可选 | 是否返回完整 outline（默认 true） |

输出：

- Markdown 文本（有 `sectionIndex` 时返回对应 section）；
- outline / section 数量 / 截断提示；
- 结构化 JSON（`filePath`、`format`、`sectionCount`、`truncated`、可选 `sectionTitle`）；
- 错误码：`office_file.read_not_found`、`office_file.unsupported_format`、`office_file.read_failed`、`office_file.read_too_large`。

设计约束：

- 只读，`IsReadOnly = true`，`RequiresConfirmation = false`；
- 使用 `OpenXmlPackageSizeGuard` / `MarkdownConversionOptions` 的上限，避免大文件撑爆上下文；
- 与附件解析语义一致：sections 与 Markdown 转换结果直接来自 `DocumentMarkdownService`；
- 不负责页图渲染（附件页图继续由 `get_reference_content(pageNumber)` 提供）。

### 4.5 Word 文件工具迁移

将下面文件从 `OfficeCopilot.Host.Word/Tools/File/` 迁移到 `OfficeCopilot.OpenXml.Tools/`：

- `WordFileToolBase.cs` → 改为继承 `OpenXmlFileToolBase`，删除 `ResolveFilePath` / `IWordToolHost` 依赖；
- `WordFileTocTool.cs`
- `WordFileWatermarkTool.cs`
- `WordFileNumberingTool.cs`
- `WordFileFieldTool.cs`

命名空间改为 `OfficeCopilot.OpenXml.Tools`。工具名、参数、行为保持不变，均要求显式 `filePath`。

### 4.6 安全与边界

1. 写类文件工具仍保留 `RequiresConfirmation = true` / 高风险/中风险推断；
2. 文件级写工具执行前继续通过 `DocumentEngineRegistry.EnsureNotLocked`（或平台等价检查）避免写入被 Office 打开的锁定文件；
3. 如果目标路径等于当前宿主已打开文件，优先提示改用宿主活动文档工具，避免“写盘被 Office 下次保存覆盖”（PowerPoint 蓝图 S8）；
4. 不向模型暴露附件持久化 blob 路径；附件读取继续走 `get_reference_content`；
5. 文件级工具不豁免 critical 硬门；`SkillPlanSupport` 对 `office_file_*` 继续按 `*_file_*` 白名单策略处理（补 `office_file_` 前缀）；
6. 文件工具在 Ask 模式下仅保留只读工具（`office_file_read`、`*_file_read_*`、`openxml_file_validate`）。

### 4.7 附件处理策略

当前附件场景按两条路径处理：

1. **解析附件**：继续用 `get_reference_content`
   - 附件是持久化快照，可能来自任意路径且用户原文件可能已删除；
   - `ReferencePipeline` 已在添加时用 `DocumentMarkdownService` 解析成 sections/chunks；
   - 跨宿主能力已存在，上一轮已修复技能白名单隐藏问题；
   - 不需要把附件 blob 路径暴露给模型。
2. **生成/处理文件**：使用共享文件级工具
   - 例如 Excel 中根据 pptx 内容分析后生成/更新 xlsx，或通过 `openxml_file_create` + `ppt_file_*` 生成新 pptx；
   - 处理结果写到用户指定/工作区输出路径，不直接修改附件原文件；
   - 若后续确有“直接修改附件副本”需求，再增加“附件工作副本”能力（见 §6 阶段 4，当前不在本期承诺范围内）。

---

## 5. 改动范围清单

### 5.1 新增文件

| 文件 | 作用 |
|---|---|
| `OfficeCopilot.OpenXml.Tools/OfficeFileToolCatalog.cs` | 共享文件级工具目录工厂：集中创建 24 个现有工具 + 4 个迁移的 WordFile 工具 + 新增 `office_file_read` |
| `OfficeCopilot.OpenXml.Tools/OfficeFileReadTool.cs` | 格式无关的 `office_file_read` 读取工具（复用 `DocumentMarkdownService`） |
| `OfficeCopilot.OpenXml.Tools/WordFileToolBase.cs` | 迁移后的 Word 文件工具基类（继承 `OpenXmlFileToolBase`） |
| `OfficeCopilot.OpenXml.Tools/WordFileTocTool.cs` | 从 Host.Word 迁移 |
| `OfficeCopilot.OpenXml.Tools/WordFileWatermarkTool.cs` | 从 Host.Word 迁移 |
| `OfficeCopilot.OpenXml.Tools/WordFileNumberingTool.cs` | 从 Host.Word 迁移 |
| `OfficeCopilot.OpenXml.Tools/WordFileFieldTool.cs` | 从 Host.Word 迁移 |
| `OfficeCopilot.Agent.Tests/OpenXml/OfficeFileToolCatalogTests.cs`（新建或归入现有测试目录） | 共享目录/工具集合/宿主上下文无关性测试 |
| `OfficeCopilot.Agent.Tests/OpenXml/OfficeFileReadToolTests.cs` | `office_file_read` 解析/边界/错误测试（可使用临时 docx/xlsx/pptx 或现有 fixture writer） |

### 5.2 修改文件

| 文件 | 改动 |
|---|---|
| `OfficeCopilot.OpenXml.Tools/OfficeCopilot.OpenXml.Tools.csproj` | 增加对 `OfficeCopilot.Documents.Markdown` 的 `ProjectReference` |
| `OfficeCopilot.Host.Excel/Tools/Registration/ExcelBuiltInToolCatalog.cs` | `CreateFileTools` 改为从 `OfficeFileToolCatalog` 获取完整共享文件工具集，仍按 `ExcelToolGroups.File` 包装 |
| `OfficeCopilot.Host.Word/Tools/Registration/WordBuiltInToolCatalog.cs` | 同上，使用 `WordToolGroups.File`；移除对已迁移 `WordFile*` 的 `using` |
| `OfficeCopilot.Host.PowerPoint/Tools/Registration/PowerPointBuiltInToolCatalog.cs` | 同上，使用 `PowerPointToolGroups.File` |
| `OfficeCopilot.OpenXml.Tools/DocumentEngineBootstrapper.cs` | 确认三个格式引擎仍统一注册；新增工具直接复用 |
| `OfficeCopilot.Agent.Runtime/Turn/SkillPlanSupport.cs` | `BuiltInFileToolPrefixes` 增加 `office_file_`；确认 `office_file_read` 走白名单豁免 |
| `OfficeCopilot.Agent.Planning/Runtime/OfficeSkillCatalog.cs` | `SharedBaseToolNames` 增加 `office_file_read`（可选，保证提示词建议工具一致） |
| `OfficeCopilot.Agent.Runtime/Turn/DefaultContextBuilder.cs` | 工具偏好提示补充：其他格式文件/磁盘文件使用 `*_file_*` / `office_file_*`，当前文档使用宿主原生工具，附件使用 `get_reference_content` |
| `OfficeCopilot.Agent.Runtime/PowerShell/PowerShellPromptBuilder.cs` | 提示词补充 `office_file_*`，保持与工具实际名称一致 |
| `OfficeCopilot.Host.Word/Tools/File/*`（删除） | 迁移后删除原 5 个文件（保留宿主活动文档 `word_*` 工具） |
| `OfficeCopilot.Host.Word/Tools/Registration/WordInMemoryToolRegistryExtensions.cs` | 确认 `RegisterWordFileBuiltInTools()` 仍通过目录创建（无需单独实现） |
| `OfficeCopilot.Settings.WinForms/fmBuiltinToolConfig.cs` | 无需结构改动（已从宿主静态目录枚举，会自动显示新增共享文件工具）；确认分组顺序/默认开关 |
| `OfficeCopilot.Settings.WinForms/fmToolEditor.cs` | 无需结构改动；共享文件工具在三个宿主目录里均可测试，且不再依赖 `IWordToolHost` |
| `OfficeCopilot.Agent.Tests/PowerPoint/PowerPointHostFoundationTests.cs` | 更新/补充断言：PowerPoint 目录含 `ppt_file_*`、`word_file_*`、`excel_file_*`、`openxml_file_*`、`office_file_read` |
| `OfficeCopilot.Agent.Tests/Registration/ToolCatalogRegistrationTests.cs` | 增加三宿主文件工具注册一致性、禁用设置过滤、旧配置兼容测试 |
| `OfficeCopilot.Agent.Tests/Localization/LocalizationTests.cs` | 确认新工具分组名仍符合点分英文规则（分组不变则无需改动，补充新工具条目检查） |
| `docs/ARCHITECTURE.md` / `docs/CODE_MAP.md` | 更新共享文件工具目录、工具数量与分层说明 |

### 5.3 明确不改动

- 各宿主 COM/活动文档工具及注册（`excel_*`、`word_*`、`ppt_*` 除文件级工具之外的部分）；
- `Host.Excel` / `Host.Word` / `Host.PowerPoint` 的 HostAdapter 服务注册；
- `AgentBrokerTurnRequest` / `BrokerConversationMessage` / `PersistentAttachmentStore` 持久化协议；
- `GetReferenceContentTool` 的附件 chunk/section/range/pageNumber 行为（除非后续补充 `office_file_read` 共用解析 helper 的重构）；
- `BuiltinToolSettingsStore` 文件格式和迁移规则（保持 per-host `*.file` 配置）；
- `runtime.*` 工具集合。

---

## 6. 分阶段实施

### 阶段 0：基线与契约确认

**目标**：确认共享目录的 API 和分组策略，避免破坏现有测试/设置。

任务：
1. 固定分组策略：本期继续使用 `excel.file` / `word.file` / `ppt.file`，共享仅是代码定义层。
2. 确认 `OfficeFileToolCatalog.CreateTools()` 返回纯 `IAgentTool[]`，由各宿主用 `ToolCatalogBuilder.CreateGroupTools(hostKind, groupName, overrides, ...)` 包装；确保 override 仍对共享工具生效。
3. 确认 `ToolDefinitionOverride`、安全字段归一化、`ToolSafetyPolicy` 对迁移的 Word 文件工具行为不变。
4. 建立测试夹具：临时 docx/xlsx/pptx（可复用 `OpenXml.SmokeTest` 现有创建/合并 fixture 能力或 `OpenXml` 引擎直接创建）。

完成条件：目录 API 和测试夹具约定明确，无代码实现冲突。

### 阶段 1：共享文件工具目录与 WordFile 迁移

**目标**：三个宿主都具备完整的现有文件级工具（24 + 4 个），不改变工具名。

任务：
1. 新建 `OfficeFileToolCatalog`，集中实例化：
   - `OpenXmlFileValidate/Create/MergeTool`
   - 12 个 `ExcelFile*Tool`
   - 9 个 `PowerPointFile*Tool`
   - 4 个迁移后的 `WordFile*Tool`
   - 1 个新增 `OfficeFileReadTool`（可先建桩或在阶段 2 完成）
2. 迁移 `WordFileToolBase` 及 4 个 WordFile 工具到 `OfficeCopilot.OpenXml.Tools`：
   - 基类改为 `OpenXmlFileToolBase`；
   - 删除 `ResolveFilePath` / `IWordToolHost` 依赖；
   - 所有工具强制 `filePath`，不默认活动文档路径；
   - 工具名、输入 schema、错误码保持兼容。
3. 更新三个宿主 catalog 的 `CreateFileTools` 使用共享目录；保留各自的分组名与注册选项过滤逻辑。
4. 删除 `Host.Word/Tools/File` 下已迁移文件。
5. 补充测试：
   - 三宿主定义列表都包含完整共享文件工具名称；
   - 每个宿主都能创建/执行 `word_file_toc` 等工具，且不需要注册 `IWordToolHost`；
   - 工具定义分组名仍为宿主 `.file`；
   - 旧 `ToolCatalogRegistrationTests` 通过。

完成条件：三宿主工具目录一致；Word 不再私有维护文件工具；现有测试全部通过。

### 阶段 2：新增 `office_file_read` 并接入解析/提示

**目标**：提供格式无关的统一解析入口，复用附件同款 Markdown 解析。

任务：
1. `OfficeCopilot.OpenXml.Tools` 引用 `OfficeCopilot.Documents.Markdown`；
2. 实现 `OfficeFileReadTool`：
   - 支持 `.docx/.xlsx/.pptx`（及现有旧格式归一化能力）；
   - 读取 `DocumentMarkdownService` → 返回 outline + sections/markdown；
   - 支持 `sectionIndex`、`maxChars`、`includeOutline`；
   - 尺寸/超时/不支持格式/不存在/损坏返回明确错误码；
   - 只读，低风险，不需要确认。
3. 将 `office_file_read` 注册进 `OfficeFileToolCatalog`。
4. 更新技能与提示词：
   - `SkillPlanSupport.BuiltInFileToolPrefixes` 增加 `office_file_`；
   - `OfficeSkillCatalog.SharedBaseToolNames` 增加 `office_file_read`；
   - `DefaultContextBuilder.BuildNativeToolPreferencePrompt` / `PowerShellPromptBuilder` 指向正确工具名与用途（当前文档 → host 工具；其他文件 → `office_file_*`/`*_file_*`；附件 → `get_reference_content`）。
5. 测试：
   - 用临时 docx/xlsx/pptx 验证 `office_file_read` 返回 section/outline/Markdown；
   - 验证大文件截断、缺失文件、错误格式、sectionIndex 越界；
   - 验证技能命中时 `office_file_read` 不被白名单隐藏；
   - 验证 Ask 模式只暴露只读工具。

完成条件：任一宿主可通过 `office_file_read` 解析任一 Office 格式文件；附件解析仍走 `get_reference_content`。

### 阶段 3：边界保护、设置验证与测试收口

**目标**：确保共享不破坏宿主安全和设置界面。

任务：
1. 文件写工具目标保护：
   - 复核 `DocumentEngineRegistry.EnsureNotLocked` 对已打开文件的拒绝；
   - 增加（或记录为后续）当前宿主打开文档路径检测，命中时返回明确引导：改用宿主原生工具；
   - 确认写工具仍保留 `RequiresConfirmation` 和风险等级。
2. 设置界面验证：
   - `fmBuiltinToolConfig` 在 Excel/Word/PowerPoint 均显示完整共享文件工具列表；
   - 禁用某文件工具仅影响当前宿主的配置（本期 per-host 策略）；
   - `fmToolEditor` 可测试任意共享文件工具；
   - `BuiltinToolSettingsStore` 迁移旧设置不回归。
3. 补测试：
   - `ToolCatalogRegistrationTests`：设置禁用/启用、旧配置兼容、`openxml_file_*` 等共享工具不重复；
   - `PowerPointHostFoundationTests`：更新目录预期（仍 `ppt.` 分组）；
   - `LocalizationTests`：新工具 DisplayName/GroupName 检查；
   - `SkillPlanSupportTests` / `OfficeSkillCatalogTests`：补充 `office_file_*` 豁免与基础工具。
4. 文档更新：
   - `docs/ARCHITECTURE.md` 工具分层与共享目录说明；
   - `docs/CODE_MAP.md` 工具文件清单；
   - 可在 `README` 工具说明中补充跨宿主文件工具能力（如适用）。

完成条件：自动化测试通过；设置界面三宿主均正常；无宿主边界破坏。

### 阶段 4（后续可选）：附件工作副本与格式能力补齐

仅在确认存在“直接修改附件文件”的需求后实施：

- **附件工作副本**：增加工具/流程把 `referenceId` 指向的不可变快照复制到会话工作区（不暴露原 blob 路径），文件工具操作副本，输出新文件路径；
- **Word 文件级写能力补齐**：当前迁移后的 WordFile 只有 toc/watermark/numbering/field，若需要从 Excel/PPT 直接生成复杂 docx，可补充纯 OpenXml 的 `word_file_insert_text` / `word_file_add_table` / `word_file_replace_text` 等，或统一使用 docx 模板 + `openxml_file_merge`；
- 评估是否将文件工具配置从 per-host `.file` 迁移为共享 `office.file` 分组。

---

## 7. 测试计划

### 7.1 单元测试

1. **共享目录完整性**
   - 三宿主 `CreateAllAvailableDefinitions()` 都包含：
     - 12 个 `excel_file_*`
     - 9 个 `ppt_file_*`
     - 4 个 `word_file_*`
     - 3 个 `openxml_file_*`
     - 1 个 `office_file_read`
   - 工具名无重复，分组均属于当前宿主 `.file`。
2. **WordFile 迁移**
   - 在没有任何 `IWordToolHost` 服务的 `ToolExecutionContext` 下执行 `word_file_*`（显式 filePath）应成功；
   - 缺失 `filePath` 返回参数错误，不回退活动文档。
3. **office_file_read**
   - docx / xlsx / pptx 正常解析，返回 outline/sections；
   - `sectionIndex` 读取指定章节/工作表/幻灯片；
   - 文件不存在、损坏、格式不支持、超过大小上限、截断行为；
   - 只读安全字段与 Ask 模式暴露。
4. **技能/白名单**
   - 在 Excel/PPT/Word 技能计划下，`office_file_read`、`*_file_*`、`get_reference_content` 保持可见；
   - 非文件工具仍受原技能白名单约束。
5. **工具注册/配置**
   - `ToolCatalogBuilder.CreateRegistrationOptions` / `CreateConfiguredTools` 对共享文件工具按宿主 `.file` 分组正确过滤；
   - `BuiltinToolSettingsStore` 既有迁移测试不回归；
   - `fmToolEditor` 测试逻辑（逻辑层验证或直接测试宿主目录 `CreateAllAvailableTools`）能找到并执行共享文件工具。

### 7.2 宿主桥接/集成测试

- 构造 Excel/Word/PowerPoint 的 `HostBridgeCapabilities`，确认 `Tools` 中均包含完整共享文件工具；
- 通过 `ToolCatalogBuilder` 构建的目录传给 `DefaultToolDispatcher.BuildModelTools`，验证模型可见工具集合（含 `/skill`、Ask/Agent 模式）；
- 验证 `office_file_read` 与 `get_reference_content` 在同一个会话中同时可用。

### 7.3 真实 Office 手工验收

至少覆盖：

1. **Excel 附加 PPTX**
   - 上传 pptx 附件，询问内容 → 通过 `get_reference_content` 按 slide section 读取；
   - 通过 `ppt_file_*` / `office_file_read` 处理另一路径 pptx，验证不依赖 PowerPoint 宿主 COM。
2. **PowerPoint 附加 DOCX**
   - 上传 docx 附件，询问文档内容 → `get_reference_content` 读取；
   - 通过 `word_file_*` / `office_file_read` 处理磁盘 docx（创建/校验/字段/水印/TOC）。
3. **Excel 处理 DOCX/PPTX**
   - Excel 中读取/生成 docx/pptx 文件路径，验证工具执行成功且不出现“工具不存在”回退 PowerShell。
4. **边界**
   - 当前打开文件被文件工具写入时应拒绝并提示；
   - 关闭文件工具组后宿主工具仍正常；
   - 重启 Office/Broker 后设置与附件引用仍一致。

---

## 8. 风险与回滚

| 风险 | 影响 | 应对 |
|---|---|---|
| `OfficeCopilot.OpenXml.Tools` 新增对 `Documents.Markdown` 的引用 | 依赖/打包变化、启动体积增加 | 确认无循环依赖（Markdown 不依赖 OpenXml.Tools）；构建/安装包验证文件复制 |
| 共享工具在三个目录重复注册造成工具名冲突 | `InMemoryToolRegistry.Register` 抛重复异常 | 每个宿主只从 `OfficeFileToolCatalog` 实例化一次；测试断言无重复 |
| PowerPoint 目录测试/分组规则 | 现有测试假设所有分组 `ppt.*` | 本期保持 `ppt.file` 分组，测试不变；若未来改 `office.file` 需同步更新 |
| 设置界面配置文件出现三份共享工具状态 | 用户误以为一处关闭即全局关闭 | 计划文档明确 per-host；后续阶段再评估统一 `office.file` 配置与迁移 |
| 文件工具写当前打开文件 | 被 Office 保存覆盖、数据丢失 | 复用/强化 `EnsureNotLocked` + 活动文档路径检测 + 确认门；提示改用宿主原生工具 |
| 附件原文件被误修改 | 不可变快照语义破坏 | 文件工具不接收附件 blob 路径；后续工作副本使用复制路径 |
| 大文件/旧格式转换耗时长 | 模型等待、上下文过大 | 复用 `OpenXmlPackageSizeGuard` / `MarkdownConversionOptions` 超时与字符上限 |
| 技能白名单再次隐藏共享工具 | 模型回退 PowerShell | `SkillPlanSupport` 在 `office_file_` 前缀加入豁免；测试覆盖 |
| 回滚 | 需要快速恢复 | 共享目录集中在单一工厂，可将其退回只注册原宿主工具；迁移的 WordFile 可按原路径恢复，不影响附件存储 |

---

## 9. 验收标准

- [ ] 任一宿主（Excel / Word / PowerPoint）都能列出并调用 `excel_file_*`、`ppt_file_*`、`word_file_*`、`openxml_file_*`、`office_file_read`；
- [ ] Excel 附加 pptx、PowerPoint 附加 docx 时，附件解析通过 `get_reference_content` 正常工作，文件操作通过共享文件工具正常工作；
- [ ] `WordFile*` 已迁入 `OfficeCopilot.OpenXml.Tools`，Host.Word 不再重复维护；
- [ ] 共享文件工具在技能计划下不被白名单隐藏，Ask 模式只暴露只读文件工具；
- [ ] 当前打开的文档仍由宿主原生工具操作，文件写工具不会静默覆盖已打开文件；
- [ ] 设置界面三宿主均能显示/开关共享文件工具，旧配置迁移测试通过；
- [ ] 新增/修改测试全部通过，并完成 Excel / Word / PowerPoint 真实加载项手工验收。

---

## 10. 待确认事项

1. **分组策略**：是否确认本期保持 `excel.file` / `word.file` / `ppt.file` 独立分组，还是希望直接统一为 `office.file`（后者需要设置存储迁移与测试更新）？
2. **工具命名**：是否确认保留 `word_file_*` / `ppt_file_*` / `excel_file_*` 旧名，新增中性 `office_file_read`？
3. **Word 文件级写能力**：本期是否仅迁移现有 4 个 WordFile 工具 + 通用读取，还是同时补齐纯 OpenXml 的 `word_file_insert_text` / `word_file_add_table` 等？
4. **附件修改**：是否存在“直接修改附件副本/原附件”的实际需求？若无，本期只让文件工具处理用户路径与新输出文件；若有，将阶段 4 的工作副本方案纳入本期。
