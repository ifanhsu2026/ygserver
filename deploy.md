# YGServer 部署与发布

> 本文件是**可公开**的部署说明。内部运维记录（线上机器地址、变更流水、故障复盘）保存在 `deploy.internal.md`，该文件不入库。

## 运行要求

- Windows Server 2019+ / Windows 10 1809+，x64
- .NET 运行时不需另装：发布包为 **win-x64 自包含**（含运行时）
- PDF 输出需要 Chromium 内核浏览器：系统已装 Edge/Chrome 即可，或用管理端一键安装随包 `chrome-headless-shell`
- 中文 OCR 为可选插件（`addons\ocr-rapidocr\`），不装则图片/扫描件会被明确标记为「未抽取」而不是假装成功

## 目录结构（部署包与数据分离）

```
<部署根>\
├── YGServer.exe          可视化管理中心（WinForms）+ 命令行运维入口，双模
├── app\                  自包含 .NET 运行时与程序集（多文件）
├── web\                  前端静态资源
├── resources\            预置 Agent / 规范 / 技能 / 性格 / 提示词 / 模板 / 子库
├── addons\               可选增强包（PDF 渲染器、OCR）
├── config\server.json    引导配置（端口、数据目录）
└── update\               升级包存放处
```

数据目录（默认 `<部署根>\..\data\`，可在管理端「系统 → 存储与数据目录」里迁移，**升级永不触碰**）：

```
data\
├── system.db             系统库：账号、Agent、设置、审计、运行记录
├── users\<uid>\          用户库：对话、消息、附件、工作区、runs\<runId>\
├── projects\<id>\        项目库
├── shared\roster.db      团队名册
├── secrets\              DPAPI 加密的凭据
├── config\               证书与运行令牌
├── budget\               任务预算账本
├── logs\                 服务日志
└── backup\               自动与手动备份
```

## 构建

```bash
# 需要 .NET SDK 10.0.403；packaging 用 macOS 交叉发布 win-x64
export DOTNET_ROOT=/path/to/dotnet PATH=$DOTNET_ROOT:$PATH

bash tools/package.sh              # 跑测试 + 构建
bash tools/package.sh --skip-tests # 跳过本地测试（macOS 缺 libgdiplus 时 ImagePrep 用例必失败）
bash tools/package.sh --force      # 覆盖同一版本号已存在的产物（重打同版本修复包时用）
```

产物写入 `Publish/YGServer/`：

| 文件 | 说明 |
|---|---|
| `YGServer-<v>-win-x64.zip` | 完整部署包 |
| `YGServer-update-<v>-win-x64.zip` | 升级包（只含 `app` `web` `resources`） |
| `YGServer-<v>.exe` | 可视化管理中心 / CLI 启动器 |
| `YGServer-<v>.sha256` | 完整性校验 |

**版本号只有一个来源**：`Directory.Build.props` 的 `<Version>`。前端显示用的 `web/version.json` 由打包脚本从它派生，不要单独维护。

> **版本号变更必须伴随一次全量重建**：程序集里的 `AssemblyInformationalVersion` 是编译期写入的，只改 props、源码没动时 MSBuild 会判定项目「已是最新」直接复用旧 dll —— manifest 写着新版本、实际跑的是旧版本。打包脚本的两条 `dotnet publish` 都带 `--no-incremental`。

## 部署

1. 解压 `YGServer-<v>-win-x64.zip` 到部署根目录；
2. 双击 `YGServer.exe` 打开管理中心，点「▶ 一键启动服务」；或在管理端「服务与数据目录」页注册为开机自启的 Windows 系统服务；
3. 首次启动会创建管理员账号（也可用 `YGServer.exe reset-admin` 重置）。

命令行入口与 `YGServer.exe --help` 一致：`start | stop | restart | status | install | set-data <目录> | upgrade | rollback | backup | restore | doctor | addon`。

## 升级

推荐用升级包：

1. 把 `YGServer-update-<v>-win-x64.zip` 放进 `<部署根>\update\`；
2. `YGServer.exe upgrade --from "<升级包路径>"`（不带 `--from` 时默认取 `update\` 目录）。

升级流程：**清单哈希预检 → 排空运行中任务 → 数据库一致性快照 → 停服 → 归档旧目录并原子替换 → 启动 → 健康检查 → 失败自动回退**。回退可用 `YGServer.exe rollback`。

> **升级包不含启动器**：`YGServer.exe` 不随升级更新，每次发版要单独覆盖并备份旧件。覆盖前先停掉常驻的 `YGServer.exe` 进程（GUI 会锁住文件，导致复制静默失败），复制后**显式校验版本号**，确认成功后再删临时文件。

**升级窗口内不要把未校验的产物交给升级器**：`dotnet publish` 失败会产出 0 个文件，空目录一旦被写进线上 `app\`，服务起不来。规矩是：① publish 后查退出码并数产出文件数；② 核对 `app.manifest.json` 的 `files` 条目数；③ 两道都过才允许跑 `upgrade`；④ 万一服务起不来，从 `data\backup\upgrade-*\files\app\` 拷回程序集再 `sc.exe start YGServer`。

## 验收发版是否真的生效

只看 manifest 会被骗（旧 dll 也会被写进新 manifest）。三个数一起看：

1. `GET /healthz` 的 `version`
2. `<部署根>\app\app.manifest.json` 的 `version` 与 `files` 条目数
3. `YGServer.Host.dll` 的 **FileVersion**（资源管理器「详细信息」或 `Get-Item ... .VersionInfo.FileVersion`）

## 测试

```bash
dotnet test tests/YGServer.Tests
```

macOS 上缺 `libgdiplus` 时 `M2Tests.ImagePrep_*` 相关用例会失败，属平台限制，权威测试在 Windows 上跑。

## 版本记录

版本历史与逐次变更说明见 `readme.md`。
