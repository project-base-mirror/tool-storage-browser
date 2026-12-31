# S3 Explorer 正式发布流程

本文是 S3 Explorer 小版本发布的固定操作规程。目标是让源码、客户端更新、GitHub Release 与 GitHub Pages 始终发布同一个版本，避免只推代码、只打 tag 或只更新下载页。

## 发布边界

- 每个版本的功能需求各自保持 1–2 个提交；版本号、版本记录、更新清单和发布文档作为一个发布提交收口。
- 只从通过完整验证的 `master` 提交创建 annotated tag。
- `Directory.Build.props`、`docs/versions/vX.Y.Z.md`、`docs/site/update.json`、Pages 下载链接和 Release 资产名必须使用同一个版本。
- `docs/versions/next.md` 只记录已进入 `master`、尚未进入正式 tag 的变化；已发布的 `vX.Y.Z.md` 作为历史快照，不用后续修复回写。
- 已推送的正式 tag 不移动、不覆盖；发布后发现问题时提交修复并发布下一个补丁版本。
- GitHub Actions 是 Release 资产与 Pages 部署的唯一正式生成入口，本地包只用于发布前验证。
- 面向 `master` 的 PR 和 `master` 推送会运行锁定依赖恢复、Release `-warnaserror` 构建、默认测试、Explorer 剪贴板检查、重点覆盖率门禁和隔离的 MinIO 集成测试。CLI 独立进程、GUI/损坏配置 Smoke、安装器生命周期与完整发布打包仍在发布前或专用工作流中执行。正式 tag 发布工作流会再次复验不可变发布树。

## 1. 发布前确认

确认工作树、分支、远端与已有 tag，避免覆盖他人改动或重复版本：

```powershell
git status --short --branch
git fetch origin --prune --tags
git log --oneline --decorate -10
git ls-remote --tags origin
```

选择下一个 `X.Y.Z` 版本。补丁修复和同一阶段的小功能通常增加 `0.0.1`；不要复用已经发布的版本号。

## 2. 同步版本内容

一次性更新以下位置：

1. 先审阅 `docs/versions/next.md`，把属于本次发布的条目整理进新的 `docs/versions/vX.Y.Z.md`；确认没有遗漏后，在同一发布提交中把 `next.md` 重置为未发布模板。
2. 更新 `Directory.Build.props` 中的 `Version`、`AssemblyVersion` 和 `FileVersion`。
3. 新建 `docs/versions/vX.Y.Z.md`，记录范围、行为变化、兼容性、安全边界、验证、已知限制和关联提交。
4. 在 `docs/versions/README.md` 顶部加入版本索引。
5. 更新 `docs/site/update.json` 的 tag、版本、Release 页面、版本化下载地址、说明和发布时间；启用安装版静默升级的版本使用 Schema 3，并把 `checksumsUrl` 固定到同一 tag 的 `SHA256SUMS.txt`。
6. 更新 `docs/site/index.html` 的稳定版本、下载地址和与本版本相关的功能说明。
7. 更新 README 中的发布包示例；路线图中已完成的版本也要同步标记。

先运行静态一致性检查：

```powershell
pwsh .\scripts\Test-UpdateManifest.ps1
```

这个检查会拒绝项目版本、Pages 更新清单、Release URL、下载文件名或首页链接不一致的发布。

## 3. 执行本地发布门禁

按以下顺序执行，不以旧提交的测试结果代替当前发布提交：

```powershell
dotnet restore .\S3Explorer.sln --locked-mode
dotnet test .\S3Explorer.sln -c Release --no-restore
pwsh .\scripts\Test-LocalMinio.ps1
pwsh .\scripts\Test-FocusedCoverage.ps1
dotnet build .\S3Explorer.sln -c Release --no-restore
& .\src\S3Explorer.Cli\bin\Release\net10.0-windows\win-x64\s3explorer-cli.exe version --output json
pwsh .\scripts\AppAutomation.ps1 Smoke
pwsh .\scripts\AppAutomation.ps1 CorruptSmoke
pwsh .\scripts\AppAutomation.ps1 SingleInstanceSmoke
pwsh .\scripts\Publish.ps1 -NoOpen
pwsh .\scripts\Test-Publish.ps1 -SkipPackageBuild
dotnet list .\S3Explorer.sln package --vulnerable --include-transitive
```

MSI 安装、事务回滚、自定义目录保留、已安装 GUI/CLI 启动和卸载使用 `Installer lifecycle` 工作流；涉及安装器、更新器或生命周期测试的 PR 自动执行，也可手动触发。工作流在隔离的 Windows runner 上从当前代码构建真实应用负载和测试专用 MSI（`0.0.1` → `0.0.2`），不下载任何历史 Release 资产，不创建 tag 或 Release。仅生成到 `artifacts/` 的失败包在 `InstallExecute` 之后、`InstallFinalize` 之前故意失败，要求返回 1603，日志证明旧包已移除、新包执行阶段已完成并开始回滚，然后校验旧产品注册、每个文件的 SHA-256、增删改哨兵文件、注册表安装目录和快捷方式恢复，且 GUI/CLI 仍可启动。随后不传 `APPLICATIONFOLDER` 完成升级，确认带空格及中文的原目录保留，并校验卸载清理。

两个安装类型均须保留 `result.json`、MSI 日志和回滚前后文件清单。只有当前提交的 Windows 工作流实际成功，才能声称这些运行时检查通过；Python 结构检查不能代替 MSI 回滚证据。合成版本共用当前应用负载，因此此门禁不证明历史版本应用/数据迁移兼容性。需要历史包对照时另行准备用户授权的本地包，不自动下载大文件。

`Test-LocalMinio.ps1` 是上传下载等真实 S3 行为的本地门禁。默认启动名称唯一、版本固定的隔离 MinIO 容器，测试结束后只删除自己创建的容器；也可同时传入 `-Endpoint`、`-AccessKey`、`-SecretKey` 使用已有测试实例。缺少 Docker 或连接参数时必须让门禁失败，不能把“未执行”报告成通过。普通 `dotnet test` 中未配置的集成用例显示为 `Skipped`。

`CorruptSmoke` 会在隔离数据目录中预置损坏的连接、设置、传输和 CDN 存储，要求真实应用进程仍能打开主窗口并为每个损坏文件保留证据。独立 CLI 命令必须返回退出码 0、JSON `ok=true` 且版本与 `Directory.Build.props` 一致。

检查 `artifacts/release/` 中的 framework-dependent ZIP、self-contained ZIP、Unity Contracts SDK ZIP、self-contained MSI、framework-dependent MSI 和 `release-metrics.json`。两个应用 ZIP 都只能暴露 `S3Explorer.exe` 与 `s3explorer-cli.exe`；两个 MSI 必须使用多文件负载，且只有 self-contained MSI 包含 .NET 运行时；SDK ZIP 只能包含 `S3Explorer.Contracts.dll`、XML 文档和接入说明，Contracts 的 ABI `AssemblyVersion` 保持 `1.0.0.0`，`FileVersion` 跟随发布版本。确认版本化文件名、入口程序、CLI、SDK、安装包和 SHA-256 均存在。Debug 版客户端正在运行时，不结束用户进程；发布验证使用 Release 和隔离自动化数据目录。

### 正式签名配置

公开发布应使用同一个受信 Authenticode 发布者身份签名两个 ZIP 中的 GUI/CLI EXE 与两个 MSI。仓库不保存证书或密码；Release 工作流读取：

- Actions secret `CODE_SIGNING_PFX_BASE64`：受信代码签名 PFX 的 Base64 内容。
- Actions secret `CODE_SIGNING_PFX_PASSWORD`：PFX 密码。
- Actions variable `CODE_SIGNING_REQUIRED=true`：配置后强制正式发布必须完成签名，缺失或无效证书会让工作流失败。

`scripts/Sign-Artifacts.ps1` 将证书临时导入当前用户证书存储，使用 SHA-256 和 RFC 3161 时间戳签名并立即验证，最后移除本次临时导入的证书和 PFX 文件。密码不作为 SignTool 命令行参数传递。首次配置证书时先在受控分支运行工作流，并检查 EXE/MSI 的“数字签名”页、时间戳与证书链，再把 `CODE_SIGNING_REQUIRED` 设为 `true`。

没有受信证书时可以本地构建未签名包，但不得描述为已解决 SmartScreen。自签名证书只适用于受控测试环境；公共分发应使用 Microsoft Store、Microsoft Artifact Signing、符合 Windows 信任链的 OV/EV 证书，或符合条件的开源签名服务。即使使用有效证书，新发布者仍可能需要逐步积累 SmartScreen 信誉。

## 4. 提交并快进 master

发布元数据和文档使用一个独立提交：

```powershell
git add Directory.Build.props README.md docs
git commit -m "chore(release): prepare vX.Y.Z"
```

重新确认工作树干净，获取最新远端并保证只能快进合并：

```powershell
git fetch origin --prune --tags
git switch master
git merge --ff-only <已验证的发布分支>
git push origin master
```

如果 `origin/master` 已前进，停止发布，先审查并整合远端变化；不要强推。

## 5. 创建正式 Release

等 `master` 对应提交的 **Validate** 推送检查成功后，在该提交上创建并推送 annotated tag。工作流会拒绝发布尚未合入 `master` 的提交。

```powershell
$version = "X.Y.Z"
$tag = "v$version"
git tag -a $tag -m "S3 Explorer $tag"
git push origin $tag
```

`Publish GitHub Release` 工作流会再次校验和构建，并发布七个资产：

- `S3Explorer-vX.Y.Z-win-x64.zip`
- `S3Explorer-vX.Y.Z-win-x64-self-contained.zip`
- `S3Explorer.Contracts-vX.Y.Z.zip`
- `S3Explorer-vX.Y.Z-win-x64-setup.msi`
- `S3Explorer-vX.Y.Z-win-x64-framework-dependent-setup.msi`
- `release-metrics.json`
- `SHA256SUMS.txt`

Release 必须是正式版本，即 `draft=false`、`prerelease=false`。Release 工作流也可手工重跑，默认 `create_tag=false`，输入必须是已经存在的 tag；工作流不会移动或覆盖 tag。

没有本地 Git 推送认证时，可在 GitHub Actions 的 `Publish GitHub Release` 手动入口选择 `master`、填写版本 tag，并显式启用 `create_tag`，同时填写已验证的完整 `expected_master_sha`。准备步骤只允许当前 `master`、版本/清单/记录一致、且该精确提交已有成功的 Validate push 工作流；再次读取 master 后才创建 annotated tag。检查时发现 SHA 变化、最新匹配验证未成功或 tag 已存在都会失败。最后一次检查后 master 仍可能前进，但 tag 始终绑定本次已验证的精确 SHA，不会纳入随后到来的代码。此步骤使用仓库已有的临时 Actions 身份（contents write，验证仅额外读取 Actions），不保存新凭据。由于 GITHUB_TOKEN 推送不会触发新工作流，同一次运行会继续从刚创建的不可变 tag 完成正式构建与发布。

## 6. 等待并核验 Pages

推送 `master` 后，`Deploy project homepage` 先校验清单与已公开 Release 资产/digest。若匹配的新 Release 尚未就绪，保留旧站点而不部署提前发布的清单；`Publish GitHub Release` 成功完成后会重新触发 Pages。Release 内部验收使用 `-SkipPages`，避免与尚未开始的 Pages 相互等待。等待 Release 与 Pages 两个工作流都成功，然后先运行默认的轻量远端验收：

```powershell
pwsh .\scripts\Verify-RemoteRelease.ps1 -Tag vX.Y.Z
```

脚本只下载 `SHA256SUMS.txt`、`release-metrics.json`、framework-dependent ZIP 和很小的 Contracts SDK ZIP，检查资产集合、状态、大小、GitHub 提供的 SHA-256 digest、ZIP 结构、CLI 版本、Contracts 程序集版本以及 Pages。所有 MSI、self-contained ZIP 和其他 5 MiB 以上资产不再重复下载；它们的 GitHub digest 必须与 `SHA256SUMS.txt` 一致，否则验收失败，不能静默跳过。

日常发布和自动化不得下载大资产，也不得使用以下参数。只有当前任务中用户明确要求逐字节或 Authenticode 远端验证时才执行完整下载：

```powershell
pwsh .\scripts\Verify-RemoteRelease.ps1 -Tag vX.Y.Z -FullDownload
pwsh .\scripts\Verify-RemoteRelease.ps1 -Tag vX.Y.Z -FullDownload -RequireSigning
```

随后逐项确认：

- [Latest Release](https://github.com/project-base-mirror/tool-storage-browser/releases/latest) 指向新版本。
- 版本化的两个应用 ZIP、Contracts SDK ZIP 和两个 MSI 可下载，名称、大小和 Content-Type 正常。
- 默认验收以 GitHub 资产 digest 校验所有 MSI 和大型 self-contained ZIP，只下载小文件和普通 framework-dependent ZIP；仅在用户明确要求的完整验收中下载三个 ZIP 和两个 MSI 后计算 SHA-256。要求签名的完整验收还需验证 GUI、CLI 与两个 MSI 的 Authenticode 签名。
- [项目主页](https://project-base-mirror.github.io/tool-storage-browser/) 显示新版本和正确下载地址。
- [`update.json`](https://project-base-mirror.github.io/tool-storage-browser/update.json) 的版本、tag、Release 页面与下载 URL 一致，客户端检查更新可读取。
- `robots.txt`、`sitemap.xml` 和 `assets/social-card.png` 均返回 HTTP 200。

只有以上检查全部通过，才可宣布“已推送并正式发布”。

## 7. 失败处理

- Pages 失败：修复 `master` 上的站点或清单并重新推送，让 Pages 重新部署。
- Release 工作流失败且 Release 尚未产生：始终保留远端 tag，不移动、不覆盖。若失败来自 tag 内的产品代码或打包逻辑，修复后发布下一个补丁版本。
- 若失败只来自 Actions 调用参数、权限或上传等发布编排，且原 tag 的源码与本地产物已经通过同版本门禁，可在 `master` 修复工作流后使用 `workflow_dispatch` 输入原 tag 重试；工作流必须检出该不可变 tag 构建，不能用 `master` 的产品代码替换它。
- Release 资产上传阶段偶发失败且 tag 内容正确：可对同一 tag 手工重跑工作流，工作流会覆盖同名资产。
- Release 已发布但包有缺陷：撤下有问题的 Release 资产只用于阻止继续传播，同时立即修复并发布新补丁版本；不得用不同代码覆盖原 tag。
- 任一在线验证失败：明确记录失败项，不把本地构建成功描述为正式发布成功。
