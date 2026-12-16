# 代理 IP 适配

在现有设置页的 **IP 接口** 填写供应商的 HTTP(S) GET 地址，然后在工作台开启 **代理模式**。每条父任务使用开始执行时的 URL，每次 UV 独立取一次代理。解析成功后，任务和 Chromium 都从 `task.Context.Ip` 读取统一的结果。

```json
{"server":"http://192.0.2.10:8080","username":"demo","password":"example"}
```

`server` 包含协议、主机和端口。接口提供代理认证时，返回 `username` 和 `password`。C# 本地处理器可以调用 `task.Context?.Ip?.Deserialize<ProxyEndpoint>()`。`ProxyEndpoint` 位于 `AutoMan.Core.ProxyManagement` 命名空间。

未匹配专用规则的 URL 使用通用解析。支持代理 URL、`主机:端口`、按换行、逗号或分号分隔的文本列表、JSON 字符串、对象与数组，以及常见的 `data`、`proxy`、`list`、`result` 等包装。代理协议支持 `http`、`https` 和 `socks5`，未指定时使用 `http`。每次选取第一条可解析的代理。无可用代理、请求失败或供应商返回失败状态时，该次 UV 记失败。

## 真实 IP 与 IP 详情

工作台的 **真实 IP** 和 **IP 详情** 默认关闭，从下一条父任务生效。代理模式下开启 **真实 IP** 时，优先使用供应商返回的真实 IP。供应商缺少该字段时，通过当前代理查询出口 IP。任务通过 `task.Context.Ip.realIp` 读取结果。

**IP 详情** 可用于直连和代理。每次正式任务执行 UV 时，通过该 UV 的连接方式同时请求指定的五个查询地址。程序采用首个具备有效 IP 和归属地或网络信息的响应，取消其余请求。只有 IP 可用时仍会展示出口 IP。全部接口失败时，任务继续运行。演示模式继续使用内置数据。

任务统一通过 `task.Context.IpDetails` 读取出口 IP、归属地、运营商及代理供应商提供的过期时间。代理模式下详情也可通过 `task.Context.Ip.details` 读取。工作台展示最近一次查询到的详情，到期时间按本地时区显示。

品赞的 `service.ipzan.com/core-extract` 在开启任一选项时请求 `format=json`，在开启 **真实 IP** 时同时请求 `realIp=1`。品赞适配器检查这两个参数，补齐缺项并纠正错误或重复的值。程序从选中的代理记录读取 `real_ip`、`net` 和以毫秒表示的 Unix 时间戳 `expired`。供应商缺少这些字段时，任务可以继续使用可用的代理地址。

## 为指定 URL 配置规则

供应商使用自定义字段时，在 `%LOCALAPPDATA%\AutoMan\ProxyManagement\providers.json` 添加规则。若设置了 `AUTOMAN_DATA_DIR`，使用该数据目录下的 `ProxyManagement\providers.json`。保存文件后重启桌面程序。以下地址和字段仅作示例。

```json
[
  {
    "url": "https://provider-a.example/api/proxies",
    "format": "text"
  },
  {
    "url": "https://provider-b.example/api/proxies",
    "format": "json",
    "successPath": "code",
    "successValue": 0,
    "dataPath": "payload.entries",
    "addressField": "proxy.hostName",
    "portField": "proxy.portNumber",
    "schemeField": "proxy.protocol",
    "usernameField": "auth.account",
    "passwordField": "auth.secret",
    "defaultScheme": "http"
  }
]
```

- `url` 包含协议、主机和接口路径。带查询字符串的规则优先匹配完整 URL。省略查询字符串的规则适用于同一接口路径的不同查询参数。
- `format` 可选 `auto`、`text` 或 `json`，默认 `auto`。`dataPath` 从响应根节点定位代理对象或列表，各个 `*Field` 从单条记录定位字段。点号用于分隔嵌套属性。未配置的字段使用常见字段名。
- `successPath` 和 `successValue` 可成对检查供应商业务状态。JSON 数值 `0` 和字符串 `"0"` 分别匹配对应类型。
- `realIpField`、`networkField` 和 `expiresAtField` 可映射供应商的详情字段。到期时间支持 Unix 毫秒时间戳和 ISO 8601 时间。
- `jsonQuery` 配置开启任一选项时所需的 JSON 参数，例如 `{"format":"json"}`。`realIpQuery` 配置开启 **真实 IP** 时的附加参数，例如 `{"realIp":"1"}`。两项均为可选的字符串键值对象。
- 对象的主机字段可返回完整代理 URL。在完整 URL 中提供用户名和密码时，请对其中的特殊字符做 URL 编码。

需要专用行为的供应商各自使用 `Providers` 目录下的独立类。新增适配时继承 `ProxyProvider`，实现该供应商的 URL 匹配、请求调整或响应解析，再在 `ProxyResponseAdapters` 中注册到通用适配器之前。品赞实现在 `Providers/IpzanProxyProvider.cs`。

关闭代理模式时，IP 接口继续作为任务的普通辅助数据来源。此时 `task.Context.Ip` 保留原来的 JSON 或文本内容。
