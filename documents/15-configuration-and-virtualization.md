# 配置、虚拟化与路径转换

[上一章：传输](14-transports.md) | [返回目录](README.md) | [下一章：Guardian](16-guardian-and-threading.md)

TaskForkerLib 可以从 JSON、XML 或 `.config` 文件加载 `GuardConfig`。通信客户端本身不会自动把当前进程迁移到 Wine、WSL、Box64 或 Box86；需要由 `LauncherHost` 根据配置创建新的客户端进程。

## 加载配置

显式加载文件：

```csharp
using TaskForkerLib.Configuration;

GuardConfig config = GuardConfig.Load("taskforker.json");
```

交给 builder：

```csharp
await using var server = TaskForker.CreateServer()
    .LoadConfig("taskforker.json")
    .RegisterService<IMyService>("my.service", service)
    .Build();

await using var client = TaskForker.CreateClient()
    .LoadConfig("taskforker.json")
    .Build();
```

不调用 `LoadConfig` 时，`Build()` 会执行默认配置发现。Launcher 同样支持：

```csharp
LauncherHost launcher = TaskForker.CreateLauncher("taskforker.json");
```

## 配置发现顺序

`ConfigLoader.Load(path)` 按以下顺序查找：

1. 调用方显式传入且实际存在的 `path`；
2. 当前工作目录的 `.config`；
3. 当前工作目录的 `taskforker.config`；
4. 当前工作目录的 `TaskForkerLib.config`；
5. 当前工作目录的 `taskforker.json`；
6. 当前工作目录的 `config.json`；
7. `AppContext.BaseDirectory/taskforker.config`；
8. `AppContext.BaseDirectory/.config`；
9. `AppContext.BaseDirectory/TaskForkerLib.config`；
10. `AppContext.BaseDirectory/taskforker.json`；
11. `AppContext.BaseDirectory/config.json`；
12. `AppContext.BaseDirectory/<EntryAssemblyName>.config`；
13. 目标目录中按名称排序的其他 `*.config`。

如果没有任何文件存在，返回全部默认值的 `GuardConfig`，不会报错。

工作目录和应用基目录可能不同。服务、GUI、测试运行器或快捷方式启动应用时，建议显式传绝对配置路径，避免当前目录中的同名文件意外遮蔽部署配置。

文件扩展名不决定格式。加载器读取内容后：

- 第一个非空字符是 `<`：按 XML 解析；
- 否则：按 JSON 解析。

`GuardConfig.Save(path)` 始终写 JSON，即使文件扩展名是 `.config`。

## 完整 JSON 基线

以下模板列出当前 `GuardConfig` 的全部 JSON 键和默认值：

```json
{
  "server": {
    "endpoint": "taskforker://localhost/default",
    "transport": "auto",
    "max_clients": 64,
    "runtime_paths": {}
  },
  "client": {
    "server_endpoint": "taskforker://localhost/default",
    "transport": "auto",
    "needs_windows_vm": false,
    "needs_x64_vm": false,
    "needs_linux_vm": false,
    "needs_x86_vm": false,
    "auto_terminate_on_lost": true,
    "reconnect_enabled": false,
    "reconnect_interval_ms": 3000,
    "reconnect_max_attempts": 5
  },
  "launcher": {
    "wine_path": "",
    "wine_arch": "win64",
    "wine_prefix": "",
    "box64_path": "",
    "box86_path": "",
    "wsl_path": "",
    "wsl_distribution": "",
    "guest_root": "",
    "host_root": "",
    "box64_args": "",
    "env_vars": {
      "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT": "1"
    },
    "client_executable": "",
    "client_args": "",
    "server_runtime_paths": {}
  },
  "guardian": {
    "environment_handshake_timeout_ms": 5000,
    "heartbeat_interval_ms": 1000,
    "dead_threshold_ms": 3000,
    "enable_reconnect": false,
    "restart_client_on_loss": true,
    "restart_max_attempts": 5,
    "restart_initial_delay_ms": 250,
    "restart_max_delay_ms": 5000,
    "restart_backoff_factor": 2.0,
    "restart_startup_grace_ms": 500
  },
  "remoting": {
    "known_simple_types": [],
    "proxy_cache_enabled": true,
    "max_in_flight_calls": 1024
  }
}
```

JSON 中显式写出 `env_vars` 时，应把仍需要的默认项也保留在对象中。

## 配置项状态

### 服务端

| 键 | 默认值 | 当前行为 |
|---|---:|---|
| `server.endpoint` | `taskforker://localhost/default` | `ServerGuardian.StartAsync` 的默认 endpoint |
| `server.transport` | `auto` | 未显式 `UseTransport` 时选择传输 |
| `server.max_clients` | `64` | accept 上限；大于 1 时 Auto 排除 Shared Memory |
| `server.runtime_paths` | `{}` | 服务端权威运行时路径，并通过环境握手下发 |

### 客户端

| 键 | 默认值 | 当前行为 |
|---|---:|---|
| `client.server_endpoint` | 默认 endpoint | `ClientGuardian.StartAsync` 使用 |
| `client.transport` | `auto` | 未显式 `UseTransport` 时选择传输 |
| `client.needs_windows_vm` | `false` | 非 Windows 主机上请求 Wine |
| `client.needs_linux_vm` | `false` | Windows 主机上请求 WSL |
| `client.needs_x64_vm` | `false` | 当前进程非 x64 时请求 Box64 |
| `client.needs_x86_vm` | `false` | 当前进程非 x86 时请求 Box86 |
| `client.auto_terminate_on_lost` | `true` | 服务端丢失后终止客户端进程 |
| `client.reconnect_enabled` | `false` | **当前仅加载，未接入重连逻辑** |
| `client.reconnect_interval_ms` | `3000` | **当前仅加载，未接入重连逻辑** |
| `client.reconnect_max_attempts` | `5` | **当前仅加载，未接入重连逻辑** |

### Launcher

| 键 | 默认值 | 当前行为 |
|---|---:|---|
| `launcher.wine_path` | `""` | Wine 显式文件或目录 |
| `launcher.wine_arch` | `win64` | 启动时设置 `WINEARCH` |
| `launcher.wine_prefix` | `""` | 启动时设置 `WINEPREFIX`，也用于路径转换 |
| `launcher.box64_path` | `""` | Box64 显式文件或目录 |
| `launcher.box86_path` | `""` | Box86 显式文件或目录 |
| `launcher.wsl_path` | `""` | `wsl`/`wsl.exe` 显式文件或目录 |
| `launcher.wsl_distribution` | `""` | WSL `--distribution` 参数和 UNC 路径 |
| `launcher.host_root` | `""` | 显式宿主路径根 |
| `launcher.guest_root` | `""` | 显式来宾路径根 |
| `launcher.box64_args` | `""` | 插入 Box64 后、被执行程序前的参数 |
| `launcher.env_vars` | invariant globalization | 注入子进程的环境变量 |
| `launcher.client_executable` | `""` | 要启动的客户端程序；重启策略也使用它 |
| `launcher.client_args` | `""` | 客户端参数字符串 |
| `launcher.server_runtime_paths` | `{}` | 已获得或部署时写入的服务端运行时路径副本 |

### Guardian

| 键 | 默认值 | 当前行为 |
|---|---:|---|
| `guardian.environment_handshake_timeout_ms` | `5000` | Ready/Ack 环境握手上限 |
| `guardian.heartbeat_interval_ms` | `1000` | Ping 周期 |
| `guardian.dead_threshold_ms` | `3000` | 距最后 Pong 超过该值则判定失联 |
| `guardian.enable_reconnect` | `false` | **当前仅加载，未接入客户端重连逻辑** |
| `guardian.restart_client_on_loss` | `true` | 服务端异常失去客户端后尝试重启 |
| `guardian.restart_max_attempts` | `5` | 重启尝试上限，运行时至少为 1 |
| `guardian.restart_initial_delay_ms` | `250` | 第一次尝试前延迟，运行时至少为 0 |
| `guardian.restart_max_delay_ms` | `5000` | 退避延迟上限 |
| `guardian.restart_backoff_factor` | `2.0` | 指数退避因子，运行时至少为 1 |
| `guardian.restart_startup_grace_ms` | `500` | 等待替代客户端健康的配置基线 |

### Remoting

| 键 | 默认值 | 当前状态 |
|---|---:|---|
| `remoting.known_simple_types` | `[]` | **当前仅反序列化，未接入 `TypeClassifier`** |
| `remoting.proxy_cache_enabled` | `true` | **当前仅反序列化，未改变代理缓存行为** |
| `remoting.max_in_flight_calls` | `1024` | **当前仅反序列化，未实施并发限流** |

“配置类存在属性”不等于运行时已经消费它。当前不要依赖上述未接线字段实现客户端重连、类型白名单或 RPC 限流。

## 完整 XML 基线

XML 加载器支持 `<taskforker>` 根，也支持常见的 `<configuration><taskforker>` 结构。以下模板列出 XML 加载器当前能消费的全部字段：

```xml
<?xml version="1.0" encoding="utf-8" ?>
<configuration>
  <taskforker>
    <server
      endpoint="taskforker://localhost/default"
      transport="auto"
      max_clients="64">
      <runtime_paths>
        <add key="wine" value="/opt/wine/bin/wine" />
        <add key="box64" value="/opt/box64/bin/box64" />
      </runtime_paths>
    </server>

    <client
      server_endpoint="taskforker://localhost/default"
      transport="auto"
      needs_windows_vm="false"
      needs_x64_vm="false"
      needs_linux_vm="false"
      needs_x86_vm="false"
      auto_terminate_on_lost="true"
      reconnect_enabled="false"
      reconnect_interval_ms="3000"
      reconnect_max_attempts="5" />

    <launcher
      wine_path=""
      wine_arch="win64"
      wine_prefix=""
      box64_path=""
      box86_path=""
      wsl_path=""
      wsl_distribution=""
      guest_root=""
      host_root=""
      box64_args=""
      client_executable="dotnet"
      client_args="MyProduct.Client.dll">
      <env_vars>
        <add key="DOTNET_SYSTEM_GLOBALIZATION_INVARIANT" value="1" />
      </env_vars>
      <server_runtime_paths>
        <add key="wsl" value="C:\Windows\System32\wsl.exe" />
        <add key="box86" value="/opt/box86/bin/box86" />
      </server_runtime_paths>
    </launcher>

    <guardian
      environment_handshake_timeout_ms="5000"
      heartbeat_interval_ms="1000"
      dead_threshold_ms="3000"
      enable_reconnect="false"
      restart_client_on_loss="true"
      restart_max_attempts="5"
      restart_initial_delay_ms="250"
      restart_max_delay_ms="5000"
      restart_backoff_factor="2.0"
      restart_startup_grace_ms="500" />
  </taskforker>
</configuration>
```

XML 名称会忽略大小写和非字母数字差异，因此 `max_clients` 和 `maxClients` 都可识别。字段既可写为 section attribute，也可写成同名子元素；map 推荐使用 `<add key="..." value="..." />`。

当前 XML 加载器没有解析 `<remoting>` section。需要保存该 section 时使用 JSON；但前述三个 remoting 字段当前同样尚未接入运行时。

## Builder 覆盖顺序

传输优先级：

1. `.UseTransport(ITransport)`；
2. `.UseTransport(TransportType)`；
3. `server.transport` 或 `client.transport`；
4. 默认 `auto`。

服务端 endpoint：

1. `.UseEndpoint(endpoint)`；
2. `server.endpoint`；
3. `taskforker://localhost/default`。

客户端：

- `ConnectAsync(endpoint)` 使用显式参数；
- `StartAsync()` 使用 `client.server_endpoint`。

## Launcher 的正确使用

只创建 Client Guardian 不会触发进程虚拟化：

```csharp
// 这只创建通信客户端，不会自动重新启动当前进程。
var client = TaskForker.CreateClient()
    .LoadConfig(config)
    .Build();
```

需要由一个宿主或服务端启动配置中的客户端：

```csharp
LauncherHost launcher = TaskForker.CreateLauncher(config);

LauncherInfo info = launcher.GetInfo();
ClientLaunchPlan plan = launcher.CreateLaunchPlan();

Console.WriteLine(info.VirtualEnv.Kind);
Console.WriteLine(plan.DisplayCommandLine);

foreach (var pair in plan.Environment)
    Console.WriteLine($"{pair.Key}={pair.Value}");

Process process = launcher.LaunchClient()
    ?? throw new InvalidOperationException("Client did not start.");
```

等待退出：

```csharp
int exitCode = await launcher.LaunchAndWaitAsync();
```

也可覆盖配置中的程序和参数：

```csharp
ClientLaunchPlan plan = launcher.CreateLaunchPlan(
    exe: "dotnet",
    args: "MyProduct.Client.dll --profile production");
```

`CreateLaunchPlan` 是部署前检查可执行文件、参数、环境变量和模拟链的首选入口。

## 操作系统模拟规则

| 请求 | 宿主 | 结果 |
|---|---|---|
| `needs_windows_vm=true` | Windows | 原生，不加 Wine |
| `needs_windows_vm=true` | Linux/macOS | Wine |
| `needs_linux_vm=true` | Linux | 原生，不加 WSL |
| `needs_linux_vm=true` | Windows | WSL |
| `needs_linux_vm=true` | macOS | 不支持，抛异常 |

以下组合直接拒绝：

```text
needs_windows_vm=true + needs_linux_vm=true
needs_x64_vm=true + needs_x86_vm=true
```

同一目标进程不能同时要求相反的 OS 环境或两种互斥目标架构。

## 架构模拟规则

`needs_x64_vm` 和 `needs_x86_vm` 表示目标程序需要该架构，不表示无条件强制运行模拟器：

- 当前 `ProcessArchitecture` 已是 x64，`needs_x64_vm=true` 不加 Box64；
- 当前已是 x86，`needs_x86_vm=true` 不加 Box86；
- 当前架构不匹配时才加入对应 Box runtime。

Box64 和 Box86 是 Linux runtime。在 Windows 宿主上，它们必须和 WSL Linux 环境组合：

```json
{
  "client": {
    "needs_linux_vm": true,
    "needs_x64_vm": true
  }
}
```

Windows 上只设置 `needs_x64_vm` 或 `needs_x86_vm`、却没有 WSL 环境时，解析器会抛 `PlatformNotSupportedException`。

例如：

| 宿主 | 配置 | 实际 kind |
|---|---|---|
| x64 Linux | Windows + x64 | `Wine` |
| ARM64 Linux | Windows + x64 | `WineBox64` |
| ARM64 Windows | Linux + x64 | `Wsl, Box64` |
| x64 Linux | x86 | `Box86` |

## 启动命令组合顺序

解析后的调用链按以下顺序构造：

1. Box64 或 Box86；
2. Wine；
3. 客户端程序及参数；
4. 若需要 WSL，使用 WSL 包装整个链。

示例：

| kind | 命令形态 |
|---|---|
| `None` | `dotnet client.dll` |
| `Wine` | `wine dotnet client.dll` |
| `Box64` | `box64 dotnet client.dll` |
| `WineBox64` | `box64 wine dotnet client.dll` |
| `Wsl` | `wsl -- dotnet client.dll` |
| `Wsl, Box64` | `wsl -- box64 dotnet client.dll` |

设置 `wsl_distribution` 后：

```text
wsl --distribution Ubuntu-24.04 -- dotnet client.dll
```

`box64_args` 插在 Box64 可执行文件和后续链之间。

## 子进程环境变量

Launcher 把 `launcher.env_vars` 合并到子进程环境中，并按环境 kind 自动加入：

| 条件 | 自动变量 |
|---|---|
| Wine | `WINEPREFIX`、`WINEARCH` |
| Box64 | `BOX64_LOG=0` |
| Box86 | `BOX86_LOG=0` |
| 所有启动计划 | `TASKFORKER_VIRTUAL_ENV=<Base64 JSON>` |

`TASKFORKER_VIRTUAL_ENV` 包含完整 `VirtualEnvironmentInfo`，让客户端进入目标环境后仍能准确知道宿主/来宾映射、runtime 路径和组合 kind。

## 运行时可执行文件查找优先级

对 `wine`、`wsl`、`box64`、`box86`，外层优先级为：

1. `server.runtime_paths[name]`；
2. `launcher.server_runtime_paths[name]`；
3. 对应的 `launcher.wine_path`、`wsl_path`、`box64_path` 或 `box86_path`；
4. 未配置本地路径时，Wine/Box64 专用 detector；
5. 通用 `RuntimeLocator`；
6. 全部失败后保留裸命令名。

`server.runtime_paths` 是当前配置中的权威值，会覆盖 `launcher.server_runtime_paths`。这两层服务端路径只做环境变量展开，不主动验证文件是否存在。

runtime map 建议只使用实现直接查询的规范小写键：

```text
wine
wsl
box64
box86
```

显式 `launcher.*_path` 会作为 `RuntimeLocator` 的首个提示。通用定位器内部继续按以下顺序查找：

1. 显式值本身是文件，或是包含目标程序的目录；
2. 若显式值是命令名，尝试从 `PATH` 找到它；
3. 运行时专用环境变量；
4. 按标准运行时名称搜索 `PATH`；
5. 平台常见 bin 目录。

只有上述步骤全部失败时，解析器才保留展开后的显式字符串，让启动计划给出明确的“找不到最外层 launcher”错误。

未配置 `launcher.*_path` 时：

- Wine detector 依次检查 `WINE`、Wine 固定常见路径、`PATH`；
- Box64 detector 依次检查 `BOX64_PATH`、Box64 固定常见路径、`PATH`；
- detector 未找到时，再进入通用 `RuntimeLocator`；
- WSL 和 Box86 没有单独 detector，直接进入通用 `RuntimeLocator`。

### 专用环境变量

| runtime | 环境变量 |
|---|---|
| Wine | `WINE` |
| Box64 | `BOX64_PATH` |
| Box86 | `BOX86_PATH` |
| WSL | `WSL_PATH`，其次 `WSL` |

### 常见目录

Windows：

```text
Environment.SystemDirectory
%WINDIR%\System32
```

Linux/macOS：

```text
/usr/bin
/usr/local/bin
/opt/bin
/opt/homebrew/bin
/snap/bin
```

Wine detector 还检查 `/opt/wine/bin/wine` 等 Wine 常见路径；Box64 detector 还检查 `/opt/box64/box64` 等路径。

创建启动计划时若最终的最外层启动程序仍找不到，会抛 `FileNotFoundException`。

### Wine prefix 和 WSL distribution

Wine prefix 单独按以下顺序解析：

1. `launcher.wine_prefix`；
2. 环境变量 `WINEPREFIX`；
3. Wine detector 找到的现有 prefix；
4. 当前用户目录下的 `.wine`。

WSL distribution 按以下顺序解析：

1. `launcher.wsl_distribution`；
2. 环境变量 `WSL_DISTRO_NAME`。

这两个值既影响启动参数/环境变量，也影响 `PathConverter` 的路径结果。

## 服务端下发 runtime 路径

每个 `ObjectChannel` 建立时都会双向交换环境描述。服务端把 `server.runtime_paths` 放入自己的描述中；客户端只有在收到描述并完成 ACK 后才发布 `Connected`。

连接后读取：

```csharp
await client.ConnectAsync(endpoint);

foreach (var pair in client.RemoteRuntimePaths)
    Console.WriteLine($"{pair.Key}: {pair.Value}");
```

重要限制：Launcher 为了启动第一个客户端，必须先知道如何启动客户端，因此不会在首次启动前自动联网向服务器获取 runtime 路径。常用部署方式有：

1. Launcher 和服务端读取同一份含 `server.runtime_paths` 的配置；
2. 部署系统把服务端提供的值写入 `launcher.server_runtime_paths`；
3. 已运行客户端收到 `RemoteRuntimePaths` 后，为下一次启动复制到新配置。

```csharp
foreach (var pair in client.RemoteRuntimePaths)
    config.Launcher.ServerRuntimePaths[pair.Key] = pair.Value;

LauncherHost nextLauncher = TaskForker.CreateLauncher(config);
```

不要把环境握手描述成“Launcher 启动前自动联系服务器取 runtime”。

## 判断当前是否处于虚拟环境

```csharp
VirtualEnvironmentInfo current = VirtualEnvironmentContext.Current;

Console.WriteLine(current.Kind);
Console.WriteLine(current.IsVirtualized);
```

检测优先级：

1. 解码 `TASKFORKER_VIRTUAL_ENV`；
2. 若没有有效描述符，再检查 Wine、WSL、Box64、Box86 环境变量。

回退判断依据包括：

- Wine：`WINEPREFIX`、`WINEARCH`、`WINE`、`WINELOADERNOEXEC`；
- WSL：`WSL_DISTRO_NAME`、`WSL_INTEROP`；
- Box64：`BOX64_PATH`、`BOX64_VERSION`；
- Box86：`BOX86_PATH`、`BOX86_VERSION`。

`VirtualEnvironmentContext.Current` 每次访问都会重新检测，不是程序集加载时的一次性快照。

## PathConverter 基本用法

客户端转换自身路径：

```csharp
PathConverter converter = client.PathConverter;

string hostPath = converter.ToHost(guestPath);
string guestPathAgain = converter.ToGuest(hostPath);
```

也可直接使用当前环境：

```csharp
string hostPath = PathConverter.Current.ToHost(path);
```

不在虚拟环境时，两种方法原样返回输入字符串，不做规范化或文件存在性检查。

## 显式根映射

当应用目录在两侧具有稳定挂载点时，优先设置：

```json
{
  "launcher": {
    "host_root": "/srv/taskforker",
    "guest_root": "C:\\taskforker"
  }
}
```

转换：

```text
C:\taskforker\data\a.txt -> /srv/taskforker/data/a.txt
/srv/taskforker/data/a.txt -> C:\taskforker\data\a.txt
```

显式根映射优先于 Wine/WSL 内置规则，并要求输入确实位于配置根下。Windows 风格根按大小写不敏感比较，Unix 风格根按大小写敏感比较。

## Wine 路径规则

有 `WinePrefix=/home/demo/.wine` 时：

| 来宾路径 | 宿主路径 |
|---|---|
| `C:\work\a.txt` | `/home/demo/.wine/drive_c/work/a.txt` |
| `D:\data\a.txt` | `/home/demo/.wine/dosdevices/d:/data/a.txt` |
| `Z:\tmp\a.txt` | `/tmp/a.txt` |

反向转换会把 `drive_c`、`dosdevices/<drive>:` 和 Unix 绝对路径分别映射回 Windows 盘符。宿主绝对路径不在 Wine prefix 的盘符目录内时，默认映射到 `Z:`。

若检测到 Wine 但没有 prefix：

- `HOME` 是 Unix 绝对路径时，尝试推导 `$HOME/.wine`；
- 无法推导时，未知的 `C:` 路径保持原样；
- Unix 绝对路径仍可映射到 `Z:`。

## WSL 路径规则

| WSL 路径 | Windows 宿主路径 |
|---|---|
| `/mnt/c` | `C:\` |
| `/mnt/c/work/a.txt` | `C:\work\a.txt` |

设置 `WslDistribution=Ubuntu-24.04` 后：

```text
/home/demo/a.txt
<->
\\wsl.localhost\Ubuntu-24.04\home\demo\a.txt
```

反向转换也识别旧式：

```text
\\wsl$\Ubuntu-24.04\home\demo\a.txt
```

若 UNC 中的发行版与配置的 `WslDistribution` 不同，转换器保留输入，避免误映射到错误发行版。

## Box64/Box86 路径规则

Box64 和 Box86 只改变 CPU 架构，不改变操作系统路径命名空间。因此只有 Box flag、没有 Wine 或 WSL 时：

```csharp
converter.IsVirtualized // true
converter.ToHost(path)  // 原样
converter.ToGuest(path) // 原样
```

组合环境按 OS 层转换：Wine+Box64 使用 Wine 路径规则，WSL+Box64 使用 WSL 路径规则。

## 服务端转换客户端路径

服务端只有在客户端完成环境 Ready/Ack 后才把它加入 `ConnectedClients`。`ClientConnected` 通过后台 dispatcher 调度，因此 handler 执行前客户端仍可能断开；读取转换器时应处理 `KeyNotFoundException`：

```csharp
server.ClientConnected += (_, clientId) =>
{
    try
    {
        PathConverter converter = server.GetPathConverter(clientId);
        string hostPath = converter.ToHost("C:\\shared\\data.bin");
        Console.WriteLine(hostPath);
    }
    catch (KeyNotFoundException)
    {
        // 连接在事件排队后、handler 执行前已经离开。
    }
};
```

`clientId` 是连接 ID，不是稳定业务身份。客户端断开后再调用 `GetPathConverter(clientId)` 会抛 `KeyNotFoundException`。

客户端若需要检查服务端环境，可读取：

```csharp
VirtualEnvironmentInfo serverEnvironment =
    client.Channel!.RemoteEnvironment;

PathConverter serverConverter =
    client.Channel.RemotePathConverter;
```

默认 Server Guardian 下发的本地描述主要包含 `server.runtime_paths`。服务端转换客户端路径应使用 `ServerGuardian.GetPathConverter(clientId)`。

## 部署检查清单

- 配置文件是否来自预期目录？
- 两端 endpoint 和 transport 是否一致？
- `client_executable` 是否是宿主可找到的程序？
- 最外层 Wine、WSL、Box64 或 Box86 可执行文件是否存在？
- 当前 CPU 已匹配目标架构时，是否正确理解“不启动 Box”行为？
- Windows 上的 Box 是否与 WSL 组合？
- `host_root` 和 `guest_root` 是否指向同一批文件？
- Wine prefix、WSL distribution 是否与部署实际值一致？
- 外部 runtime 是否在目标物理机器上做过真实启动测试？
- 是否误依赖当前未接线的 reconnect/remoting 配置？

## 实现与测试参考

- [`GuardConfig`](../src/TaskForkerLib.Configuration/GuardConfig.cs)
- [`ConfigLoader`](../src/TaskForkerLib.Configuration/ConfigLoader.cs)
- [`VirtualEnvironmentResolver`](../src/TaskForkerLib.Launcher/VirtualEnvironmentResolver.cs)
- [`PathConverter`](../src/TaskForkerLib.Launcher/PathConverter.cs)
- [`EnvironmentCompletionScenarios`](../tests/TaskForkerLib.Tests/EnvironmentCompletionScenarios.cs)
- [`EnvironmentHandshakeScenarios`](../tests/TaskForkerLib.Tests/EnvironmentHandshakeScenarios.cs)
