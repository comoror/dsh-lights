# DSH Lights

[English](README.en.md) · **中文**

[![Listed on dsh-plugin.org](https://dsh-plugin.org/badges/listed.svg)](https://dsh-plugin.org/plugins/comoror/dsh-lights)

## 简介

一条置顶的状态灯条，给 [DeepSeek Harness](https://github.com/deepseek-ai/dsh) 用：**一个会话一盏灯**，不用打开窗口就能看到谁在跑、谁在等你、什么刚刚结束。

[![灯条是独立的全局置顶窗口：每个会话一盏灯](docs/screenshot.png)](docs/screenshot.png)

*实际效果：灯条是独立的窗口，全局置顶于所有应用之上，每个会话一盏灯——转圈表示正在运行，灰灯是安静中的会话，绿灯表示回合已结束、你还没看（点击图片查看原图）。*

![DSH Lights](docs/cover.png)

两个组件，故意分开：

| 组件 | 职责 |
|---|---|
| 仓库根目录 | 一个 DSH bundle（`package.json`、`index.js`、`client.js`、`cordis.patch.yml`）。监听会话与 Agent 事件，折叠成「每个会话一个状态」，把整份快照推给 `127.0.0.1:17800`。它的客户端半边负责响应「人点了第 X 个灯」，打开对应的会话。 |
| `app/` | Windows 上的 WPF 灯条。渲染快照、处理点击、记住你把它拖到哪。未读通知和已读记录会保存到本地，其余运行状态随快照更新。 |

## 灯的含义

| 图标 | 状态 | 含义 |
|---|---|---|
| 🌀 转动的 3/4 圆环 | `running` | 有回合正在进行 |
| 🟢 绿色 | `done` | 已结束，你还没看 |
| 🟡 黄色，闪烁 | `waiting` | 需要你决策：审批或提问 |
| 🔴 红色 | `error` | 上一个回合失败 |
| ⚫ 灰色 | `idle` | 已知，但安静 |

点一盏灯会把 DSH 窗口提到前台、打开那个会话；DSH 客户端确认打开成功后，这一行变灰表示「已看过」。打开失败时仍保留未读。未读的 `done` / `waiting` / `error` 行不会因时间、安静、断线或后续运行自动消失，并保存在 `notifications.json` 中，灯条重启后仍在。会话正在新一轮运行时可以显示运行状态，但原未读记录不会被删除；重新变成 `idle`、快照缺失或断线时会恢复原通知。已看过的行 10 分钟后消失，已读确认会跨断线保留；普通 `idle` 行按安静规则隐藏。

新建但从未使用过的会话不会长期留灯：插件从会话投影里读 `sessionListMetadata.blank`，对这类会话在最后一次事件后 30 秒丢弃，因为 DSH 自己也不会把它列出来。已经成为 `done` / `waiting` / `error` 的未读通知不适用这条规则。

## 环境要求

- Windows 10/11
- .NET 9 Desktop Runtime（用预编译的 exe 时）或 .NET SDK（自行编译时）
- DeepSeek Harness，桌面版或网页版

## 安装

**1. DSH 插件。** 优先用 npm（最短），装不了再从仓库源码安装：

```powershell
dsh plugin --profile desktop add dsh-lights-bridge
```

`--profile` 要选你实际在用的那个：**DSH 桌面版用 `desktop`，`npx dsh web` 用 `web`**。装错 profile 时插件不会加载，灯条会显示「未连接 DSH」。

已发布到 npm：[`dsh-lights-bridge`](https://www.npmjs.com/package/dsh-lights-bridge)。不想用 npm registry 时，也可以直接从仓库安装：

```powershell
dsh plugin --profile desktop add github:comoror/dsh-lights
```

如果当前 DSH 会话里有 `plugin_manager`，也可以装本地检出：

```
plugin_manager action=install_bundle target=<本仓库的绝对路径>
```

都没有，就打开 DSH → **插件** → **添加插件**，指向本仓库。改动即时生效，重启后保留。

**装完插件就好了**，不需要第二步。插件首次使用时会把灯条下载到 `%LOCALAPPDATA%\dsh-lights\`（用更新清单里的 SHA-256 校验），然后启动它。只要装了 .NET 9 Desktop Runtime，就不用再手动下载任何东西。

也可以自己来：从 [Releases](https://github.com/comoror/dsh-lights/releases) 取 `dsh-lights-<版本>.exe` 直接运行；插件发现灯条已在运行就不会重复启动。反过来，没有插件时它会显示 `未连接 DSH · 还没装插件？`，而不是假装空闲。

## 使用

| 操作 | 效果 |
|---|---|
| 单击一盏灯 | 把 DSH 提到前台、打开该会话、这一行变灰 |
| 按住鲸鱼 + `DSH` 区域拖动 | 移动灯条，位置会记住 |
| 右键任意位置 | 回到顶部居中 / 开机自启 / 提示音 / 完成提示音 / 启动时检查更新 / 检查更新 / 退出 DSH Lights |
| `done` / `waiting` / `error` 时的提示音 | **默认关闭**，在右键菜单里开启；`done` 的声音可单独换短提示音 |

界面语言跟随 Windows 显示语言（中文 / 英文），也可以用环境变量 `DSH_LIGHTS_LANG=zh` 或 `=en` 强制。

### 提示音

默认静音：全新安装不会发出任何声音，右键菜单里那一项（`提示音` 复选框）用来开启。偏好保存在 `%LOCALAPPDATA%\dsh-lights\sound.txt`。

`完成提示音` 只改变回合结束（`done`）时的声音，等待和错误仍用原来的固定声音。里面可以选：

- `默认（tada）`
- `短提示音`：轻点（0.2 秒）、叮（0.4 秒）、默认短音（0.4 秒）、和弦（0.7 秒）、恢复提示（0.9 秒）、气泡（1.0 秒）、风铃（1.2 秒）、通知（1.3 秒）、系统通知（1.3 秒）
- `自定义音频文件…`：自己的 WAV 或 MP3

选择时会立即试听，`试听` 可以重放。选择保存在 `%LOCALAPPDATA%\dsh-lights\done-sound.txt`。原来的 `Windows 铃声` 已移除；之前选过 `Ring01` ～ `Ring10` 的，会自动迁到「叮（0.4 秒）」。

| 状态变化 | 声音 | 系统缺少对应 WAV 时 |
|---|---|---|
| → `done` | 默认 `%WINDIR%\Media\tada.wav`，可在「完成提示音」里换成其他短提示音 | 合成的 587 Hz 短音 |
| → `waiting` | `%WINDIR%\Media\Windows Exclamation.wav` | 合成的 660→990 Hz 双音 |
| → `error` | `%WINDIR%\Media\Windows Critical Stop.wav` | 合成的 520→392→294 Hz 三音 |

Windows 的系统音是**运行时引用**，不打包进仓库，本仓库不含任何微软音频。

为什么不用 `MessageBeep`：系统声音方案经常把多个事件映射到同一个 WAV（作者机器上 `Asterisk` 和 `Exclamation` 就是同一个文件），那样「完成」和「等你决策」听起来完全一样。按路径播放指定文件才是确定的；合成音兜底则保证精简版系统上三种音仍可区分。

提示音有 2 秒去抖，多个会话同时结束不会变成机关枪。

状态文件在 `%LOCALAPPDATA%\dsh-lights\`（`window.txt`、`sound.txt`、`done-sound.txt`、`notifications.json`）。删除 `window.txt` 只重置位置；删除 `notifications.json` 会清除本地未读和已读记录。

如果 `notifications.json` 损坏或暂时无法读取，灯条仍能启动，但本次运行不会自动覆盖原文件。未读过多时，灯条会在工作区域内自动换行和纵向滚动，不会把右侧或下方的未读挤到屏幕外。

## 编译

```powershell
cd app
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true
# app\bin\Release\net9.0-windows\win-x64\publish\dsh-lights.exe
```

把 `--self-contained false` 换成 `true` 可以得到不依赖运行时、约 150 MB 的版本。改 `MainWindow.xaml.cs` 顶部的 `Scale` 可以整体缩放灯条。

## 发布

发版不靠手打命令。推一个 `v*` tag 就会触发 `publish` workflow，它使用 npm 的 [trusted publishing](https://docs.npmjs.com/trusted-publishers)：GitHub 用 OIDC token 向 npm 证明这是本仓库的 workflow，因此**不需要存 token，也不需要输一次性验证码**。已发布的版本会被跳过，重复打 tag 不会让构建失败。

这套信任关系只需在 npmjs.com 上配置一次（**package → Settings → Trusted publishing**，填本仓库和 workflow 文件名）；改掉 `.github/workflows/publish.yml` 的文件名会让发布失效，直到 npm 那边同步更新。
## 测试

插件的会话规则不需要 Harness 就能测：测试用假的 Cordis 上下文驱动真实模块，然后读取它本应推送的快照。

```powershell
npm test
```

测试覆盖空白会话、Harness 会话同步、未读通知跨长时间安静仍保留、客户端回传打开请求编号，以及旧更新清单不得降级本地新版灯条的行为。`blank-session.test.mjs` 在「会留下幽灵灯」的那个版本上会失败——这正是保留它的理由。

## 接口

灯条只是一个哑渲染器，事实来自一层很小的本地 HTTP 接口：

| 端点 | 调用者 | 用途 |
|---|---|---|
| `POST /snapshot` | 插件宿主半边 | 全量状态快照 |
| `POST /host-ready` | 插件宿主半边 | 握手 |
| `GET /pending` | 插件客户端半边 | 取走被点击的会话 id 和本次请求编号 |
| `POST /ack` | 插件客户端半边 | 携带会话 id、请求编号，回报切换是否成功 |
| `GET /state` | 人 | 当前灯、待处理 id、聚焦诊断 |
| `GET /diag` | 人 | 灯条看到的 DSH 进程信息 |
| `GET /selftest` | 人 | 逐个目录探测可写性 |
| `GET /focus` | 人 | 不点击也执行一次提窗逻辑 |

## 更新

每天最多一次，灯条读取静态清单 `https://update.0310298.com/dsh-lights/version.json`，把里面的 `version` 与当前版本比较。若有新版，它会询问，然后把新版本以 `dsh-lights-<版本>.exe` 下载到「下载」文件夹，用清单里的 SHA-256 校验，最后退出并启动新版本。

**不覆盖任何文件**：每个版本的文件名都带版本号，所以一次坏的下载不可能破坏正在运行的那份，回滚就是启动旧文件。校验不通过则删除文件、不启动任何东西。

检查每天最多一次（菜单里的手动检查不受限）；只有清单不可达时才回退到 GitHub Release API。匿名 GitHub API 每 IP 每小时限 60 次，同一 NAT 下所有人共享——这就是自建清单存在的原因。`GET http://127.0.0.1:17800/state` 会把结论以 `update: current=… latest=… behind=…` 暴露出来。

发版流程见 [docs/releasing.md](docs/releasing.md)。

## 已知限制

- 仅 Windows。灯条是 WPF，置顶、不进任务栏依赖 Win32。
- 插件挂载时已经在跑的回合，要等它的下一个事件才会出现：插件只从实时事件流学状态，刻意不重放会话日志。
- 点击灯只会把 DSH 提到前台并打开对应会话；DSH 原本是最大化时，提窗后仍保持最大化。
- 子代理会话会折叠到它的父会话，不会单独占一盏灯。
- 如果会话在 DSH 中被删除或归档，但通知尚未确认读过，灯条仍会保留这条未读通知，避免把快照缺失误判为已读。

## 许可证

MIT。鲸鱼标识是 DeepSeek 的图形，取自 DSH 的 favicon，这里仅用于标注灯条。

## 收录声明

本项目授权 [DSH Plugin](https://dsh-plugin.org/) 收录本仓库，并在该站展示插件信息。
