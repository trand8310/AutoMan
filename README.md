# AutoMan · .NET 10 并发任务桌面客户端

Windows / WPF 桌面项目。点击 **开始** 后，后台生产者持续获取任务，通过 `Channel<TaskItem>` 有界队列分发给多个异步消费者；点击 **停止** 取消在途请求和待执行工作，界面保持响应。

## 技术栈与界面

桌面层现采用 **Prism MVVM + DryIoc DI/IoC + WPF-UI + Serilog**，不是仅添加包引用。以下版本已从 NuGet 官方源核实为本次查询时的最新稳定版，并固定在 [桌面项目](<src/AutoMan.Desktop/AutoMan.Desktop.csproj>)：

| 依赖 | 固定版本 | 实际用途 |
| --- | --- | --- |
| Prism.DryIoc | 9.0.537 | PrismApplication 启动、DryIoc 注册/构造注入、BindableBase、DelegateCommand |
| WPF-UI | 4.3.0 | FluentWindow / TitleBar、Card、Button、ToggleSwitch、TextBox、PasswordBox、SymbolIcon 与浅色资源 |
| Serilog | 4.4.1 | 结构化运行、故障和配置日志 |
| Serilog.Sinks.File | 7.0.0 | JSON Lines 按天及大小滚动落盘 |
| Serilog.Sinks.Async | 2.1.0 | 异步日志写入，减少界面与消费者等待 |

界面采用蓝紫强调色和双页结构：**主页**集中展示父任务指标、UV 成功/失败数、任务名称、获取任务间隔、UV 执行间隔、父任务间隔、倍率及虚拟化日志；**设置页**管理任务获取、IP/设备接口、空任务轮询/超时及调度结构；任务执行、结果回调和 Bearer Token 编辑项暂时移除。左侧整项图标和文字均可点击，当前页以紫色底和左侧指示条标识；切换只改变视图，任务持续运行。吞吐为本次会话平均完成父任务数/秒（成功 + 失败），成功率按已完成父任务计算，UV 不混入任务统计。

![运行中的 Fluent 工作台](<artifacts/ui-preview.png>)

Prism 9 采用 Community / Commercial 许可；商业交付前请根据团队规模、营收及融资条件核对 [Prism 官方许可](https://prismlibrary.com/)。

## 快速启动

开发环境：Windows 10/11、.NET 10 SDK 或支持 .NET 10 的更新 SDK。运行已构建的桌面程序需要 .NET 10 Desktop Runtime。

```powershell
dotnet build AutoMan.sln -c Release
dotnet run --project src/AutoMan.Desktop -c Release
```

也可以用 Visual Studio 打开 [AutoMan.sln](<AutoMan.sln>)，将桌面项目设为启动项目。当前已生成可直接运行的 [AutoMan.exe](<artifacts/app/AutoMan.exe>)，请保留同目录的依赖文件；也可下载并完整解压 [桌面运行包](<artifacts/AutoMan-desktop.zip>) 后启动。该包为框架依赖版本，目标电脑需要 .NET 10 Desktop Runtime。

首次启动默认使用 **演示模式**，无需接口即可点击开始。运行时仅锁定**演示模式、消费者数量和队列容量**，其他配置可以热更新；停止后可调整调度结构，每次重新开始会新建会话与统计。

## 实时配置与独立设置页

- **主页**：任务名称 `TaskName`、获取任务间隔 `FetchIntervalMs`、UV 执行间隔 `UvIntervalMs`、父任务间隔 `ExecutionIntervalMs`（均 `0–3600000ms`）及执行倍率 `0.1–100`。编辑后约 400ms 自动校验应用，也可点“立即应用”。
  - 获取任务间隔：每次获取完成并入队后的额外等待，不仅空任务时有效；不受倍率影响。
  - UV 执行间隔：同一父任务内，前一个 UV 完成后到下一个 UV 开始前的等待；有效等待 = **UV 执行间隔 ÷ 倍率**。首个 UV 不额外等待。
  - 父任务间隔：同一消费者完成一个父任务（含回调）后到下一个父任务之间的等待；有效等待 = **父任务间隔 ÷ 倍率**。
  - 间隔 `0` 表示无额外等待；倍率只调节节奏，不改变任务返回的 UV 数量、不增加消费者。多个父任务由固定数量消费者并发，每个父任务的 UV 串行执行。
- **设置页**：任务获取、IP、设备接口及轮询间隔、超时支持运行中更新。任务执行、结果回调和 Bearer Token 输入项暂时从界面移除，底层配置与执行/回调能力保留，不清空已有值。正式 HTTP 模式不再要求 `ExecuteUrl`，只需配置任务获取地址即可保存和启动；界面不再编辑这两类地址或 Token。
- 修改先完整校验并保存，成功后原子更新共享快照，再通过 **Prism `IEventAggregator`** 通知主页显示版本与日志。无效草稿或保存失败会显示错误，运行继续使用上一版；相同值不重复保存或增加版本。配置文件的外部编辑不自动监视。
- **不重启调度**：同一个会话、生产者、有界队列和消费者继续运行，队列不清空，统计不归零。已领取但还在队列内的任务在开始消费时读取最新配置。
- **生效边界**：每次获取请求捕获一次配置；每个任务在开始消费时捕获一次配置，取 IP → 取设备 → 执行 → 回调全部使用这个快照（含地址、Token 和超时）。正在发送或等待的 HTTP 请求不因配置更新取消。新任务使用新配置；原任务仍回调到原地址。
- 已处于获取间隔、UV 间隔、父任务间隔、空轮询或重试等待中的消费者/生产者会被更新信号唤醒，按原等待起点和最新参数重算，仍有剩余时间则继续等待；无关参数更新不会跳过正间隔。UV 间隔和倍率可在同一父任务内立即调整，其余接口地址、凭证、超时与回调继续沿用父任务开始快照；每个 UV 的 IP/设备结果重新获取。

![设置页](<artifacts/settings-preview.png>)

## 接入真实任务接口

进入左侧 **设置**，预先填写地址，关闭演示模式并应用；各项输入约 400ms 自动校验，填写中不完整的草稿不会替换有效配置：

| 配置 | 方法 | 用途 |
| --- | --- | --- |
| 任务获取接口 | GET | 原子领取一个任务或一批任务 |
| 任务处理接口 | POST | 消费者提交完整任务；HTTP 2xx 表示处理成功 |
| 结果回调接口（可选） | POST | 上报任务处理结果 |
| IP 接口（可选） | GET | 每 UV 获取 IP 上下文，附到该次执行请求 |
| 设备接口（可选） | GET | 每 UV 获取设备上下文，附到该次执行请求 |

各接口使用其快照中的 `Authorization: Bearer TOKEN`；不要把凭证放入 URL 查询参数。Token 不落盘。HTTP 操作均支持独立超时和停止取消。

### 按名称领取任务

在主页填写 **任务名称**（最多 256 个字符的单行文本），名称会保存到本机配置并用于获取任务的 GET 请求。默认自动附加 `taskName` 查询参数，例如：

```text
任务名称：商品浏览 A
获取地址：https://api.example.com/tasks/next?source=desktop
实际请求：https://api.example.com/tasks/next?source=desktop&taskName=%E5%95%86%E5%93%81%E6%B5%8F%E8%A7%88%20A
```

如果接口参数名是 `name`、`job_name` 或者名称在路径中，在获取地址使用精确占位符 `{taskName}`：

```text
https://api.example.com/tasks/next?name={taskName}
https://api.example.com/tasks/next?job_name={taskName}&source=desktop
https://api.example.com/tasks/{taskName}/next
```

- 先对名称进行 URL 编码，再替换所有精确占位符；使用占位符时不另加 `taskName` 参数。
- 无占位符且名称非空时，保留原有查询参数与 fragment，并追加 `taskName`；已有同名参数则替换、去重，匹配不区分大小写。
- 无占位符且名称为空时，保持原获取地址，兼容原有接口；有占位符且名称为空时替换为空字符串。
- 修改名称约 400ms 自动保存应用，也可点击“立即应用”。在途获取请求沿用旧快照，从下一次获取请求使用新名称；已领取的任务继续消费，队列、消费者与统计不重置，既有正间隔等待不跳过。
- 该名称只是**获取接口的筛选条件**，不新增任务 JSON 字段，也不附加到执行、回调、IP 或设备请求中。
- 示例 API 不按名称区分任务；实际筛选与原子领取由你的任务服务实现。

### 获取接口响应

正式接口支持 `success` / `data` 包装的扁平任务列表：

```json
{
  "success": true,
  "data": [
    {
      "id": 43920,
      "title": "示例任务-43920",
      "num": 30000,
      "actual_num": 5,
      "type": "data.prepare",
      "client": "1|",
      "address": "全部",
      "referer": "",
      "url": "https://example.invalid/item?id=43920",
      "sleep": "18-22",
      "uv": 3,
      "pv": 1,
      "param": "",
      "username": "operator",
      "huichuan": "on",
      "click_rate": 100,
      "click_url": "",
      "jstext": "",
      "tr": 1380,
      "tn": 5,
      "dsp": 0,
      "click": 0
    }
  ]
}
```

- `success: true` 时读取 `data` 数组，每个元素是一条父任务；`[]` 或 `null` 表示暂无任务。
- `{"success":false,"data":[],"message":"没有可用任务"}` 也是正常暂无任务：不报获取错误、不进入失败退避、不增加任务/UV失败数，按 `max(空任务轮询间隔, 获取任务间隔)` 继续获取；保留已有计数与消费者，后续有任务时自动恢复。识别依据是布尔 `false` 与空数组，不依赖 `message` 文本或语言。
- `success: false` 但 `data` 不是空数组、非布尔成功标志、缺失 `data`、非数组/非 null 的 `data` 走获取失败与退避，不把包装对象入队，也不记录响应正文或服务端错误消息。
- `id` 支持非空字符串或 64 位整数；例如数字 `43920` 规范为引擎标识 `"43920"`，保留原始业务数据中的数字类型。
- `type` 原样保留；根 `uv: 3` 表示该父任务有 3 个 UV，父任务统计和可选回调仍仅一次。
- 没有 `payload` 字段的扁平记录整体克隆到 `TaskItem.Payload`，上例所有字段及未知扩展字段均完整保留，中文、空串及 JSON 类型不变。`num`、`actual_num` 不作为队列容量或重复次数；`sleep`、`pv`、`click_rate`、`jstext` 等仅保留为业务数据，不在解析阶段转为等待、访问、点击或脚本执行。
- 兼容原有显式 `payload` 格式；有该字段时仍使用其原值，包括显式 `null`。

原有单个任务示例：

```json
{
  "id": "task-001",
  "type": "order.sync",
  "payload": {
    "orderId": "SO-2026-001"
  }
}
```

也支持上述对象组成的 JSON 数组。无任务时返回 `204 No Content`、JSON `null` 或 `[]`。`id` 为非空字符串或 64 位整数；显式 `payload` 是任意 JSON 数据，缺省时将整条任务对象作为业务数据保存。JSON 属性名大小写不敏感。

成功领取后按主页获取任务间隔继续拉取，队列满时等待消费者释放容量。空任务等待 `max(空任务轮询间隔, 获取任务间隔)`；网络、HTTP 状态或 JSON 解析错误会记录错误类型，等待 `max(指数退避, 获取任务间隔)`，其中指数退避部分最长 30 秒。

### 单任务多个 UV

UV 数量来自**每个返回任务本身**，不是全局固定次数：

```json
{
  "id": "task-with-uv",
  "type": "visit",
  "uv": 3,
  "payload": { "businessId": "B-001" }
}
```

支持根 `uv`、根 `uvCount`、`payload.uv`、`payload.uvCount`，按此优先级选取，名称大小写不敏感。接受 `1..100000` 的整数或整数字符串；全部缺省按 1 次处理。被选中的显式值如 `null`、0、负数、小数或非数字均判为取任务解析失败，不静默改成 1。

例如 `uv:3`：同一消费者执行 **UV1 → UV等待 → UV2 → UV等待 → UV3 → 一次父任务回调**。每个 UV 独立取 IP、取设备，然后调用本地处理器或显式配置的执行接口；两者均未配置时，仅完成资源准备，不发执行 POST，日志明确标记此路径。一个 UV 失败仍继续其余 UV，父任务只要有一个 UV 失败就记任务失败。主页“已获取/成功/失败”按父任务计数，UV 单独计数。停止时已完成 UV 指标保留，中断的父任务不制造完成回调。

每次多 UV 执行请求携带原任务与 `context.uvIndex`（从1开始）、`context.uvCount`。**执行服务每次 POST 只执行这一个 UV，不应再按 `uv` 循环一次**；建议以 `(task.id, context.uvIndex)` 作为 UV 级幂等键，父任务回调仍按 `taskId` 幂等。单 UV 未配置辅助接口且倍率为1时仍省略 context，兼容原协议。

### 处理接口请求

消费者把完整任务 JSON POST 到处理接口。**HTTP 2xx 就记成功，其他状态或请求异常记失败**，不会进一步判断响应体中的业务状态字段。业务系统若使用 `200 + { success: false }`，应定制消费者逻辑或让接口返回相应失败状态。

消费者失败互相隔离，单个任务失败不会中断其他任务。

### IP / 设备上下文

辅助接口支持任意 JSON（对象、数组、字符串、数值等），非 JSON 正文作为字符串保留。每个 UV 按 IP → 设备顺序 GET；辅助接口失败会使该次 UV 失败，其余 UV 继续，父任务最终记失败并按原配置回调。演示模式不访问辅助 HTTP 接口。

配置辅助接口、倍率不为 1 或任务有多个 UV 时，执行请求额外包含 `context`；`id/type/payload` 保持不变。多 UV 还携带归一化后的根 `uv` 以及 `context.uvIndex/uvCount`；单 UV 不添加这两个 context 字段。默认单 UV 未配置且倍率为 1 时省略 `context`，兼容旧服务：

```json
{
  "id": "task-001",
  "type": "order.sync",
  "payload": { "orderId": "SO-2026-001" },
  "context": {
    "multiplier": 2,
    "ip": { "address": "192.0.2.10" },
    "device": { "id": "device-001", "platform": "windows" },
    "configVersion": 3
  }
}
```

辅助结果通过 `task.Context` 交给 HTTP 执行服务或本地处理器。桌面 Playwright 开启代理模式时，会用当次 UV 的 IP 接口结果启动带代理的 Chromium。

### 结果回调请求

```json
{
  "taskId": "task-001",
  "success": true,
  "error": null,
  "consumerId": 2,
  "finishedAt": "2026-12-03T02:00:00+00:00"
}
```

多 UV 父任务额外上报 `uvCount`、`uvSucceeded`、`uvFailed`，例如 3 次中失败 1 次：

```json
{
  "taskId": "task-with-uv",
  "success": false,
  "error": "HttpRequestException",
  "consumerId": 2,
  "finishedAt": "2026-12-03T02:00:00+00:00",
  "uvCount": 3,
  "uvSucceeded": 2,
  "uvFailed": 1
}
```

单 UV 回调不添加这些汇总字段。失败时 `error` 为首个失败 UV 的异常类型名，不包含接口响应正文或凭证。回调失败仅记录日志，不改写处理成功/失败计数，不重复执行任务。消费者在等待回调时仍占用一个并发槽。

## 本地 HTTP 联调

项目包含 [示例 API](<samples/AutoMan.SampleApi/Program.cs>)，无额外 NuGet 依赖：

```powershell
dotnet run --project samples/AutoMan.SampleApi --urls http://127.0.0.1:5187
```

桌面端取消演示模式并填写：

```text
任务获取接口：http://127.0.0.1:5187/tasks/next
任务处理接口：http://127.0.0.1:5187/tasks/execute
结果回调接口：http://127.0.0.1:5187/tasks/result
并发消费者：4
```

启动时内置 40 个任务，每个耗时约 1.2 秒，每第 10 个任务故意失败，用于验证失败隔离。全部处理后预期 **成功 36，失败 4**。可以检查服务状态、回调结果或补充任务：

```powershell
Invoke-RestMethod http://127.0.0.1:5187/
Invoke-RestMethod http://127.0.0.1:5187/tasks/results
Invoke-RestMethod http://127.0.0.1:5187/tasks/seed -Method Post
```

验证多 UV 可显式启动独立样例：

```powershell
dotnet run --project samples/AutoMan.SampleApi -- --urls http://127.0.0.1:5187 --SeedCount 10 --UvsPerTask 3 --SampleDelayMs 40
```

预期 10 个父任务回调（9 成功 / 1 失败），30 次 UV 执行（27 成功 / 3 失败）；每个执行观察包含 UV 索引，幂等键按父任务 + UV 索引区分。上述开关仅配置样例返回的数据，不是桌面全局 UV 参数。

示例 API 仅使用内存队列；重启恢复初始数据，GET 会直接出队，不实现任务租约或崩溃恢复。

## 自定义本地消费逻辑

正式桌面模式未配置 `ExecuteUrl` 时用 Playwright 执行网页任务。要修改页面操作和成功条件，请编辑 `src/AutoMan.Desktop/Services/ChromiumTaskExecution.cs` 的 `ExecuteAsync`。页面以 HTTP 2xx 响应打开并触发 `DOMContentLoaded` 后，按任务的 `sleep` 停留，再完成本次 UV。每路消费者复用自己的 Playwright 驱动，每次 UV 使用独立的浏览器 Context。关闭代理模式时，每条父任务启动一个 Chromium。配置了 `ExecuteUrl` 的桌面会话走 HTTP 执行。

`sleep` 支持数字 `18`、字符串 `"18"` 或区间 `"18-22"`，单位为整秒。每次 UV 从区间两端之间随机取一个包含端点的整数。省略、空值和空字符串按 0 秒处理，格式错误时该次 UV 记失败。停止任务可以取消停留。

桌面程序通过 `appsettings.json` 里的 `Application.ChromiumExecutablePath` 使用指定的 `chrome.exe`。修改路径后重新启动应用。

在 `ChromiumTaskExecution.cs` 的 `ConfigureBrowserLaunch` 中设置 `options.Args` 等进程启动参数。Chromium 首次启动或恢复重启时调用该方法，使用当次 UV 的数据。每次 UV 创建新 Context 前调用 `ConfigureBrowserContext`，可以设置 `HasTouch`（默认开启）、视口或代理。两个方法都能读取 `task.Payload`（任务数据）、`task.Context?.Device`（设备接口结果）和 `task.Context?.Ip`（IP 接口结果）。

主页的 **代理模式** 和 **隐藏模式** 默认关闭，修改保存后从下一条父任务生效。代理模式使用设置页的 IP 接口，每次 UV 单独启动 Chromium 并使用该次返回的代理。支持代理 URL、`主机:端口` 或 `{"ip":"192.0.2.10","port":8080}`，也支持 `data` 包装。IP 接口没有提供可用的代理时，该次 UV 记失败。隐藏模式以无头方式启动 Chromium。

如果希望直接在客户端执行其他 C# 业务，可实现 `ITaskProcessor`，再替换容器中的 `ITaskRunnerFactory`。构造注入业务处理器（此示例中的处理器实例由各消费者共享）：

```csharp
using AutoMan.Core;
using AutoMan.Desktop.Services;

public sealed class BusinessProcessor : ITaskProcessor
{
    public async Task ProcessAsync(TaskItem task, CancellationToken cancellationToken)
    {
        // 在此依据 task.Type 和 task.Payload 分派业务，真实实现应支持幂等和取消。
        await Task.Delay(500, cancellationToken);
    }
}

public sealed class BusinessRunnerFactory(BusinessProcessor processor, RuntimeOptionsStore runtimeOptions) : ITaskRunnerFactory
{
    public TaskRunner Create(RunnerOptions options) => new(options, processor: processor, runtimeOptions: runtimeOptions);
}

// 在 App.RegisterTypes 中替换默认 factory 注册：
// containerRegistry.RegisterSingleton<BusinessProcessor>();
// containerRegistry.RegisterSingleton<ITaskRunnerFactory, BusinessRunnerFactory>();
```

核心支持注入本地处理器，处理器抛出异常时该次 UV 记失败。独立使用核心且省略执行接口、处理器时，每次 UV 只做资源准备和节奏控制。可选的结果回调每条父任务发送一次。

## 可靠性语义

- 一个生产者 + 可配置的 N 个异步消费者，不为每个任务创建专用线程。
- 队列容量限制的是客户端等待队列，不限制接口单次返回的 JSON 批次数量；服务端应限制批量大小。当前批次在内存中解析，可能有尚未入队的已领取任务。
- “已获取”包含当前批次已领取但尚未入队的任务；“等待中”仅指队列内的任务。
- 停止采用立即取消而非清空队列后停止；取消不计成功或失败，日志记录剩余未完成数。下次开始创建全新队列和统计。
- 客户端对执行失败和回调失败均不自动重试，以避免重复业务副作用。获取请求失败会自动重试。
- HTTP 请求取消并不等于服务端业务一定回滚；执行接口应通过 `(任务ID, UV索引)` 保证 UV 级幂等，回调按父任务 ID 幂等。
- 生产环境由任务服务实现原子领取、租约/超时回收、确认和失败重试。特别是 GET 已在服务端出队、但响应在网络中丢失的情况，也需要服务端回收保障。本项目不宣称 exactly-once。
- 日志仅展示最近 1000 条；高吞吐时会合并省略部分显示日志，不影响任务执行。统计每 200ms 刷新，不在后台线程直接操作 WPF 控件。

## 配置与结构

配置分为**应用级默认配置**和**用户级覆盖配置**：

| 层级 | 文件位置 | 内容与写入规则 |
| --- | --- | --- |
| 应用级 | 程序目录的 [appsettings.json](<src/AutoMan.Desktop/appsettings.json>) | `Application.Logging` 放日志级别、保留文件数、大小和缓冲设置；`Runner` 放任务运行默认值。构建时复制到输出目录，程序与界面均只读。 |
| 用户级 | `%LOCALAPPDATA%\AutoMan\appsettings.user.json` | `Runner` 下仅保存界面可编辑选项中**与应用默认值不同**的字段；不包含 `Application` 节。每个 Windows 用户独立保存，不修改程序目录。 |

加载顺序为 **内置默认值 → 应用级 Runner → 用户级 Runner**。应用级固定设置只从应用文件加载，用户文件里的 `Application` 节会被忽略。启动时捕获应用默认值，程序升级后未被用户覆盖的字段会采用新默认；文件外部改动需重启加载，不启用文件监视。

例如，用户只改了名称与获取间隔时，独立用户文件为：

```json
{
  "Runner": {
    "TaskName": "商品浏览",
    "FetchIntervalMs": 200
  }
}
```

- 每次有效修改在应用前保存（约 400ms 去抖，关闭/开始时会刷新待应用草稿），同目录临时文件写入后替换目标文件；保存失败保留上一版有效快照、版本和事件状态。
- 将选项改回应用默认值后，对应用户覆盖字段自动移除；无需把完整应用配置复制给每个用户。
- 初次启动若只有旧版用户配置，会自动迁移为新的覆盖文件；原旧文件保持原样。新用户文件存在后优先使用它，即使损坏也不会重新套用旧配置。
- 应用 Runner 缺失时使用内置值；应用层格式/数值无效时整体回退内置 Runner，再加载用户层。用户层无效时整体回退应用 Runner，并记录仅含异常类型的告警，原文件保留以便修复。
- Token 继续仅保留当前窗口会话；应用、用户和旧格式文件中的 Token 字段均不加载，也不写入用户文件或临时文件。接口 URL 会作为配置保存，请使用不含凭证的地址。
- 应用日志配置由 [应用配置加载器](<src/AutoMan.Desktop/Configuration/ApplicationConfiguration.cs>) 在 Serilog 初始化前读取、校验，不接受用户层覆盖。

```text
PrismApplication → DryIoc 单例
  ├─ MainWindow(MainViewModel) → 主页实时参数 / 指标 / 日志
  ├─ SettingsView(SettingsViewModel) → 其他设置草稿 / 去抖校验
  ├─ ApplicationSettings → ISettingsService.Save → RuntimeOptionsStore.Update
  │                     └─ IEventAggregator(SettingsChangedEvent) → 主页配置版本通知
  ├─ ITaskExecutionService → ITaskRunnerFactory(shared store) → TaskRunner
  │                                                       └─ 每请求 / 每任务捕获快照
  └─ Serilog.ILogger → Async → File；Dispatcher → UI 快照合并 / 批量刷新
```

- [容器与日志启动](<src/AutoMan.Desktop/App.xaml.cs>)：注册单例服务、UI Dispatcher、ViewModel、窗口；窗口和依赖均由 DryIoc 解析。
- [桌面界面](<src/AutoMan.Desktop/MainWindow.xaml>)：导航、主页实时配置、指标与虚拟化日志。
- [设置页](<src/AutoMan.Desktop/Views/SettingsView.xaml>) / [设置 VM](<src/AutoMan.Desktop/SettingsViewModel.cs>)：独立草稿、400ms 自动应用、内联校验；当前只展示任务获取、IP 与设备接口等保留项。
- [共享配置](<src/AutoMan.Desktop/Configuration/ApplicationSettings.cs>) / [Prism 事件](<src/AutoMan.Desktop/Configuration/SettingsChangedEvent.cs>)：保存事务、调度锁定与主页通知。
- [动态配置存储](<src/AutoMan.Core/RuntimeOptionsStore.cs>)：原子版本/配置/更新信号、防御副本；调用者须维持当前调度模式所需必填接口约束。
- [ViewModel](<src/AutoMan.Desktop/MainViewModel.cs>)：Prism 可绑定状态和命令，构造注入运行/配置/日志服务，不直接实例化引擎。
- [运行服务](<src/AutoMan.Desktop/Services/TaskExecutionService.cs>)：会话并发启动保护、取消/释放、后台事件和结构化日志。
- [引擎工厂](<src/AutoMan.Desktop/Services/TaskRunnerFactory.cs>)：隔离引擎创建与替换扩展点。
- [设置服务](<src/AutoMan.Desktop/Services/JsonSettingsService.cs>)：应用/用户分层加载、旧配置迁移、最小覆盖保存、白名单 DTO 与临时文件替换，排除 Token。
- [分层配置测试](<tests/AutoMan.Desktop.Tests/LayeredSettingsTests.cs>)：覆盖优先级、默认值继承、独立日志设置、迁移、损坏回退和保存失败事务。
- [窗口代码](<src/AutoMan.Desktop/MainWindow.xaml.cs>)：日志跟随滚动、主题与异步关闭桥接，保留空闲关闭的重入保护。
- [核心引擎](<src/AutoMan.Core/TaskRunner.cs>)：生产者、有界队列、并发消费者、超时和回调。
- [运行配置](<src/AutoMan.Core/RunnerOptions.cs>)：配置定义与校验。
- [任务模型](<src/AutoMan.Core/Models.cs>)：任务、结果及统计快照。
- [核心测试项目](<tests/AutoMan.Core.Tests/AutoMan.Core.Tests.csproj>)：不依赖第三方测试框架的可执行测试。

## 日志与运行目录

默认配置目录为 `%LOCALAPPDATA%\AutoMan`，日志在其 `logs` 子目录。可在启动前设置 `AUTOMAN_DATA_DIR` 指向独立目录，便于测试、不同实例或便携部署；当前桌面测试均使用独立目录，保留用户原配置。

```powershell
$env:AUTOMAN_DATA_DIR = 'D:\AutoManData'
dotnet run --project src/AutoMan.Desktop -c Release
```

- 日志格式为 JSON Lines，包含 `Timestamp`、`Level`、`MessageTemplate`、`Properties`，便于检索和导入日志系统。
- 运行记录包含 `SessionId`、`ConsumerCount`、`DemoMode`，结束记录包含父任务获取/成功/失败/队列/活动数、`UvSucceeded/UvFailed/UvActive` 与取消状态。
- 默认按天和每 20 MiB 滚动，最多保留 14 个文件（**不是保证保留 14 天**）。级别、大小、保留数由应用级 `Application.Logging` 配置。
- 默认异步缓冲最多 10000 条，可通过应用级 `BufferSize` 调整，采用非阻塞模式；磁盘较慢且持续超量时可丢弃文件日志，不作为任务审计凭证。
- UI 缓存最多 2000 条、每 200ms 最多追加 250 条、仅保留最近 1000 条。界面日志省略不改变任务执行与统计。
- 不记录 Bearer Token、完整 URL、请求/响应正文或完整异常消息；记录异常类型。
- 点击“清空”只清空界面，不删除文件。正常关闭等待引擎退出，然后刷新并关闭 Serilog；强制结束进程不保证缓冲落盘。

## 验证与发布

```powershell
# 编译全部项目
dotnet build AutoMan.sln -c Release

# 核心自动化测试（进程非零退出表示失败）
dotnet run --project tests/AutoMan.Core.Tests -c Release

# 桌面服务测试：设置事务/事件/冻结/去抖、脱敏、会话生命周期与竞争
dotnet run --project tests/AutoMan.Desktop.Tests -c Release

# 桌面交互：隔离配置、无效输入、开始/停止/重启/关闭、Serilog 落盘与刷新
powershell -ExecutionPolicy Bypass -File tests/desktop-smoke.ps1 -CapturePreview

# 示例 API 真实 HTTP 并发测试
powershell -ExecutionPolicy Bypass -File tests/http-smoke.ps1

# 完整桌面 + API 联调：40 个任务，36 成功 / 4 失败，4 路并发，UI 与日志一致
powershell -ExecutionPolicy Bypass -File tests/desktop-http-smoke.ps1

# 正式模式不配置 ExecuteUrl：4 条 Chromium 任务访问本地页面并通过回调上报
powershell -ExecutionPolicy Bypass -File tests/desktop-http-smoke.ps1 -WithoutExecuteUrl

# 单任务多UV：实际鼠标点击左侧文字切页、获取/UV间隔热更新、10父任务/30UV、单会话
# 鼠标模式需要活动且未锁屏的交互桌面；远程后台/CI可显式使用UI Automation Invoke
powershell -ExecutionPolicy Bypass -File tests/desktop-uv-smoke.ps1
powershell -ExecutionPolicy Bypass -File tests/desktop-uv-smoke.ps1 -UseInvokeNavigation

# 桌面运行中热更新：切换任务/IP/设备/回调接口，调倍率与间隔，验证原队列和单会话
powershell -ExecutionPolicy Bypass -File tests/desktop-live-smoke.ps1

# 当前同类发布：框架依赖目录，需要目标机 .NET 10 Desktop Runtime
dotnet publish src/AutoMan.Desktop -c Release --self-contained false -o artifacts/app

# 发布 Windows x64 自包含目录（目标电脑无需预装运行时）
dotnet publish src/AutoMan.Desktop -c Release -r win-x64 --self-contained true -o artifacts/publish/win-x64
```

当前分层配置功能仅更新源码并在开发机直接构建测试，按要求不重新发布或打包。Release 构建 **0 警告 / 0 错误**，**41/41 核心测试、18/18 桌面服务测试**通过。新增任务响应信封的数字 ID、扁平字段完整保留、Payload 生命周期、UV 父任务计数、空列表、旧格式兼容，以及 42 种非法响应的原子拒绝与恢复测试。补充 `success:false + data:[]` 的正常空任务轮询、间隔、计数保留、自动恢复及失败退避重置测试。补充无 `ExecuteUrl` 的正式模式加载/保存/重启/启动、最小获取链路、多 UV 准备与间隔取消测试；真实桌面无执行地址回归通过 40 次资源准备与可选回调，未发执行 POST；旧显式执行地址链路仍为 40 任务 / 36 成功 / 4 失败。新增验证应用默认值与用户覆盖优先级、最小差异保存、恢复默认值、原应用文件字节不变、旧配置迁移、Token 排除、无效配置独立回退、应用日志参数校验，以及保存失败不发布版本/事件。

开发版真实桌面测试已通过修改后的独立用户文件保存、应用文件哈希不变、运行中名称更新、页面切换保留与关闭重开恢复；本页预览已更新。真实 HTTP 热更新重新通过 **4 路消费者、40 次回调 / 36 成功 / 4 失败、同一会话**；多 UV 回归重新通过 **10 父任务 / 30 UV、父任务 9 成功 / 1 失败、UV 27 成功 / 3 失败**，导航使用显式 Invoke。证据：[热更新结果](<artifacts/test-data/live-desktop-63ef15e84a5d4e63b7acaa3a7b1ca277/run-summary.json>)、[多 UV 结果](<artifacts/test-data/uv-desktop-3334562f60604c56976ba5f5b9e98feb/run-summary.json>)。

前一轮已发布版本验证：Release 构建 **0 警告 / 0 错误**，**27/27 核心测试、13/13 桌面服务测试**通过（含 UV 别名/非法输入、逐 UV 辅助资源、混合失败汇总、取消、父快照、正间隔动态重算、设置保存事务、Prism 通知、STA Dispatcher 去抖、旧版本事件保护）。发布产物通过主页实时参数校验、运行中设置导航/结构参数锁定、开始/停止/重启、运行中及空闲关闭、日志落盘和退出刷新测试；该轮预览曾取自发布产物（当前图片已更新为开发版）。

真实热更新联调在 **2 路、4 路消费者**下分别通过：旧执行请求以测试 gate 保持在途，在 UI 中切换任务获取/执行/回调/IP/设备五个接口及轮询参数，再在主页更新倍率/间隔；原队列、已获取任务和累计统计保留。两组均 **40 次回调 / 36 成功 / 4 失败**，旧任务分别回调 v1 **2 / 4 次**，新任务回调 v2 **38 / 36 次**；上下文的 IP/设备 phase、配置版本与执行/回调地址匹配，最大并发仍为 **2 / 4**。日志中每次仅一个 `SessionId`、一组 started/completed，桌面正常退出码为 0。最终 **发布目录**另行通过 2 路与 4 路同等热更新测试；原有 HTTP 联调与示例 API 并发测试也通过。

新增多 UV 联调在开发产物与最终发布目录均验证 **10 个父任务 / 30 次 UV**，父任务 **9 成功 / 1 失败**、UV **27 成功 / 3 失败**；IP 和设备请求各30次，每个父任务只有一次汇总回调，最大并发2、同一Session、桌面退出码0。主页热更新后持久配置为获取60ms、UV80ms。完整联调以显式 `-UseInvokeNavigation` 执行，六次导航均验证实际页可见性；另有四次真实鼠标文字区域点击成功证据，后续重复鼠标测试出现前台窗口激活异常，未宣称完整三轮鼠标测试通过。

联调脚本通过 `--LiveTestHold true` 显式启用样例测试 gate，完成 UI 修改后调用 `/testing/release` 放行；日常样例不启用 gate。脚本使用独立端口、独立数据目录，只清理自身启动的进程。测试证据保存在各自的 `artifacts/test-data` 子目录，未打入运行包。

发布目录中运行 `AutoMan.exe`。项目没有添加自动提交或推送操作。
