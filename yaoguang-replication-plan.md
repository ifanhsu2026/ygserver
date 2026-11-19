# YGServer 复刻 YaoGuang 能力体系 · 实施方案

> 版本：v1.0（2026-11-09）
> 基准：`D:\YaoGuang`（macOS Swift 原版，574 源文件 / 6.6MB / CHANGELOG 199 条版本条目，v1.0.0→v2.7.6）
> 目标：`<部署根>\source`（.NET 10，Kernel 10 / Infrastructure 8 / Host 8 / Projects 4，约 30 个 .cs 文件，当前线上 0.1.3）
> 现状基线：YGServer 37 个工具 / 1 个技能 / 1 条规范 / 5 个 Agent；YaoGuang ≈95 工具 / 42 元方法 / 25 规范 / 9 组合 / 9 soul

---

## 摘要

三个失败对话的根因已全部定位到具体代码行，并区分清楚了「真缺陷」与「缺配置」。方案分 **6 个批次、28 个功能项**，总工作量约 **28 人日**，全部走 YGServer 既有的 `dotnet publish → make-manifest → upgrade` 发布链路。

| 批次 | 内容 | 解决问题 | 工作量 | 目标版本 |
|---|---|---|---|---|
| **M0** | 三个失败点止血 | 子 Agent 死循环 / HTML→PDF / 附件只写不读 | 3.5 人日 | 0.2.0 |
| **M1** | 搜索套件升级（Tavily 深度化） | 「管理员尚未配置搜索服务」 | 2 人日 | 0.2.1 |
| **M2** | 附件与多模态闭环 | 附件无下载/列表入口 | 2.5 人日 | 0.2.2 |
| **M3** | 规范 / 技能 / Soul 三库体系 | 「完整的 Agent 功能」 | 8 人日 | 0.3.0 |
| **M4** | Agent 运行框架复刻 | 提示词 18 段 / 上下文预算 / 工具治理 | 6 人日 | 0.4.0 |
| **M5** | 记忆引擎 + 证据与验收协议 | 长链可信度 | 5 人日 | 0.5.0 |

**优先级原则**：先用 M0 消掉已经造成生产损失的问题 → 再用 M1/M2 补齐「Agent 能自己干活」的外部能力 → 最后做 M3/M4/M5 的体系化建设。**M3 之前不动提示词结构**，避免同时改数据层和装配层导致无法归因。

### 关键澄清（三条容易误判的事实）

1. **Tavily 不是「从零接」**。`Infrastructure\WebTools.cs:124-149` 已有 tavily / serpapi / searxng 三条通路。真实问题是**管理端没有配置任何 provider**，所以 `WebTools.cs:102` 的 `Provider == "none"` 短路直接返回「管理员尚未配置搜索服务」。M1 的重点不是接线，而是**零配置降级 + 多 Key 故障转移 + 结果质量 + 诊断性错误**。
2. **附件功能不是「没有」而是「只写不读」**。`Host\ApiChat.cs:97-114` 的上传端点是完整的（multipart + 配额 + SHA256 去重 + 文本抽取）；缺的是 GET 列表 / GET 下载 / DELETE，以及附件落在工作区外导致 `/api/v1/files/download` 取不到。
3. **死循环检测器没坏，是覆盖范围太窄**。`Kernel\Reliability.cs:7-30` 的 `ToolCallLoopDetector` 按 `工具名 + \u001F + 原始参数` 精确匹配，`read_material` 每换一个 offset 就是一次「全新调用」，于是 8 次翻页全部漏检。而 `SearchTrafficGuard` 只管 `web_search`，不管 `search_materials` / `read_material`——子 Agent 死循环发生在**本地资料检索**这条完全没设防的通道上。

---

## 第一部分：三个失败点的根因与修复方案（M0）

### 1.1 子 Agent 死循环 + 「（子 Agent 无输出）」——最严重

#### 根因分层

**现象层**（run `8324ce5b`，子目录 `sub-a8a650fc`，30 条消息 / 19 个工具输出）：

| 工具 | 次数 | 参数变化 |
|---|---|---|
| `search_materials` | 6 | 基金 → 股权投资基金 → 蜀道（四川）股权投资基金 → 农银前海 → 投资基金管理有限公司 → 农银前海深圳投资基金管理有限公司 |
| `read_material` | 8+ | 同一份 899,678 字符 xlsx，offset = 0 / 12000 / 18000 / 21000 / 24000 / 36000 / 40000 / 70000 |
| `read_tool_output` | 5 | 重复读同一 ref |

16 轮迭代全耗在翻页，最终没产出正文 → `SubAgents.cs:55` 返回「（子 Agent 无输出）」→ 父运行被 cancelled。

**检测层（为什么没拦住）**：

- `Kernel\Reliability.cs:16` `Key(name, args) => name + "\u001F" + args` —— 精确参数字符串比对。offset 不同 → key 不同 → `RepeatCount` 永远归 1 → `ShouldBreak` 永不触发。
- `Kernel\Reliability.cs:111` `SearchTrafficGuard` 的 `Gate(query, scope, tree)` 只在 `WebTools.cs:106` 被 `web_search` 调用。`search_materials` / `read_material` 走 `Projects\ProjectTools.cs`，**完全不经过任何闸门**。
- YaoGuang 同样按精确参数比对 `ToolCallLoopDetector`（`SubAgentGuards.swift:138-196`），但额外有 `SearchTrafficGuard` 的**近重复 Jaccard 0.6 兜底**，且其守卫对象覆盖了更多通道。YGServer 抄了检测器却没抄兜底，且守卫覆盖面更窄。

**结构层（为什么模型要盲翻）**：

- `Projects\ProjectTools.cs:266` `search_materials` 返回 `- [{Kind}] {Title}（id={Id}）：{Snippet}` —— **只有 snippet，没有命中位置**。
- 底层 `Infrastructure\SqliteStores.cs:119` 用 SQLite FTS5 的 `snippet(fts,1,'[',']','…',24)`，FTS5 的 snippet **不携带字符偏移**；且 `fts` 表里存的是 tokenize 后的正文，反查原文字符位置必须回到原文。
- `Projects\ProjectTools.cs:283-285` `read_material` 只能靠 `offset` 整数盲翻，每页上限 12000 字符；899,678 字符 = **75 页**。模型没有任何依据知道该翻到第几页，只能挨个试。

**空输出层**：

- `Kernel\SubAgents.cs:52-55`：`ok = outcome.Status is Succeeded or Partial`，而 `text` 为空时返回 `outcome.ErrorMessage ?? "（子 Agent 无输出）"`。**`ok` 仍是 true** —— 父 Agent 收到一个「成功但内容是占位符」的结果，无从判断该重试还是该放弃。
- YaoGuang 对此有 `MemoryOutputSanitizer.looksLikeFailurePlaceholder`（匹配「错误: / error: / failed: / （已处理，无返回内容）/ （已达最大工具调用次数）」），命中即返回 `success:false`，并在父 Agent 侧做补偿：产物已落盘 → `partial` + `deliveredWithoutSummaryNote`；否则 `empty` 失败。

#### 修复方案

**M0-A1 让检索能定位（根因主修）**

改 `Projects\ProjectTools.cs` 的 `SearchMaterials` 与 `ReadMaterial`，把「坐标」还给模型：

1. `search_materials` 每条命中补三件事：**命中字符偏移 `offset`**、**上下文窗口**（命中点 ±400 字符）、**命中词列表**。
   - 实现：`ProjectService.Search`（`ProjectService.cs:248`）拿到 FTS 命中后，对每条命中调 `svc.MaterialText(h.Id)` 取原文，用检索词（复用 `SearchTrafficGuard.Tokens` 分词）在原文中定位首个命中位置。
   - 新输出格式：
     ```
     - [material] 《蜀道集团产权结构汇总表2022.7.27.xlsx》(id=m_a1b2, v3, 全文 899678 字符)
       命中 offset=18342（可用 read_material(material_id=m_a1b2, offset=17942, limit=1200) 直读）
       …上下文…
     ```
2. `read_material` 增加 **`query` 参数**：`read_material(material_id, query="蜀道")` → 服务端自行定位并返回命中窗口，模型**不需要知道 offset**。保留 `offset`/`limit` 作兜底翻页。
3. `read_material` 输出补 **行号**（`第 1204–1208 行`），让模型能引用位置。
4. `read_material` 增加「已读区间」回执：同一 `material_id` 已读过的区间在返回里标注 `[已读区间 0-12000]`，给模型显式反馈。

> 验收口径：用《蜀道集团产权结构汇总表2022.7.27.xlsx》重跑「蜀道基金公司属于几级公司」——
> - 子 Agent 工具调用总数 **≤ 6**（基线 19）
> - `read_material` 调用次数 **≤ 3**（基线 8+）
> - 产出正文包含目标结论，且带**可核验的资料引用**（文件名 + 行号/偏移）
> - `search_materials` 输出的每条命中都含 `offset=` 字段（脚本断言 100% 命中）

**M0-A2 语义级死循环检测（安全网）**

在 `Kernel\Reliability.cs` 新增 `SemanticLoopDetector`，与现有精确匹配器**并行**判定（精确匹配器保留，因为它覆盖「完全相同参数重复调用」）：

- **归一化键**：按工具族提取「资源标识」——
  - `read_material` → 资源键 = `material_id`，参数 = `offset` 分桶（`offset / 12000`）
  - `read_file` → 资源键 = `path`，参数 = `offset` 分桶
  - `read_tool_output` → 资源键 = `ref`
  - `search_materials` → 资源键 = 项目 id，参数 = 查询词集合
  - `web_search` → 资源键 = 任务，参数 = 查询词集合
- **三条判定规则**（任一命中即中断）：
  1. **同资源重复读**：`reuseCount ≥ 6` 且 `reuse + fresh ≥ 12` 且 `reuse ≥ fresh`（照搬 YaoGuang `SubAgentGuards` 第一道闸的判据）
  2. **同工具同资源但参数全异**：`read_material` 对**同一 material_id** 在窗口内用 ≥4 个**互不相同**的 offset —— 这正是「盲翻页」的指纹
  3. **检索换词重搜**：同一资源键的查询词 Jaccard ≥ 0.6 连续 ≥2 次（复用 `SearchTrafficGuard.Tokens` / `Jaccard`）
- **中断语义**：不直接判失败（YaoGuang 五层监督原则③「新增守卫自身出错不得导致主任务失败」），而是**注入强制收尾指令**：「已连续多次在同一资料上换位置翻找。停止翻页，基于已读内容写出结论，并列出未覆盖的问题。」仅当子 Agent 在收尾轮仍无产出，才升级为 `loop_detected`。

> 验收口径：
> - 构造「offset 遍历型」调用序列（同一 material_id，8 个不同 offset），断言第 4 次即触发规则 2 并收到收尾指令
> - 构造「换词重搜型」（6 个近义查询词），断言第 2 个 Jaccard ≥ 0.6 的查询即触发规则 3
> - 回归：现有的「list_files 重复 3 次 → loop_detected」用例仍通过（精确匹配器未被破坏）
> - 断言守卫本身不抛异常、不影响成功路径（正常 3 次不同文件读取不被误杀）

**M0-A3 资料检索纳入检索流量闸**

`Kernel\Reliability.cs` 的 `SearchTrafficGuard` 扩展：新增 `NoteRetrieval(scope, tree, kind)`，`search_materials` / `read_material` 消费**同一配额**（`Actions` 计数）。

- 沿用 YaoGuang 的 H1 修复口径：**搜索与抓取/本地读取共用唯一消费入口**，不允许换通道绕过配额。
- `search_materials` 每次 +1；`read_material` 每次 +1。
- 配额沿用 `PerRunSearchCap = 32` / `PerTreeSearchCap = 96`，但**分类计数**（web / local）便于诊断与调参。
- 达到上限 → 与 web 一致地注入收尾指令，而非硬失败。
- **重要**：此闸必须在 M0-A1 之后上线。若先上闸，会把「盲翻页」从「死循环」变成「被配额拦住但仍没答案」，治标不治本。

**M0-A4 子 Agent 空输出判定**

改 `Kernel\SubAgents.cs:52-55`：

1. 引入 `PlaceholderDetector.looksLikeFailure(text)`：匹配 `（子 Agent 无输出）`、`（已处理，无返回内容）`、`（已达最大工具调用次数）`、`error:`、`failed:`、`错误:` 等。
2. 命中时返回 `success:false`，`errorClass` 置 `empty_output`，错误消息带上**可诊断信息**：子 Agent 实际执行了多少轮、调用了哪些工具、是否有产物落盘。
3. 父 Agent 侧补偿（照搬 YaoGuang）：
   - 子 Agent 有产物落盘 → 返回 `success:true` + `partial` + 附注「已产出文件但无总结文字，请直接读取产物」
   - 无产物 → 返回 `success:false`，提示父 Agent「该子任务未产出任何内容，可改派或缩小范围」
4. **禁止**把「子 Agent 无输出」当作正常文本返回给父 Agent。

> 验收口径：构造一个只调工具不产出文字的子 Agent，断言 `delegate_to_sub_agent` 返回 `success:false` + `errorClass=empty_output`，且**不再出现「（子 Agent 无输出）」字面量**出现在父 Agent 的 tool 结果里。

**M0-A5 子 Agent 委派的强制收敛**

`Kernel\AgentRunner.cs`：子 Agent 连续 **N 轮（默认 5）无实质进展**（无新文件产出、无新资料命中、工具输出与上轮高度重复）→ 强制收尾（复用现有 `wrapReason` 通道，新增 `wrapReason="loop"`）。沿用现有 `wrapLeft = 4` 的收尾预算，不额外增加轮次。

---

### 1.2 HTML→PDF 缺失

#### 根因

`Infrastructure\Documents.cs:92-99` `FindRenderer` 在 `addons\renderer-chromium\` 下找 `chrome.exe` / `chrome-headless-shell.exe`；该目录**未安装**。`Documents.cs:198` 因此走降级分支：

> PDF 渲染包未安装，无法生成 PDF；已降级输出 {path}.html。请在最终回答中如实说明 PDF 未生成。

**这不是代码缺陷**——YGServer 已经做了正确的事：检测缺失 → 降级 → **如实告知**（没有假装成功）。但产品结果是用户拿不到 PDF。

对照 YaoGuang：它用**进程内 WKWebView**（`Utils\HTMLToPDFConverter.swift:95-97`），WebKit 随 OS 提供，**零外部依赖**——所以 YaoGuang 从来没遇到这个问题。YGServer 依赖外部 Chromium 是架构选择，不是 bug。

#### 修复方案

**M0-B1 渲染器落地（三选一，推荐 A）**

| 方案 | 做法 | 优点 | 代价 |
|---|---|---|---|
| **A（推荐）** 随包分发 Chromium | 用 `chrome-headless-shell` 放进 `addons\renderer-chromium\` | 现有 `FindRenderer` **一行不改**；`--print-to-pdf` 已接好；无新依赖 | 二进制约 130MB；需在打包链路分发 |
| **B** Playwright .NET | `page.pdf({format, margin, printBackground})` | **原生分页**（省掉 YaoGuang 手写的切片逻辑）、边距可控、CSS 支持最完整 | 新增 NuGet + 浏览器下载路径要在服务账户下固定（`PLAYWRIGHT_BROWSERS_PATH`） |
| **C** WebView2 | 用系统内置 Edge Chromium | 零安装体积 | Win11 家庭版有、Server/LTSC 不一定有；服务进程内 WebView2 有线程与生命周期坑 |

**推荐落地**：**主路径 B（Playwright），兜底 A（现有 chrome CLI）**，即把 `FindRenderer` 升级为 `Renderers.Resolve()` 返回渲染器枚举（`playwright` / `chrome-cli` / `null`）。理由：PDF 是「投资研究」类交付物的主形态，页边距、`printBackground`（图表背景色）、A4 尺寸准确性直接决定成品质量；Playwright 的 `page.pdf()` 直接给这三项，而 Chromium CLI 只有 `--print-to-pdf`。

**打包与安装**：新增 `YGServer.exe addon install renderer-chromium`（与现有 `addons\` 目录设计一致，`tools\package.sh` 扩展），`install` 子命令增加 `--with-renderer` 开关；`doctor` 增加一项「渲染器可用性」自检并纳入输出。

**M0-B2 移植 YaoGuang 的 12 条工程细节**（这些是「能出 PDF 但很丑 / 会静默失败」的根因，逐条落到 `Infrastructure\Documents.cs`）：

| # | YaoGuang 做法 | YGServer 落地 |
|---|---|---|
| 1 | **空输入防御**（`GenerateDocumentTool.swift:230-262`）——缺 content/source_html 明确报错，绝不生成空 PDF 且报成功 | `format=pdf` 且内容为空 → `ToolResult.Fail`，错误文案给出「若刚用 write_file 写过 HTML，请用 source_html 传路径」 |
| 2 | **`source_html` 多候选路径解析**（`:195-226`）——依次试「工作区根 / assets/outputs / results / 本轮产出目录」 | `generate_document` 增加 `source_html` 参数（文件路径或内联 HTML），按多候选解析 |
| 3 | **模板样式注入兜底**（`:108-121`） | `write_file` 注入一次，`generate_document` 再兜底一次，避免无样式 PDF |
| 4 | **页面格式枚举**（`HTMLToPDFConverter.swift:32-48`） | `page_format` 参数：`a4_portrait` / `a4_landscape` / `slide16x9` / `slide9x16` |
| 5 | **别名容错**（`:277-288`、`:264-274`） | `a4竖`/`portrait`/`幻灯片`/`word`/`excel`/`powerpoint`/`markdown`/`htm` 归一 |
| 6 | **加载完成判定**（`:185-195`） | Playwright `waitForLoadState("networkidle")` + 独立超时；不用 `load` 事件 |
| 7 | **超时兜底 30s**（`:54`） | 渲染超时 60s，超时 kill 进程并保留 html，返回 `render_failed` |
| 8 | **禁止离屏模态打印**（`:58`） | 明确不用 `System.Printing` / `PrintDocument` 离屏路径（会挂起） |
| 9 | **单位换算 72/96**（`:121`） | A4 = 8.27in × 11.69in；Chromium 打印按 in 换算 |
| 10 | **产物登记为附件**（`:182`） | 生成即登记进 artifact 列表并挂到助手消息 |
| 11 | **工作区边界校验**（`:74-76`） | 已有 `WorkspaceScope`，沿用 |
| 12 | **pptx 格式补齐** | `generate_document` 增加 `pptx`；YaoGuang 是零依赖手写 OOXML（`OfficeDocumentWriter.swift:748-919`）。YGServer 已有 `DocumentFormat.OpenXml` 依赖，直接用 OpenXML SDK 生成，成本更低 |

> 验收口径：
> - 「研究晶圆代工行业，输出 PDF」重跑：`generate_document(format=pdf)` 产出**真实 PDF 文件**（非 html 降级），`pdfinfo`/文件头校验有效页数 ≥ 1
> - `format=pdf` 且内容为空 → 返回 `Fail`，**不产出任何文件**
> - `source_html` 指向工作区根 / 子目录 / 绝对路径三种写法均命中
> - `format=pptx` 产出可被 `python-pptx` 打开且页数正确
> - 渲染超时场景：mock 一个挂起页面 → 60s 内返回 `render_failed` 并保留 html

---

### 1.3 附件功能缺失

#### 根因

`Host\ApiChat.cs:97-114` 上传端点完备（multipart → 配额检查 → 落盘 → 文本抽取 → 200k 截断 → 入库）。缺三样：

1. **没有读端点**。全库只有这一个附件路由；没有 GET 列表、没有 GET 下载、没有 DELETE。
2. **落盘位置在工作区外**。`ApiChat.cs:105` 写 `<userRoot>\attachments\<convId>\`，而 `ApiChat.cs:217` 的 `/files/download` 的 root 是 `<userRoot>\files` —— **即使前端想下载也取不到**。
3. **前端只渲染标签**。`web\src\views\Chat.vue:147` 输出 `📎 {fileName}`，无下载入口、无大小/类型信息、无失败提示。

对照 YaoGuang：`Utils\AttachmentProcessor.swift` 有完整双轨链路（图片走 `image_url` 给视觉模型 + Vision OCR 出文本给非视觉模型），非图片走「30000 字给上下文 + 100000 字建全文索引」，会话级 `TmpDocIndex`（500 字分块 FTS5）+ 跨会话 `ResearchStore`，入口有大小/类型/符号链接/零字节过滤（`Utils\AttachmentIngest.swift:50-81`），且失败会**显式告诉用户**（`AttachmentProcessor.swift:123-128`）。

#### 修复方案

**M0-C1 附件落盘迁进工作区**

`ApiChat.cs:105` 改为 `<userRoot>\files\attachments\<convId>\<attId><ext>`。
- 好处：`/api/v1/files/download?path=attachments/<convId>/...` **直接可用**，不需要新增下载端点也不需要新建白名单。
- 兼容：旧路径 `attachments\<convId>\` 保留读取能力（读时两个位置都探），存量附件不丢。
- 安全：`files/download` 已有 `WorkspaceScope.Resolve` 越界防护，沿用。

**M0-C2 补齐附件 API**

| 端点 | 方法 | 说明 |
|---|---|---|
| `/api/v1/conversations/{id}/attachments` | GET | 列表：id / fileName / size / mime / extractStatus / chars / createdAt |
| `/api/v1/attachments/{id}/download` | GET | 下载（带 `Content-Disposition` + 正确的 MIME） |
| `/api/v1/attachments/{id}` | DELETE | 删除（同时删文件与索引） |

**M0-C3 前端入口**

`web\src\views\Chat.vue`：附件渲染改为可点击的下载链接 + 悬停显示大小与类型；上传区补**类型/大小提示**与**失败可见提示**（「N 个附件添加失败：…」，照搬 YaoGuang `AttachmentProcessor.failureMessage`）。

**M2 附件与多模态闭环（M0 只做「能取回」，M2 做「能理解」）**

| 能力 | 实现 | 依赖 |
|---|---|---|
| 图片双轨 | 图片以 `image_url` 进多模态消息；同时 OCR 出文本供无视觉模型使用 | Windows.Media.Ocr 或 PaddleOCR |
| 图片归一化 | tiff/heic/heif → PNG **并改扩展名**（照搬 `AttachmentIngest.swift:180-194`）；否则声明 `image/png` 却塞 TIFF 字节，视觉模型收到坏图 | — |
| 降采样 | 最长边 1568px（照搬 `AttachmentProcessor.swift:79`），控制 data URI 体积 | — |
| 多格式文本抽取 | PDF（PdfPig/PDFsharp）、OOXML（docx/xlsx/pptx 解包 stripTags）、旧 Office | 新增 NuGet |
| 双层索引 | 会话级切片索引（500 字/片，会话结束清理）+ 跨会话研究库 FTS5 | 复用 `SqliteStores` 的 FTS5 |
| 附件检索工具 | `search_attachments(query)` —— 让 Agent 能**按内容**找附件，而不只是按文件名 | — |

> 验收口径（M0）：
> - 上传 xlsx → GET 列表返回该附件 → GET 下载返回**字节完全一致**（SHA256 比对）
> - 越权路径 `path=../../system.db` 被 `WorkspaceScope` 拒绝
> - 旧路径存量附件仍可下载
> - 前端能点击下载；上传失败有可见提示
>
> 验收口径（M2）：
> - 上传 PNG 图片，非视觉模型也能从 `ExtractedText` 拿到 OCR 文本
> - 上传 PDF/DOCX，Agent 能用 `search_attachments` 命中正文内容

---

## 第二部分：搜索套件升级（M1）

### 2.1 现状与差距

| 维度 | YGServer 现状（`Infrastructure\WebTools.cs`） | YaoGuang（`Tools\WebSearchTool.swift`） | 差距 |
|---|---|---|---|
| Provider | tavily / serpapi / searxng，**无配置即失败**（`:102`） | 上述 3 个 + **免费 Bing HTML 抓取**（`:123-191`） | 缺零配置路径 |
| Tavily 鉴权 | body 传 `api_key`（`:130`） | `Authorization: Bearer`（`:258`） | 可用但非标准 |
| Tavily 参数 | `max_results=8`, `include_answer=false` | `search_depth=basic`, `max_results=10`, `include_answer=true`, `include_raw_content=false` | 缺深度控制 |
| 多 Key | `NextKey` 轮询（`:118-122`），无失败隔离 | `SearchKeyRotator` 轮换 + `cycleLimit`；**401/403/429 才换下一把**（`TavilyService.swift:72-90`） | 缺故障转移 |
| Provider 降级 | 无 | 主工具无，但 `TavilyService` 有 | 缺降级链 |
| 结果格式 | `- {title}\n  {url}\n  {snippet≤800}` | 编号 + 域名 + 完整 URL + 摘要 ≤180（`:379-399`） | 无编号 → 无法 `[N]` 引用 |
| 编码嗅探 | 无 | `decodeHTML` 支持 UTF-8/GBK/GB2312/GB18030/Big5/Latin1（`FetchPageTool.swift:94-138`） | **中文站大面积乱码** |
| 错误文案 | `"搜索失败：" + e.Message` | 401 专用文案、429 限流提示 | 无诊断价值（实跑报「The operation was canceled.」） |
| 结果沉淀 | 无 | ≥3 条自动进临时索引；会话开研究库则进跨会话 FTS5（`:101-111`） | 无 |
| 预算口径 | 供应商错误与空结果**同样计费** | 供应商错误不计费、空结果计费（`:96-98`） | 口径错 |

### 2.2 方案

**M1-1 零配置 provider（免费路径）** —— 最高性价比

新增 `provider = "free"`：抓取 `https://www.bing.com/search?q=&setlang=zh-CN`，正则解析 `<li class="b_algo">` / `<h2><a href>` / `<div class="b_caption"><p>`。
- UA 必须伪装浏览器（`WebSearchTool.swift:137-138` 用 Chrome 126 UA + `Accept-Language: zh-CN`）；YGServer 用 HttpClient，诚实 UA 会被部分站点拒。
- `Provider == "none"` 时的行为从「失败」改为「自动落到 free 路径」，并在前端提示「当前使用免费搜索，建议管理员配置 Tavily 提升质量」。
- 免费路径**不消耗**用户配的 Tavily 配额。

**M1-2 Tavily 深度化**

- 改 `Authorization: Bearer {key}`（保留 body `api_key` 兼容旧配置）。
- 参数：`search_depth`（`basic`/`advanced`，默认 `basic`）、`max_results`（默认 10）、`include_raw_content`（默认 false）、`include_answer`（**默认 false**）。
- **`include_answer` 默认关闭的理由**（照搬 YaoGuang `:301-303` 注释）：Tavily 的 AI 摘要是英文二次生成，会改写数字与实体名（48 亿 → $48B、中核 → Zhonghe）。仅在管理端显式开启后附加在结果**末尾**并标注「仅供参考，勿直接引用」。
- `include_raw_content=true` 时，正文进临时索引（不进上下文，避免爆预算）。

**M1-3 多 Key 轮换 + 逐 Key 故障转移**

`SearchSettings.ApiKeys` 扩为 `[{key, baseUrl, cycleLimit, used}]`。
- 轮换：`cycleLimit` 用满 → 换下一把；用量计数持久化到 `system.db`（崩溃不丢）。
- 故障转移：**仅 401/403/429 换下一把**，其他 HTTP 错误直接抛（换把也解决不了）。
- 全部 Key 失败 → 错误文案列出每把 Key 的失败原因（401 过期 / 429 限流 / 网络错误），让管理员能直接判断。

**M1-4 Provider 自动降级链**

`provider` 支持有序列表 `["tavily", "free"]`：逐个尝试，首个成功即返回；全失败则返回**每家的失败原因**。这解决「配了 Tavily 但它 429 了 → 整轮检索作废」的问题。

**M1-5 编码嗅探 + 结果格式统一**

- 新增 `TextDecoder.Decode(bytes, contentType)`：Content-Type charset → `<meta charset>` → UTF-8 → GBK/GB2312/GB18030 → Big5 → Latin1 逐级试。
- 结果统一为：
  ```
  1. **标题** · `域名`
     URL: https://...
     摘要（≤180 字符）
  ```
  编号支撑 `[N]` 式引用；提示词里规定引用格式为 `[N] 来源域名`。

**M1-6 诊断性错误文案**

把「The operation was canceled.」这类无信息文案换成可定位的原因：
- DNS 解析失败 → 「域名解析失败：{host}」（区分内网被拒 vs 公网不可达）
- 连接超时 → 「连接超时（{n}s）：{host}」
- TLS 失败 → 「TLS 握手失败：{reason}」
- HTTP 4xx/5xx → 「HTTP {status}：{provider} 返回错误」
- 空结果 → 「没有搜索结果（已计入检索次数）」

**M1-7 结果沉淀**

- 搜索结果 ≥3 条 → 写入会话临时索引（来源名「搜索：{query}」）。
- 会话开启「研究知识库」开关 → ≥1 条即写入跨会话 FTS5 研究库（照搬 `WebSearchTool.swift:73-75, 115`）。
- 复用于 M2 的 `search_attachments` / `search_materials` 统一检索通道。

**M1-8 预算口径修正**

- 供应商错误（超时、401、5xx）**不计费**；正常空结果**计费**。
- 修正 `Reliability.cs:170` `RecordSearch`：当前无论成功失败都在 `RunSearch` 成功后调用，需在 `WebTools.cs:110-112` 的 catch 分支区分。

**M1-9 baseURL 凭证明文防护**

`SearchSettings.BaseUrl` 自定义时，必须是 https 或 loopback，否则拒绝（照搬 `WebSearchTool.swift:199-201/251-253/339-341` 三处同款）。YGServer 的 `SsrfGuard` 已做私网拦截，但**明文 http 外发密钥**是另一条规则，需单独加。

> 验收口径：
> - 未配置任何 provider → `web_search` 返回免费搜索结果（不再报「管理员尚未配置搜索服务」）
> - 配置 Tavily 且 key 有效 → 返回编号格式结果，含域名与完整 URL；`include_answer` 默认不出现
> - 配置 2 把 key，第一把返回 429 → 自动用第二把成功，事件流里有明确的 provider 切换记录
> - 全部 key 401 → 错误文案逐条列出「Key 1：401 过期；Key 2：401 过期」
> - 抓取一个 GB2312 编码的中文页面 → 正文中文不乱码
> - provider 设为 `["tavily","free"]` 且 Tavily 500 → 自动降级到 free 并成功
> - 自定义 `baseUrl=http://evil.example.com` → 拒绝并提示「必须 https 或本机 loopback」
> - 搜索命中 5 条 → 会话临时索引可检索到

---

## 第三部分：规范 / 技能 / Soul 三库体系（M3）

> 这是「完整的 Agent 功能」的核心。YaoGuang 的规范体系**不是几篇 Markdown**，而是一套带编号语义、产物类型矩阵、成品绑定、机器校验项的四层结构：
> **元方法（做法） → 规范（结果要求，N/X/F/E/D 五维） → 组合（成品类型 = 方法序列 + 规范集合） → 模板与校验脚本**。

### 3.1 现状差距

| 能力 | YGServer 现状 | YaoGuang | 差距 |
|---|---|---|---|
| 技能库 | `resources\skills\company-one-pager\SKILL.md` **1 条**（575B） | 42 元方法（v3 母版 139） | 数量级差距 |
| 规范库 | `resources\standards\N-01.md` **1 条**（419B） | 25 规范 / 5 子库 / 43 条（v3） | 同上 |
| 编号语义 | 无（id = 文件名） | `N/X/F/E/D` × 编号 + 子库 | 缺 |
| 组合层 | 无 | 9 组合（成品类型 → 方法序列 + 规范集合） | 缺 |
| Soul 库 | 无（`AgentDefinition.Soul` 是纯字符串） | 9 内置 + 11 可选，正交轴 + 互斥组 | 缺 |
| 规范检索 | **无** —— `read_standard` 只能按已知 id 整版读 | `read_standard(standard_query)` 查摘要 | **模型在 25+ 条规范里无法定位** |
| 技能分页 | 无 —— `read_skill` 返回全文，巨型技能一次塞爆上下文 | `read_skill(name, offset, limit≤2000)` | 缺 |
| 机器校验项 | 无 | 规范内含可解析校验项（`pdf.pages = 1`） | 缺 |
| 管理端 | 无技能/规范/Soul/组合页 | 有（技能库 / 规范库 / 性格库 / 组合库） | 缺 |
| 元规范 | 无 | N-90 子Agent组装 / N-91 Skill编写 / N-92 规范编写 | 缺 |

**致命的一条**：`Kernel\SubAgents.cs:118-122` 的 `read_standard` 只有 `standard_id` 参数。规范库一旦超过 5 条，模型就只能靠猜 id 或靠提示词里的绑定摘要硬猜——**「规范再全也用不上」**。这正是 YaoGuang 治理文档里「装了但用不了」的同类问题。

### 3.2 编号语义决策（必须先定，晚改代价高）

**决策：采用「全局五维裸编号 + 组合层用 `C-xx`」，并保留 `applies` 多值语义。**

- 五维前缀：`N` 内容 / `X` 表达 / `F` 格式 / `E` 证据 / `D` 交付 —— 每维一个「子库」，子库自带一句面向用户的提问（YaoGuang：`N`=「改了它，说的东西会变吗？」、`E`=「改了它，可信度会变吗？」）。
- **不复刻 YaoGuang 的 id 冲突问题**：YaoGuang 的 `F-06` 在 v3 母版是「行程图格式规范」、在运行时 seed 是「单页投资摘要固定格式」；`F-07` 同样冲突。其处理是把冲突 id 硬退役（`retiredStandardIDs`）。YGServer 采用**带域前缀 id**（`PPT.F-07`、`ONEPAGER.F-06`）从根上避免。
- `applies` 保留 v3 的**多值语义**（逗号分隔，如 `E-01.applies = "一页纸投资汇报、高端汇报材料"`），不采用运行时 seed 的退化语义（= 规范自身名）。
- 元方法编号：`G` 获取 / `R` 阅读 / `A` 分析 / `W` 生成 / `Q` 检查 / `B` 辅助 / `Z` 专业。

### 3.3 目录结构（新增）

```
resources/
  catalog.json                    ← 子库定义 + 编号登记表 + 重定向/退役表 + 种子版本号
  sublibraries/{N,X,F,E,D}.md     ← 每个子库一句用户提问 + 归属说明
  standards/{N,X,F,E,D}/<id>.md   ← 规范正文 + frontmatter
  skills/{G,R,A,W,Q,B,Z}/<id>.md  ← 元方法正文 + frontmatter
  combinations/*.json             ← 成品类型 = 方法序列 + 规范集合 + 触发词
  souls/souls.json                ← 正交轴 + 摘要 + 互斥组
  templates/<成品类型>/            ← 模板 + 页型说明 + 制作指南 + 校验脚本
  meta-standards/{N-90,N-91,N-92}.md
```

**frontmatter 解析器必须升级**：`Infrastructure\FileResources.cs` 当前只支持扁平 `key: value`，不支持数组与嵌套。需支持标量 / 行内数组 / 块数组 / 一层嵌套对象。

> ⚠️ **YaoGuang 踩过的坑（v2.5.11）**：12 条技能正文被 YAML frontmatter 污染，注入摘要变成 `name: ppt-generator description: …`，`read_skill` 首屏全是元数据，FTS 把 `name:` 当内容检索。**解析必须「先判定再剥离」**，且注入、读取、FTS、导出四个入口用同一个清洗函数。

### 3.4 内容迁移范围

**只迁 YaoGuang 运行时 seed 的 42 元方法 / 25 规范 / 9 组合，不迁 v3 母版的 139/43/17。**
理由：运行时 seed 已被 YaoGuang v2.6.0 验证跑通；v3 是未裁剪母版，一次全量迁移会把 YaoGuang 自己审计出的「13 条 31–44 字一句话片段 + 6 条 4500–27000 字巨兽」也一起搬过来。

另外：
- **大师系列 57 条不迁入技能库**。YaoGuang 审计判定它们「是视角资源不是技能」（6–8K 字人格模板、约 45 万字、默认禁用），应与 `optional_souls.json` 同机制另置。
- **元规范 N-90/N-91/N-92 优先迁**（它们规定「怎么写规范/技能/组装 Agent」）。不先迁这三条，内容迁进来就会复制 YaoGuang 自己审计出的「命名漂移/内容漂移」问题。
- 规范正文**必须保留「机器校验项」段**（`规范条款.md:40-44`）：

  ```markdown
  ## 六、机器校验项
  验收只检查本节列出的项，改这里即改验收标准。
  pdf.pages = 1
  pdf.size = A4
  pdf.required = 七、风险与应对
  ```

  这是「校验标准是数据、可被解析执行」的关键，**不能手工改写成散文**。

### 3.5 工具契约升级

| 工具 | 现状 | 目标 |
|---|---|---|
| `read_skill` | `name` 必填，返回全文无分页（`SubAgents.cs:105-116`） | 增加 `offset` / `limit`（≤2000）；支持按编号（`G-01`）与名称解析；返回时标注总长度与「下一页 offset=」 |
| `read_standard` | 只有 `standard_id`，逗号分隔，无检索（`SubAgents.cs:118-130`） | 增加 `standard_query`（查摘要，留空列全部）+ `offset`/`limit`（≤8000）；整版读取时附「本规范引用了哪些模板文件」 |
| `query_combination` | 无 | 新增：查成品类型 → 方法序列 + 规范编号 + 触发词 |
| `read_sublibrary` | 无 | 新增：读子库提问文案（用户想知道「哪类规范管这件事」时用） |
| 技能/规范互附 | 相互独立 ✅ | 保持独立（YaoGuang v2.6.0 R8：两个协议挤进同一工具会导致提示/schema/运行时互相矛盾） |

### 3.6 提示词装配（`Kernel\Prompt.cs`）

YGServer 现有 8 段 → 对齐 YaoGuang 18 段，**分两批**（避免一次改完无法归因）：

**第一批（提示词骨架，M3 内）**
1. 基础协作契约（`resources\prompts\foundation.md`）✅ 已有
2. 规范使用 ✅ 已有（补「规范要求不授予工具权限」句式已有）
3. 子 Agent 生成规范 ✅ 已有
4. **资源编写规范** ❌ 新增（引用 N-90/91/92 摘要）
5. **AGENTS.md 行为规则** ❌ 新增（每用户工作区一份，可编辑）
6. Soul ⚠️ 改为分组块：`【性格·驱动】/【性格·风格】/【性格·风险】/【性格·自由】`
7. 会话附加条件 ✅ 已有（保持「优先级最高」）
8. 技能摘要 ✅ 已有
9. **绑定规范摘要** ⚠️ 格式补维度前缀：`- [N] N-01 名称｜摘要`
10. **组合调度** ❌ 新增（有 `query_combination` 时）
11. **技能描述** ❌ 新增（与技能摘要分离：摘要是「做什么」，描述是「怎么用/边界」）
12. 子 Agent 名册指引 ⚠️ 细化（附各子 Agent 的方法与成品）
13. capability.guidance ✅ 已有
14. **Markdown 格式要求** ❌ 新增（成品用 Markdown 时强制结构）
15. `[done]` ✅ 已有

**易变尾部补**：
- **本地研究资料**（≤6 条，每条 ≤400 字符）❌ 新增 —— 优先于联网结果
- 检索命中技能摘要 ✅ 已有
- 相关子 Agent ✅ 已有
- 时间快照 ✅ 已有
- **能力路由提示** ❌ 新增（当前轮哪些能力不可用）

**第二批（预算与截断，M4 内）**

### 3.7 Soul 体系

- 结构：`{ id, name, axis(drive|style|risk|free), summary, content, source(builtin|user|agent|evolution), enabled }`
- **同轴互斥**在**保存期**（管理端）挡住，前端拦截 + 后端校验双保险。
- 注入改分组块，并写明同轴冲突时以哪条为准。
- **判据（照搬 YaoGuang）**：能被检索命中后按需注入 = 技能；每轮都必须生效、无法靠检索触发 = Soul。
- 迁移 YaoGuang 9 条内置 Soul + 11 条可选包（`optional_souls.json`）。

**YaoGuang 踩过的坑（务必避免）**：Soul 注入是平铺列表、无冲突裁决规则；「驱动·成就型」与「风险·数据依赖」各自被 16/25 个 Agent 同时引用 → **15/25 个 Agent 自相矛盾**。YGServer 现在的 `AgentDefinition.Soul` 是单个自由文本字符串，没有互斥概念，**这正是要治理的对象**。

### 3.8 管理端

新增 4 个页面（复用现有 `web\src\components\Crud.vue` + Vue 3 现有模式）：
- `AdminSkills.vue`（元方法池，按子库/分类过滤，正文编辑器）
- `AdminStandards.vue`（按五维分组，`applies` 多值编辑，机器校验项编辑器）
- `AdminSouls.vue`（正交轴选择 + 同轴互斥提示）
- `AdminCombinations.vue`（成品类型 → 方法序列 + 规范集合 + 触发词）

Agent 编辑器（`AdminAgents.vue`）改造：
- 技能池多选（带分类/子库/关键词过滤）
- 绑定规范多选（按子库分组 + `applies` 提示）
- Soul 多选（**同轴互斥前端即时提示**）
- 组合（成品类型）多选

### 3.9 产出物校验器（对标 `validate_deck.py`）

新增 `Infrastructure\ArtifactValidator.cs`，检查项：
- **结构**：文件可打开、非空、格式可解析（**PDF/DOCX 不靠扩展名判断**）
- **页数/尺寸**：PDF 页数、页面尺寸（A4 判定）、PPTX 画布比例 16:9 ±0.005
- **残留**：占位符正则 `【[^】]+】` / `\{\{[^}]+\}\}` / `待填` / `演示…` / `示例构成`
- **可编辑性**：PPTX 原生图表数 ≤ 嵌入工作簿数

**校验项数据化**：从规范条目的「机器校验项」段解析（`pdf.pages = 1` / `pdf.size = A4` / `pdf.required = 七、风险与应对`），**不硬编码在代码里** —— 规范条款.md:41 明确「改这里即改验收标准」。

输出 JSON 报告 `{file, sha256, mode, objects[], findings[], passed, limits[]}`，并**显式声明能力边界**（照搬 YaoGuang 的 limits 措辞）：「不证明文字适配、算术正确、缓存一致性、证据完整性或目标应用渲染效果」。

> 验收口径：
> - 25 条规范全部可被 `read_standard(standard_query="证据")` 检索到并整版读出
> - 一条 8000+ 字的技能用 `read_skill` 分页读完，无单次爆上下文
> - 修改某规范的「机器校验项」段 → 校验器的判定随之改变（**证明校验项是数据**）
> - Soul 保存时选了两个同轴 soul → 前端与后端都拒绝
> - 校验器对含占位符的 PDF 报 `passed:false`，且报告里列出 `limits` 声明

---

## 第四部分：Agent 运行框架复刻（M4）

### 4.1 现状对照（YGServer 已有 vs YaoGuang）

| 能力 | YGServer 现状 | YaoGuang | 动作 |
|---|---|---|---|
| 提示词三段式 | ✅ `Prompt.cs:37-95`（system 稳定前缀 / volatile / memory） | 同款 | 扩段 |
| 上下文预算 | ⚠️ `Context.cs:8-10` 仅 3 个常量 | `maxInputTokens 24000` / `maxSystemTokens 8000` / `chunkTargetRatio 0.65` / `safetyMargin` / `workingReserve 16000` | 补 |
| 历史压缩 | ⚠️ `GroupTurns` 逐轮丢弃最旧轮 | **对齐 `turnQuantum=5` 网格边界**（避免每轮顶掉一轮、摘要逐轮变化、缓存永远失效） | 补 |
| system 消息截断 | ❌ 无 | `fitSystemMessages` 按优先级（会话附加条件/行为规则/Soul/性格=0 … 记忆/画像=3 最先压） | 新增 |
| 工具结果限长 | ✅ `Context.cs:103-112` | 同款（read_standard 8500 / read_local_file 16500 / web_search 1200 / fetch 1800 / 默认 2500） | 保持 |
| 压缩保险丝 | ⚠️ 阈值 30000 / keepRecent 2 / keepChars 240 | 40000 / 4 / 500 | 标定 |
| 运行中恢复 | ✅ `RecoveryView`（`Context.cs:132-154`） | 同款，**最多恢复 8 次** | 补次数上限 |
| 循环检测 | ⚠️ 精确匹配（M0-A2 补语义层） | 同款 + 三道闸 | M0 做 |
| 检索闸门 | ✅ `SearchTrafficGuard`（只管 web） | 覆盖面更广 | M0 做 |
| 传输熔断 | ✅ `Reliability.cs:35-75`（三步：DisableThinking→Fallback→GiveUp） | 同款 | 保持 |
| 收尾 wrap | ✅ `AgentRunner.cs:171-185`（4 轮） | 4 轮 + 12 次交付工具 + 10 分钟期限 + **轮次只计真正写入的轮** | 补记账 |
| 运行级 token 硬顶 | ✅ `AgentRunner.cs:222`（仅非交互） | 同款（默认 2,000,000） | 保持 |
| 完成门 | ❌ 无 | `CompletionGate`（影子模式，独立模型逐条核对验收标准） | 新增（M5） |
| 任务树共享预算 | ❌ 仅单值 TokenBudget | `TaskTreeBudget`（文件锁 + 快照 + fail-closed） | 新增（M5） |
| 记忆引擎 | ❌ 无 | `MemoryEngine` 三层（MEMORY.md / USER.md / daily） | 新增（M5） |
| 工具权限六分类 | ⚠️ `ToolCategory` 5 类，**无 allow/confirm/deny 三档** | 6 类 × 3 档，**未分类默认 confirm** | 补 |
| 按需工具 | ❌ 无 | `search_tools`/`load_tools`/`invoke_tool`，schema 23.4K→4.8K | 补（M4） |
| 工具幻觉防护 | ❌ 无 | `tool_not_enabled` / `tool_not_found` + 列可用清单 | 补（M4） |
| 工具排序保前缀缓存 | ✅ `AgentRunner.cs:105` 已按 name 排序 | 同款 | 保持 |
| 上下文缓存命中观测 | ❌ 无 | `TokenMeterLog` 缓存命中率（CHANGELOG 命中 37 次的**头号主题**） | 补 |

### 4.2 M4 工作项

**M4-1 上下文预算器补全**（`Kernel\Context.cs`）
- 引入 `maxInputTokens`（钳 4000–2,000,000）、`maxSystemTokens`（8000）、`summaryTokens`（1500）、`chunkTargetRatio`（0.65）、`turnQuantum`（5）、`softCap`（32000）、`safetyMargin = min(512, max(32, limit/20))`、`workingReserve`（16000）。
- 实际预算 = `max(基线, schema + 必要消息 + workingReserve + safetyMargin)` 再钳到设置上限 —— **历史不能增加日常额度**。
- `fitSystemMessages`：按优先级截断 system 段（会话附加条件/行为规则/Soul/性格 = 0；记忆/画像 = 3 最先压）。
- 历史压缩对齐 `turnQuantum=5` 网格边界。
- **验收口径**：构造 40 轮长历史，断言（a）请求 token 不超预算；（b）连续两次请求的 system 前缀**逐字节相同**；（c）system 段被截断时，压缩掉的是优先级 3 的记忆段而不是优先级 0 的行为规则。

**M4-2 工具权限六分类 + 三档**
- `ToolCategory` 扩为 6 类：现有 5 类 + `ExternalCommunication` + `SystemControl`。
- 引入三档 `allow / confirm / deny`；**未在分类表中的新工具默认落到 `systemControl`（= 需确认）** —— 安全默认（照搬 `ToolAuthorizationService.swift:235-248`）。
- 确认框的**参数字段脱敏**：key/token/password/secret/auth 字段值替换为 `<已隐藏>`；JSON 排序输出；超 1200 字符截断时**显式提示**「已省略 N 字符 · 参数 SHA256 前12位」（照搬 `:250-262`）—— 静默截断会让用户误以为已审阅全部参数。
- **验收口径**：新增一个未登记的工具 → 默认需确认；确认框里不含明文密钥；截断时提示含省略字符数与摘要哈希。

**M4-3 按需工具模式（mounted）**
- 新增 `search_tools` / `load_tools` / `invoke_tool` 三个**运行局部实例**（不注册进工具表、不进 `enabledToolIDs`）。
- 固定 10 个核心工具直调；扩展能力按需 `load_tools`。
- 约束：`maxContractEstimate 4000` / `maxBatchEstimate 8000` / `maxBatchRefs 3`（照搬 `ToolCatalogTools.swift:24-28`）。
- **模型不回传契约哈希**，服务端内部记 `toolRef → advertisedVersion`。
- 附「全量能力清单」避免模型误以为只有 10 种能力（YaoGuang v2.7.0 做法）。
- **验收口径**：37 工具的 Agent，初始 schema token 明显低于现状全量；`search_tools` 找到某工具 → `load_tools` 加载 → `invoke_tool` 执行，三步闭环；同一批 load 的工具**不能立即 invoke**（照搬 FR-03）。

**M4-4 工具幻觉防护**
- `AgentRunner` 执行前校验工具名：本轮已发送 → 放行；注册但未启用 → `errorCode: tool_not_enabled` + 列出可用工具前 24 个；不存在 → `tool_not_found` + 可用清单。
- **验收口径**：模型编造一个不存在的工具名 → 首次报错就带可用清单，模型下一轮自纠成功。

**M4-5 收尾轮次记账**
- 现 `AgentRunner.cs:171-185` 的 wrap 4 轮计的是「轮数」；YaoGuang v2.6.23 改为**只计真正执行了非读交付工具的轮**（自检读/拒读/闸门拒/重复拦不消耗交付预算）。
- **「中断本身不定罪」**：交付物已落盘 + 最终验收零问题 + 无失败交付工具 → 按「已通过最终检查」如实收场。
- **验收口径**：一个只做读取检查的收尾流程不消耗交付预算；写文件失败时如实报错而不报成功。

**M4-6 缓存前缀稳定与命中率观测**
- 观察项：system 前缀哈希、工具表哈希、缓存命中标记 → 写入 `HarnessMetrics`（复用现有 `UsageRecord` 聚合）。
- **验收口径**：连续 10 轮对话的 system 前缀哈希不变；命中率可从管理端查到。

---

## 第五部分：记忆引擎与证据协议（M5）

### 5.1 记忆引擎（`Kernel\Memory.cs`）

三层真相源（Markdown）+ 可重建索引（FTS5）：
- `MEMORY.md` —— 业务准则 / 研究方法 / 交付标准；**≤12 条、≤28 字/条、总 ≤800 字符**
- `USER.md` —— 5 段画像（身份 / 沟通偏好 / 厌恶项 / 工作习惯 / 知识偏好）
- `daily/YYYY-MM-DD.md` —— 每日日志

`CoreMemoryPolicy.isAbstract()` 拒绝把事件数据写进核心记忆：日期 / 金额 / 百分比 / URL / 路径 / UUID / 「已完成」等事件动词。
- **只「已审核的新格式」才注入画像**。

工具：`memory_search`（跨会话 FTS5 全文检索）、`memory_usage`（读取/更新记忆）。

> 验收口径：写入一条含金额与日期的记忆 → 被 `CoreMemoryPolicy` 拒绝并给出原因；核心记忆超 12 条时给出可诊断的拒绝而非静默截断。

### 5.2 证据与验收状态分离

**问题**：现有 `RunStatus` 把「执行成功」和「交付被验收通过」混在一起。YaoGuang FR-07 要求二者正交。

- `RunOutcome` 增加：
  - `acceptanceStatus`：`not_requested` / `pending` / `passed` / `failed` / `unknown`
  - `completionLevel`：`complete` / `partial` / `undetermined`
- 验证三层：
  1. **确定性检查**：文件存在 / 非空 / 哈希 / 格式可解析（**PDF/DOCX 不靠扩展名判断**）/ 结构字段
  2. **引用检查**：证据 ID 可解析、快照存在、锚点匹配
  3. 可选语义验证（只读工具面）
- 修复循环**最多 1 次**；修复致哈希变化 → 旧的「通过」记录失效。
- 预算耗尽**不强制修复**。
- 结论记录含 `verificationStatus`（supported / inference / unverified）+ `evidenceIds` + `limitations`；仅有搜索摘要时标 `search_excerpt`，**不能算全文核验**。

**验收口径**：交付一个格式合法但内容为空的 PDF → `acceptanceStatus=failed` 而非 `passed`；修复后哈希变化 → 旧通过记录自动失效。

### 5.3 完成门（影子模式）

带 `acceptanceCriteria` 时，用独立模型逐条核对验收标准，**只记录不干预**（影子模式）。
- 积累约 2 周数据 + 人工抽检误报率后，才考虑允许驳回一次。
- 主对话暂不接入。

### 5.4 任务树共享预算

- 新增持久化 `budgetScopeID`（**不用会话 ID 作通用预算身份**）。
- 账本持久化：用户上限 / 收尾保留额 / 已结算 / 在途预留 / 未知消耗 / 事件序号。
- 请求发出前**原子预留**（估算输入 + 最大输出）；usage 缺失保留「估算/未知」标记，**不能视作零**。
- 崩溃后**在途请求转待核对预留，不直接释放**。
- 默认收尾保留总额 **10%**；**80% 提醒一次、90% 停止新增自主子任务**。

---

## 第六部分：可加功能清单与优先级（28 项）

> 工作量单位：**人日**（含实现 + 自测 + 回归）。难度：低 / 中 / 高。
> 「来源」列标 `YG` = YaoGuang 原版出处。

| # | 功能 | 优先级 | 来源 | 工作量 | 难度 | 依赖 | 验收口径 |
|---|---|---|---|---|---|---|---|
| **1** | 资料检索返回命中偏移 + 上下文窗口 | **P0** | YG `ResearchStore` / `AttachmentProcessor` | 0.5 | 低 | 无 | `search_materials` 每条命中含 `offset=`；子 Agent `read_material` ≤3 次 |
| **2** | `read_material` 增加 `query` 定位参数 | **P0** | YG `tmp_doc_search` | 0.5 | 低 | #1 | 给 query 直接返回命中窗口，无需 offset |
| **3** | 语义级死循环检测（同资源异参遍历） | **P0** | YG `SubAgentGuards` | 1.0 | 中 | 无 | offset 遍历型第 4 次即触发；换词重搜第 2 次即触发 |
| **4** | 资料检索纳入检索流量闸（共享配额） | **P0** | YG `SearchTrafficGuard` | 0.5 | 中 | #1 | 搜索与读资料共用 Actions 计数，无法换通道绕过 |
| **5** | 子 Agent 空输出判定（`success:false`） | **P0** | YG `MemoryOutputSanitizer` | 0.5 | 低 | 无 | 父 Agent 不再收到「（子 Agent 无输出）」 |
| **6** | HTML→PDF 渲染器落地（Playwright + chrome-cli 兜底） | **P0** | YG `HTMLToPDFConverter` | 1.0 | 中 | 新增 NuGet + 浏览器分发 | 真实 PDF 产出；无渲染器时 doctor 报红 |
| **7** | `generate_document` 空输入防御 | **P0** | YG `:230-262` | 0.25 | 低 | #6 | 空内容 → Fail，不产出空文件 |
| **8** | `generate_document` `source_html` 多候选路径解析 | **P0** | YG `:195-226` | 0.5 | 低 | #6 | 4 种路径写法均命中 |
| **9** | 附件落盘迁入工作区 + 补 GET 列表/下载/DELETE | **P0** | 自研 | 0.75 | 低 | 无 | 下载字节 SHA256 一致；旧路径兼容 |
| **10** | 前端附件下载入口 + 失败可见提示 | **P0** | YG `AttachmentProcessor.failureMessage` | 0.25 | 低 | #9 | 可点击下载；失败有可见提示 |
| **11** | 零配置免费搜索 provider | **P1** | YG `WebSearchTool:123-191` | 0.5 | 中 | 无 | 未配置 provider 也能搜到结果 |
| **12** | Tavily 深度化（Bearer / depth / raw_content / answer 开关） | **P1** | YG `:247-294` | 0.5 | 低 | 无 | `include_answer` 默认不出现；`search_depth` 可配 |
| **13** | 多 Key 轮换 + 逐 Key 故障转移（401/403/429） | **P1** | YG `TavilyService:72-90` | 0.5 | 中 | #12 | 第一把 429 → 自动用第二把成功 |
| **14** | Provider 自动降级链 | **P1** | YG `TavilyService` | 0.25 | 低 | #13 | Tavily 500 → 自动降级 free 并成功 |
| **15** | 编码嗅探（GBK/GB2312/Big5/Latin1） | **P1** | YG `FetchPageTool:94-138` | 0.5 | 中 | 无 | GB2312 中文页不乱码 |
| **16** | 结果格式统一（编号 + 域名 + 完整 URL） | **P1** | YG `:379-399` | 0.25 | 低 | #11 | 输出可被 `[N]` 引用 |
| **17** | 诊断性错误文案 | **P1** | YG `:283-285` | 0.25 | 低 | 无 | 「The operation was canceled.」消失，改为可定位原因 |
| **18** | 搜索结果沉淀（临时索引 + 跨会话研究库） | **P1** | YG `:101-111` | 0.5 | 中 | 需 FTS 扩展 | ≥3 条自动索引，可检索 |
| **19** | 预算口径修正（供应商错误不计费） | **P1** | YG `:96-98` | 0.25 | 低 | #17 | 超时/401 不消耗检索次数 |
| **20** | 规范三库体系（编号 / 子库 / 组合 / Soul） | **P1** | YG `Resources/` + 4 篇治理文档 | 5.0 | 高 | M0 完成 | 25 规范可检索可整版读；9 组合可查 |
| **21** | `read_standard(standard_query)` 检索入口 | **P1** | YG `ReadStandardTool` | 0.5 | 低 | #20 | 25 条规范全部可被检索定位 |
| **22** | `read_skill` 分页 + 按编号解析 | **P1** | YG `ReadSkillTool` | 0.5 | 低 | #20 | 8000+ 字技能可分页读完 |
| **23** | 产出物校验器 + 校验项数据化 | **P1** | YG `validate_deck.py` | 1.0 | 中 | #20 | 改规范的「机器校验项」→ 判定随之改变 |
| **24** | 管理端四页（技能/规范/Soul/组合）+ Agent 编辑器 | **P1** | YG 资源库 UI | 2.0 | 中 | #20 | 资源可增删改查；Soul 同轴互斥被拦 |
| **25** | 提示词装配扩段（8 → 15 段） | **P2** | YG `AgentPromptBuilder` | 1.5 | 中 | #20 | 提示词分段与 YaoGuang 对齐（逐段可断言） |
| **26** | 上下文预算器补全 + system 优先级截断 | **P2** | YG `ContextBudgeter` | 1.5 | 中 | 无 | 请求不超预算；system 前缀逐字节稳定 |
| **27** | 按需工具模式（search/load/invoke） | **P2** | YG v2.7.0 | 2.0 | 高 | 无 | schema token 显著下降；三步闭环可用 |
| **28** | 记忆引擎（三层 + CoreMemoryPolicy） | **P2** | YG `MemoryEngine` | 2.5 | 中 | 需 FTS 扩展 | 事件型记忆被拒；≤12 条上限生效 |

**补充项**（不单列批次，视 M5 窗口插入）：

| 功能 | 优先级 | 来源 | 工作量 | 验收口径 |
|---|---|---|---|---|
| 工具权限六分类 + 三档 + 确认框脱敏 | P2 | YG `ToolAuthorizationService` | 1.5 | 未分类工具默认 confirm；确认框无明文密钥 |
| 工具幻觉防护（`tool_not_found` + 可用清单） | P2 | YG `ToolRegistry:352-378` | 0.5 | 首错自纠成功 |
| 收尾轮次记账 + 「中断不定罪」 | P2 | YG v2.6.23 | 0.5 | 只读收尾不消耗交付预算 |
| 缓存前缀稳定 + 命中率观测 | P2 | YG（CHANGELOG 头号主题，37 次） | 1.0 | 10 轮前缀哈希不变；命中率可查 |
| 证据/验收状态分离（`acceptanceStatus`） | P2 | YG FR-07 | 1.5 | 空内容 PDF → `acceptanceStatus=failed` |
| 完成门（影子模式） | P3 | YG `CompletionGate` | 1.5 | 只记录不干预 |
| 任务树共享预算 | P3 | YG FR-06 | 2.0 | 在途预留崩溃不丢 |
| 附件多模态闭环（OCR / 降采样 / 双层索引） | P2 | YG `AttachmentProcessor` | 2.5 | 非视觉模型可读图片内容 |
| pptx 输出 | P2 | YG `OfficeDocumentWriter` | 1.0 | 产出可被 python-pptx 打开 |
| 能力体检（清单 parity / 重复正文 / 超长 / 权限档位） | P3 | YG v2.5.10 | 1.0 | 体检报告覆盖 7 类 |
| 工具批次受限并发 | P3 | YG FR-04 | 2.0 | 总并发 3；写/发送/shell 串行 |

---

## 第七部分：实施批次、发布与验收

### 7.1 批次与版本

| 批次 | 版本 | 内容 | 发布方式 |
|---|---|---|---|
| M0 | 0.2.0 | #1–#10 | `dotnet publish` → `make-manifest` → `YGServer.exe upgrade --from <stage>` |
| M1 | 0.2.1 | #11–#19 | 同上 |
| M2 | 0.2.2 | 附件多模态闭环 + pptx | 同上 |
| M3 | 0.3.0 | #20–#24（规范/技能/Soul 三库 + 校验器 + 管理端） | 同上；**含 resources 目录结构变更 → 需同步 `resources.manifest.json`** |
| M4 | 0.4.0 | #25–#27 + 工具治理补充项 | 同上 |
| M5 | 0.5.0 | 记忆引擎 + 证据/验收协议 + 完成门 | 同上 |

**发布纪律**（沿用已验证的链路）：
- `dotnet publish -o` 目标目录**不得包含工程源码目录**（否则 SDK 把发布目录排除出默认编译项 → CS5001）。
- 每批次：`dotnet test tests/YGServer.Tests -c Release` 全绿 → publish → `make-manifest` → `upgrade` → `doctor` → 重跑验收脚本。
- **不得**在生产目录外做递归写/删；删除一律走 `C:\Users\XV\.minimax\bin\mavis-trash.cmd`。
- 每批次同步 `readme.md`（版本节）与 `deploy.md`（变更记录 + 未验证项）。

### 7.2 回归测试清单（每批次必须全绿）

现有 86 项 + 新增：

| 批次 | 新增测试要点 |
|---|---|
| M0 | 死循环三条规则各一；子 Agent 空输出；PDF 空输入；`source_html` 四路径；附件下载 SHA256；越界路径拒绝；旧附件兼容 |
| M1 | 未配置 provider 走 free；Tavily 429 → 第二把；全 key 401 的错误文案；provider 降级链；GBK 解码；baseURL 明文拒绝；错误不计费 |
| M2 | OCR 双轨；图片扩展名与 MIME 一致；双层索引可检索；pptx 可解析 |
| M3 | 25 规范可检索；技能分页；校验项数据化（改规范 → 判定变）；Soul 同轴互斥；组合触发词最长匹配；frontmatter 剥离不污染 FTS |
| M4 | 预算不超限；system 前缀逐字节稳定；权限默认档位；确认框脱敏；按需工具三步闭环；同批 load 不可立即 invoke；工具幻觉首错自纠 |
| M5 | 核心记忆拒绝事件型数据；≤12 条上限；验收状态分离；修复后哈希变化失效 |

### 7.3 不做的事（明确排除，避免范围蔓延）

| 不做 | 理由 |
|---|---|
| **模型自动挡 / LLM 判挡 / 影子采样** | YaoGuang 自己已撤回（2.3.53 起移除入口）。撤回原因是「73 个零失败样本的统计门槛成本高、真实影子数据始终没收集起来」。若 YGServer 要做，用**静态两档映射**（按任务类型选经济/主力模型），跳过 LLM 判挡 |
| **E4 自主进化引擎（权重进化）** | E4/E5 在 YaoGuang 自身也未闭环（E5 验收 A5 历史保全缺口未关闭）。若做，只做 **E5 骨架**（画像 + 消融 + 判卷 + 晋升/回滚），不做 E4 种群/变异/Pareto |
| **迁移大师系列 57 条** | 审计判定为「视角资源」而非技能，应与 Soul 同机制另置，不入技能库 |
| **迁移 v3 母版 139 元方法 / 43 规范 / 17 组合** | 只迁运行时 seed 的 42/25/9。母版含 13 条一句话片段 + 6 条 27000 字巨兽 |
| **会议 / 行情 / 创投三大业务模块的完整复刻** | YGServer 已有自己的项目阶段机（`Projects\Workflow.cs`，12 阶段 + 门槛 + 红旗），YaoGuang 的 VentureOS 是另一套。按 YGServer 的项目域继续演进，不做移植 |
| **WebView2 渲染路径** | 服务进程内 WebView2 生命周期与线程模型有坑；先上 Playwright + chrome CLI 兜底。若体积不可接受再评估 |
| **修改 `AgentRunner.cs:220`（前台不限 token 预算）与 `:193`/`:253`（压缩阈值分场景）** | 已确认为刻意设计 |

---

## 附录 A：证据索引（本次实际核实的位置）

**YGServer（只读核实）**
- `src\YGServer.Infrastructure\WebTools.cs`：`10-16` SearchSettings｜`19-90` SsrfGuard｜`92-150` WebSearch（`102` 无 provider 短路、`118-122` NextKey、`124-149` RunSearch、`127-134` tavily）｜`152+` FetchPage / BatchFetch
- `src\YGServer.Infrastructure\Documents.cs`：`92-99` FindRenderer｜`158-167` HtmlToPdf｜`170-206` GenerateDocument（`198` PDF 降级）
- `src\YGServer.Infrastructure\SqliteStores.cs`：`114-129` FTS Query（`119` snippet 无偏移）
- `src\YGServer.Infrastructure\FileResources.cs`：frontmatter 扁平解析、mtime 缓存、SearchSkills Jaccard>0.05
- `src\YGServer.Kernel\Reliability.cs`：`7-30` ToolCallLoopDetector（`16` 精确 key）｜`35-75` TransportCircuitBreaker｜`111-263` SearchTrafficGuard（`113-119` 阈值、`142-167` Gate、`170-185` RecordSearch、`188-196` NoteFetch）
- `src\YGServer.Kernel\Prompt.cs`：`37-95` Build｜`97-104` SkillContext｜`106-111` CapabilityGuidance
- `src\YGServer.Kernel\Context.cs`：`8-10` 常量｜`16-42` Build｜`50-65` GroupTurns｜`85-99` RepairOrphans｜`103-112` ToolOutputForRequest｜`115-129` CompactAccumulated｜`132-154` RecoveryView
- `src\YGServer.Kernel\SubAgents.cs`：`41-63` 委派（`55` 空输出判定）｜`84-102` read_tool_output｜`105-116` read_skill｜`118-130` read_standard｜`132-...` delegate/create_sub_agent/dispatch_task/wait_tasks/collect_task
- `src\YGServer.Kernel\AgentRunner.cs`：`103` guard 构造｜`105` 工具按名排序｜`137` loopDetector｜`168` wrapReason=search｜`171-185` wrap 4 轮｜`236-242` 循环中断｜`259` concludeSearch
- `src\YGServer.Kernel\Abstractions.cs`：`32` ToolCategory 5 类
- `src\YGServer.Projects\ProjectTools.cs`：`257-268` SearchMaterials｜`270-287` ReadMaterial（`283-285` 盲翻页）
- `src\YGServer.Projects\ProjectService.cs`：`248` Search｜`297-307` RelevantExcerpt
- `src\YGServer.Host\ApiChat.cs`：`97-114` 附件上传（唯一附件路由）｜`205-222` workspace/tree + files/download（root = `userRoot\files`）
- `src\YGServer.Host\Runs.cs`：`132-141` ToolFactory｜`135-137` 工具名单
- `resources\`：`skills\company-one-pager\SKILL.md`（1 条）｜`standards\N-01.md`（1 条）｜`agents\`（5 个）｜`prompts\`（2 个）｜`project-templates\`（2 个）

**YaoGuang（只读核实）**
- `Sources\YaoGuangCore\Tools\WebSearchTool.swift`：`:43-70` provider 分派｜`:123-191` Bing 免费路径｜`:195-228` SerpAPI｜`:247-294` Tavily｜`:327-368` SearXNG｜`:379-399` formatResults｜`:413-427` stripTags
- `Sources\YaoGuangCore\Tools\SearchTrafficGuard.swift`：`44-75` 阈值｜`:146` scope｜`:214-217` 近重复｜`:252-264` 收敛｜`:271-293` 页面复用｜`:508` checkpoint
- `Sources\YaoGuangCore\Utils\HTMLToPDFConverter.swift`：`:32-48` 页面格式｜`:54` 超时｜`:58` 禁 NSPrintOperation｜`:95-97` 离屏 WKWebView｜`:113-154` 分页切片｜`:185-195` didFinish
- `Sources\YaoGuangCore\Tools\GenerateDocumentTool.swift`：`:108-121` 样式兜底｜`:138-176` 格式分发｜`:182` 产物登记｜`:195-226` 多候选路径｜`:230-262` 空输入防御｜`:264-288` 别名
- `Sources\YaoGuangCore\Utils\URLSecurity.swift`：`:23-40` 校验｜`:74-82` 主机名｜`:93-121` IP 字面量变体｜`:154-183` IP 段｜`:186-200` 重定向逐跳
- `Sources\YaoGuangCore\Services\ToolAuthorizationService.swift`：`:27-44` 三档｜`:46-53` 6 类｜`:63-108` 映射表｜`:130-202` 授权链｜`:235-248` 未分类默认｜`:250-280` 脱敏截断
- `Sources\YaoGuangCore\Services\SubAgentGuards.swift`：`138-196` 循环检测
- `Sources\YaoGuangCore\Services\AgentPromptBuilder.swift`：`:62-72` 规范使用｜`:104-106` Soul 注入｜`:158-171` 绑定规范｜`:172-175` 组合调度｜`:270-279` 技能摘要
- `Sources\YaoGuangCore\Services\ContextBudgeter.swift` / `ToolLoopCompactor.swift` / `ToolLoopContextRecovery.swift`
- `Sources\YaoGuangCore\Utils\AttachmentIngest.swift`：`50-81` 入口过滤｜`167-194` 图片归一化
- `Sources\YaoGuangCore\Utils\AttachmentProcessor.swift`：`:10-14` 双轨｜`:28-115` 链路｜`:92-103` 双段提取｜`:123-128` 失败提示
- `Sources\YaoGuangCore\Tools\ToolCatalogTools.swift`：`:13-15` 契约哈希｜`:19-28` 三工具｜`:24-28` 预算常量
- `Sources\YaoGuangCore\Services\ToolRegistry.swift`：`:338-340` 排序保缓存｜`:352-378` 幻觉防护
- `Resources\`：`skill_specification_catalog_v3.json`（139/43/17）｜`skill_specification_catalog.json`（42/25/9）｜`optional_souls.json`（11）｜`templates\单页投资摘要固定格式\规范条款.md`（含「机器校验项」段）
- `docs\`：`skill-tools-governance-2026-10-31.md`｜`skill-tool-capability-audit-20261102.md`｜`soul-skill-tools-layering-2.5.12-2026-10-31.md`｜`skill-tools-audit-and-2.6-plan-2026-10-31.md`｜`agent-loop-improvement-prd-2026-10-29.md`｜`long-chain-stability-plan-2026-10-26.md`

## 附录 B：上线前需要的用户侧输入

| # | 事项 | 为什么需要 | 缺了会怎样 |
|---|---|---|---|
| 1 | **Tavily API Key** | M1 的 Tavily 深度化路径 | 只能用免费 Bing 路径（质量较低）；M1 的验收口径 2/3/4 无法完成 |
| 2 | **是否接受随包分发 ~130MB Chromium** | M0-B1 方案 A/B 的取舍 | 若不接受，PDF 只能走 WebView2（服务进程内不稳定）或继续降级 |
| 3 | **替换 `<部署根>\YGServer.exe` 为 0.1.3 构建** | 沙箱不允许替换 workspace 外的既有可执行文件 | 线上启动器仍是 0.1.0，`doctor`/`upgrade` 的 ACL 加固修复不生效 |
| 4 | **出网可达性** | 本机实测 `en.wikipedia.org` / `reuters.com` **超时** | 抓取类能力的实机效果无法验证；需确认是本机出口限制还是目标站点限制 |
| 5 | **管理员凭据** | 验证管理端搜索 provider 配置现状 | 只能从运行库反查事实，无法端到端验证管理端流程 |
