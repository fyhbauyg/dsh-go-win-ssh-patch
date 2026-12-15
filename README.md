# DshGoWinSshPatch

> 修复 **DSH Go**（Android）在 **Windows 远端主机**上通过 SSH「托管启动」DSH 失败的问题。

给 sshd 换一个自己的默认 shell，让 App 下发的多行 POSIX 脚本能原样、完整地到达 Git bash。

- 单文件 exe，无外部依赖（只要求 Windows 自带的 .NET Framework 4.x + 已装 Git for Windows）
- `install` / `uninstall` 一键开关，卸载即恢复系统默认
- 自带 `verify` / `doctor` 自检

---

## 1. 故障现象

手机 App「编辑主机 → 托管启动」点重试，`连接服务器` ✓、`验证主机指纹` ✓，然后：

```
启动 DSH  ✗
没能在远端启动 DSH
```

展开「详情」看到的报错会随着你尝试的修法逐层变化——这条路我完整走过一遍，三层坑依次暴露：

| 阶段 | 报错 | 原因 |
|---|---|---|
| 原始状态 | `'sh' 不是内部或外部命令` | Windows 没有 `sh` |
| 给 PATH 塞 sh 后 | `sh: -c: line 46: syntax error: unexpected end of file from '(' command on line 1` | sshd 用 `cmd.exe /c` 执行，多行脚本在换行处被截断、`(` 被当命令分组符 |
| 把 DefaultShell 换成 bash 后 | 同样的 `line 46/47` 语法错 | OpenSSH 把命令拼进 Windows 命令行时不转义内层引号/反斜杠，脚本被破坏 |
| 开启 `DefaultShellEscapeArguments` 后 | **仍然一模一样** | 该开关对多行脚本无效 |

### 真正的根因

抓到 App 的原始输入（2782 字节）后才看清全貌——App 执行的是：

```
sh -lc '(
trap ... 0
umask 077
D="$HOME/.dsh-app-remote"
...
for c in "$HOME/.local/bin" ... "$HOME"/.nvm/versions/node/*/bin ...; do
...
)'
```

脚本本身**完全正确**。问题在 Windows 侧的传递链路：

1. **没有 `sh`** —— 命令根本没开始执行。
2. **sshd 默认 `cmd.exe /c`** —— 换行与 `()` 被 cmd 提前吃掉。
3. **Win32-OpenSSH 拼命令行时破坏反斜杠** —— 这一层最隐蔽。实测把 `bash.exe` 设为 DefaultShell 后，脚本里的 `printf '%s\n'` 到达 bash 时变成了 `printf '%s'n\`，续行符 `\` 也被吞掉，于是 `for` 列表断裂、`do` 孤立。

第 3 条是死结：**只要脚本还在 Windows 命令行里传递一次，就会被破坏**。

---

## 2. 解决思路

```
sshd  →  DshGoWinSshPatch.exe  →  临时文件  →  bash 读取执行
```

把 `HKLM\SOFTWARE\OpenSSH\DefaultShell` 指向本程序。它收到 `-c "<脚本>"` 后：

1. 把脚本**原样写入临时文件**（UTF-8 无 BOM）
2. 调用 `bash "<临时文件>"`
3. 透传 stdout / stderr，返回同样退出码

脚本从此只经过文件系统，不再经过任何命令行转义，多行、括号、引号、反斜杠全部保真。

另外两件事：

- `~/bin/dsh` 提供 POSIX 侧入口（Git bash 默认把 `$HOME/bin` 放进 PATH），App 的 `command -v dsh` 才能找到 DSH 桌面端的 CLI
- 交互式 SSH 登录（sshd 不带 `-c`）时识别 `SSH_CONNECTION`，直接 `exec bash -i` 给你一个正常 shell，不会弹菜单

---

## 3. 安装

### 前置条件

| 依赖 | 说明 |
|---|---|
| Windows 10 / 11 | 自带 .NET Framework 4.x |
| [Git for Windows](https://git-scm.com/download/win) | 提供 `bash.exe`（补丁不自带 shell） |
| [DeepSeek Harness 桌面端](https://www.deepseek.com/harness/) | 提供 `dsh.cmd`（或用 `--dsh` 指定 npm 全局安装的 dsh.cmd） |
| OpenSSH 服务器 | `Get-Service sshd` 为 Running |

### 安装

下载 `DshGoWinSshPatch.exe`，双击（或右键以管理员身份运行）：

```
1) 安装补丁
```

或命令行：

```powershell
.\DshGoWinSshPatch.exe install
```

它会：复制自身到 `%USERPROFILE%\.dsh\win-ssh-patch\`、写 `~/bin/dsh` 与 runner、备份并改写 OpenSSH 注册表、重启 sshd。

指定 dsh 路径：

```powershell
.\DshGoWinSshPatch.exe install --dsh "C:\Users\you\AppData\Roaming\npm\dsh.cmd"
```

### 手机端填写

```
实例管理 : 托管启动
启动命令 : dsh web
工作目录 : ~/Documents/dsh
```

> 工作目录必须是 **POSIX 写法**。`~/...` 可用（现在是真 bash 在跑），`%USERPROFILE%` **不可用**——那是 cmd 的变量语法，bash 不展开。
> 另外资源管理器里显示的「文档」，磁盘上的真实目录名是 `Documents`，写 `~/文档` 一定失败。

### 自检

```powershell
.\DshGoWinSshPatch.exe verify
```

期望输出：

```
指向已安装副本              = 是
注册表目标文件存在          = 是
--- 链路自检 ---
/c/Users/you/bin/dsh
0.3.0-rc.1
退出码 = 0
结果: PASS
```

### 卸载

```powershell
.\DshGoWinSshPatch.exe uninstall
```

按备份恢复注册表（备份缺失时直接删除相关值，等同系统默认 `cmd.exe`），删除 `~/bin/dsh` 与 runner，重启 sshd。

---

## 4. 命令速查

| 命令 | 作用 |
|---|---|
| `DshGoWinSshPatch.exe` | 交互式菜单 |
| `install` | 安装（自动请求管理员） |
| `install --dsh <path>` | 指定 dsh.cmd |
| `verify` | 自检注册表 + 链路 |
| `doctor` | 环境诊断（bash / dsh / sshd / 日志） |
| `uninstall` | 卸载并恢复 |

## 5. 产物位置

| 路径 | 内容 |
|---|---|
| `%USERPROFILE%\.dsh\win-ssh-patch\DshGoWinSshPatch.exe` | 已安装副本（注册表指向它） |
| `%USERPROFILE%\.dsh\win-ssh-patch\dsh-runner.cmd` | 转调 `dsh.cmd` 的中转 |
| `%USERPROFILE%\.dsh\win-ssh-patch\shim.log` | 每次调用的长度与退出码，排错用 |
| `%USERPROFILE%\.dsh\win-ssh-patch\registry-backup.txt` | 安装前的注册表原值 |
| `%USERPROFILE%\bin\dsh` | POSIX 侧入口 |

App 自己的实例状态在 `%USERPROFILE%\.dsh-app-remote\`（`web.pid` / `web.log` / `web.st`）。

---

## 6. 排错

```powershell
# 1. 环境是否齐
.\DshGoWinSshPatch.exe doctor

# 2. 链路是否通
.\DshGoWinSshPatch.exe verify

# 3. 手动跑一次和 App 等价的调用
& "$env:USERPROFILE\.dsh\win-ssh-patch\DshGoWinSshPatch.exe" -c "sh -lc 'command -v dsh; dsh --version'"

# 4. 看 App 拉起的 dsh web 自身输出
Get-Content "$env:USERPROFILE\.dsh-app-remote\web.log"

# 5. 看每次调用记录
Get-Content "$env:USERPROFILE\.dsh\win-ssh-patch\shim.log" -Tail 20
```

常见情况：

- **`verify` 显示「指向已安装副本 = 否」** → 没安装或注册表被别的软件改回，重跑 `install`
- **`doctor` 里 dsh 未找到** → 桌面端没装或路径特殊，用 `install --dsh "绝对路径"`
- **App 报错详情里的中文是乱码** → 正常，那是 cmd/bash 原始报错经 GBK 显示；用 `Copy` 按钮复制出来看
- **装完手机仍失败** → 先断开重连该主机（sshd 重启过，旧会话可能已失效）

---

## 7. 已知限制

- 改的是 **全局** `DefaultShell`，对所有 SSH 会话生效（交互式登录已做兼容，直接给 bash）
- 依赖 Git for Windows；不自带 shell（避免几十 MB 的体积和许可问题）
- 只针对 **Windows 远端**。Linux / macOS 远端本来就没这个问题
- `sftp` 子系统不受影响（sshd 直接执行 `sftp-server.exe`，不经 shell）

**工程层面尚未具备的：**

| 项 | 现状 | 影响 |
|---|---|---|
| 代码签名 | 无证书 | 首次运行会有 SmartScreen「未知发布者」提示，需点「更多信息 → 仍要运行」 |
| 程序图标 | 无 | exe 显示系统默认图标，观感一般，不影响功能 |
| 英文文档 | 仅中文 README | 非中文用户需借助翻译 |
| 自动化测试 | 手工验证 | 无 CI；每次改动靠 `verify` + 实际启动回归 |
| 系统更新自愈 | 无 | Windows 更新或重装 OpenSSH 可能重置 `HKLM\SOFTWARE\OpenSSH`，此时重跑 `install` 即可 |
| 多用户机器 | 按执行 `install` 的账户安装 | `~/bin/dsh` 落在该用户 HOME；UAC 同用户提权是常态，用「其他用户身份运行」会装错位置 |
| dsh.cmd 路径结构变化 | 有探测链兜底 | 若 DSH 未来大改目录结构，探测链可能全落空，此时用 `install --dsh "<路径>"` |

## 8. 变更

| 版本 | 变更 |
|---|---|
| v1.0.2 | shim 交脚本给 bash 前，把 DSH Go 连接脚本里的 `$HOME` 改写为 Windows 形式（`C:/Users/<user>`）。修复：App 用 Git bash 的 `$HOME` 展开 `~/Documents/dsh` 得到 POSIX 路径 `/c/Users/...`，dsh 在 Windows 上解析成 `C:\c\Users\...`，新会话落入错误工作区的问题。实测新会话 cwd 回到 `C:\Users\congge\Documents\dsh` |
| v1.0.1 | runner 改为动态探测 dsh（不再写死路径）；新增 `version.txt` 与版本一致性检查；`uninstall` 额外清理 version/backup/log |
| v1.0.0 | 首个版本：shim 接管 DefaultShell，`install` / `uninstall` / `verify` / `doctor` |

## 9. 构建

```powershell
pwsh -File .\build.ps1
```

用系统自带 csc 编译，产物在 `build\DshGoWinSshPatch.exe`。

## License

MIT
